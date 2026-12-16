// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The packages as they ship, read from the nupkgs the gate's pack stage writes, and the shapes a later change must not
/// move. .NET only: they read files and reflect over types, which the shared cases never do.
module Fuaran.StreamStore.Tests.PackageTests

open System
open System.IO
open System.IO.Compression
open System.Reflection
open System.Xml.Linq
open Microsoft.FSharp.Reflection
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.StreamStore.slnx")) then
        dir
    else
        match dir.Parent with
        | null -> failwith "no Fuaran.StreamStore.slnx above the test's directory"
        | parent -> findRoot parent

let private root = lazy (findRoot (DirectoryInfo AppContext.BaseDirectory))

let private attribute (name: string) (element: XElement) : string =
    match element.Attribute(XName.Get name) with
    | null -> failwith $"<{element.Name.LocalName}> has no {name} attribute"
    | found -> found.Value

/// The version `Directory.Build.props` declares.
let private version () =
    XDocument.Load(Path.Combine(root.Value.FullName, "Directory.Build.props")).Descendants(XName.Get "Version")
    |> Seq.map _.Value.Trim()
    |> Seq.tryHead
    |> Option.defaultWith (fun () -> failwith "Directory.Build.props declares no <Version>")

/// The Fuaran.Core.OpStream version `Directory.Packages.props` pins.
let private coreVersion () =
    XDocument
        .Load(Path.Combine(root.Value.FullName, "Directory.Packages.props"))
        .Descendants(XName.Get "FuaranCoreVersion")
    |> Seq.map _.Value.Trim()
    |> Seq.head

/// The Microsoft.Data.Sqlite version `Directory.Packages.props` pins.
let private sqliteVersion () =
    XDocument
        .Load(Path.Combine(root.Value.FullName, "Directory.Packages.props"))
        .Descendants(XName.Get "PackageVersion")
    |> Seq.find (fun e -> attribute "Include" e = "Microsoft.Data.Sqlite")
    |> attribute "Version"

/// A package the pack stage wrote: `artifacts/pack/<id>.<Version>.nupkg`. Absent, the case fails.
let private nupkg (id: string) =
    let path =
        Path.Combine(root.Value.FullName, "artifacts", "pack", $"{id}.{version ()}.nupkg")

    if not (File.Exists path) then
        failwith $"no package at {path}: run the pack stage first (pwsh ./run.ps1 packs before it tests)"

    path

let private nuspec (id: string) : XDocument =
    use zip = ZipFile.OpenRead(nupkg id)
    let entry = zip.Entries |> Seq.find (fun e -> e.FullName = $"{id}.nuspec")
    use stream = entry.Open()
    XDocument.Load stream

/// Every dependency the nuspec declares, as `(id, version)`, in any target group.
let private dependencies (id: string) : Set<string * string> =
    (nuspec id).Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = "dependency")
    |> Seq.map (fun e -> attribute "id" e, attribute "version" e)
    |> Set.ofSeq

/// The five packages, each with the dependencies it must have and nothing else (DECISIONS.md D1, D12, D13).
let private packages () = [
    "Fuaran.StreamStore", set [ "FSharp.Core" ]
    "Fuaran.StreamStore.Bound", set [ "FSharp.Core"; "Fuaran.StreamStore"; "Fuaran.Core.OpStream" ]
    "Fuaran.StreamStore.Files", set [ "FSharp.Core"; "Fuaran.StreamStore" ]
    "Fuaran.StreamStore.Sqlite", set [ "FSharp.Core"; "Fuaran.StreamStore"; "Microsoft.Data.Sqlite" ]
    "Fuaran.StreamStore.Testing", set [ "FSharp.Core"; "Fuaran.StreamStore" ]
]

/// The stores that run on .NET only: the SQLite store loads a native engine, and the file store holds a stream by the
/// operating system's file locks.
let private dotNetOnly = [ "Fuaran.StreamStore.Files"; "Fuaran.StreamStore.Sqlite" ]

/// The packages that run under Fable, and so ship their sources: every one but the .NET-only stores.
let private fablePackages () =
    packages () |> List.filter (fun (id, _) -> not (List.contains id dotNetOnly))

let cases: Case list = [
    case "each package depends on exactly what it must, and the port on FSharp.Core alone"
    <| fun expect ->
        for (id, want) in packages () do
            equal expect $"the dependencies of {id}" want (dependencies id |> Set.map fst)

    case "the packages depend on this version of the port, the pinned Core and the pinned Microsoft.Data.Sqlite"
    <| fun expect ->
        for (id, _) in packages () do
            for (dep, v) in dependencies id do
                match dep with
                | "Fuaran.StreamStore" -> equal expect $"{id}'s Fuaran.StreamStore" (version ()) v
                | "Fuaran.Core.OpStream" -> equal expect $"{id}'s Fuaran.Core.OpStream" (coreVersion ()) v
                | "Microsoft.Data.Sqlite" -> equal expect $"{id}'s Microsoft.Data.Sqlite" (sqliteVersion ()) v
                | _ -> ()

    case "each Fable-clean package ships its sources and project file under fable/"
    <| fun expect ->
        for (id, _) in fablePackages () do
            use zip = ZipFile.OpenRead(nupkg id)
            let shipped = zip.Entries |> Seq.map _.FullName |> Set.ofSeq
            let project = Path.Combine(root.Value.FullName, "src", id, $"{id}.fsproj")

            let compiled =
                XDocument.Load(project).Descendants(XName.Get "Compile")
                |> Seq.map (attribute "Include")
                |> List.ofSeq

            expect $"{id} compiles sources" (not compiled.IsEmpty)

            for file in $"{id}.fsproj" :: compiled do
                expect $"fable/{file} is missing from {id}" (shipped.Contains $"fable/{file}")

    case "the .NET-only stores ship no fable/ sources: a Fable consumer cannot compile them"
    <| fun expect ->
        for id in dotNetOnly do
            use zip = ZipFile.OpenRead(nupkg id)

            equal
                expect
                $"the fable/ entries of {id}"
                []
                (zip.Entries
                 |> Seq.map _.FullName
                 |> Seq.filter (fun e -> e.StartsWith "fable/")
                 |> List.ofSeq)

            expect
                $"{id} ships its assembly"
                (zip.Entries |> Seq.exists (fun e -> e.FullName = $"lib/net10.0/{id}.dll"))

    case "the pack holds the five packages and nothing else"
    <| fun expect ->
        let packed =
            Directory.GetFiles(Path.Combine(root.Value.FullName, "artifacts", "pack"), "*.nupkg")
            |> Array.map (fun path -> FileInfo(path).Name)
            |> Array.sort
            |> List.ofArray

        equal
            expect
            "the packages"
            (packages () |> List.map (fun (id, _) -> $"{id}.{version ()}.nupkg") |> List.sort)
            packed

    case "no source answers differently on the two hosts: no conditional compilation in src/"
    <| fun expect ->
        for file in Directory.GetFiles(Path.Combine(root.Value.FullName, "src"), "*.fs", SearchOption.AllDirectories) do
            if not (file.Contains $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") then
                let lines = File.ReadAllLines file

                for i in 0 .. lines.Length - 1 do
                    expect
                        $"{Path.GetRelativePath(root.Value.FullName, file)}:{i + 1} compiles conditionally"
                        (not (lines[i].TrimStart().StartsWith "#if"))

    case "a capability added later is additive: the store's type shows a caller nothing, and the base acts are five"
    <| fun expect ->
        let t = typeof<StreamStore>
        expect "the store's type is sealed" t.IsSealed

        let visible =
            BindingFlags.Public
            ||| BindingFlags.Instance
            ||| BindingFlags.Static
            ||| BindingFlags.DeclaredOnly

        equal
            expect
            "its public constructors"
            0
            (t.GetConstructors(BindingFlags.Public ||| BindingFlags.Instance)).Length

        equal expect "its public members" [] (t.GetMembers visible |> Array.map _.Name |> List.ofArray)

        equal
            expect
            "the base acts"
            [ "Append"; "Read"; "Head"; "Names"; "Durability" ]
            (FSharpType.GetRecordFields typeof<Streams> |> Array.map _.Name |> List.ofArray)
]
