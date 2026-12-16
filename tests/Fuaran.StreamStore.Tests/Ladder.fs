// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The family `Proofs.Ladder`: the claims ladder (`proofs.json` at the repository root) held to the tree. Every
/// `proved` row names a theorem, and supporting declarations, that are top-level declarations of the model it names,
/// and that model is on the proof leg's roster; every checked model has a `proved` row and every lemma of it is named
/// by one; every `tested` row's family is one this tree holds and its cases exist in that family; every `assumed` row
/// states its assumption, its class and what would close it; levels and phases are the closed forms; every row carries
/// a statement and a boundary; every file a row names exists. What is NOT checked is the prose. Beside each clause sits
/// a go-red fixture, so a green ladder is known to be one that could have failed. .NET only: it reads the tree.
module Fuaran.StreamStore.Tests.Ladder

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open Fuaran.StreamStore.Tests.Check

/// The repository root: the nearest ancestor of the test assembly holding `proofs.json` and the solution.
let private repoRoot =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null ->
            failwith
                "the repository root (proofs.json beside Fuaran.StreamStore.slnx) is not an ancestor of the test assembly"
        | dir when
            File.Exists(Path.Combine(dir.FullName, "proofs.json"))
            && File.Exists(Path.Combine(dir.FullName, "Fuaran.StreamStore.slnx"))
            ->
            dir.FullName
        | dir -> up dir.Parent

    up (DirectoryInfo AppContext.BaseDirectory)

let private levels = set [ "proved"; "tested"; "assumed"; "policy" ]

let private classes =
    set [
        "domain-obligation"
        "model-bridge"
        "premise"
        "host-premise"
        "witness-obligation"
    ]

/// A JSON string's text; anything else reads as empty.
let private textOf (e: JsonElement) : string =
    if e.ValueKind = JsonValueKind.String then
        e.GetString() |> Option.ofObj |> Option.defaultValue ""
    else
        ""

let private str (e: JsonElement) (name: string) : string option =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(textOf v)
    | _ -> None

let private strings (e: JsonElement) (name: string) : string list =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> textOf x ]
    | _ -> []

let private agreesName = "Proofs.Ladder: proofs.json agrees with this tree"

let private namesOf (cases: Case list) = cases |> List.map (fun c -> c.Name)

/// The go-red fixtures below, by what each mutation breaks.
let private goRedNames: string list =
    [
        "a theorem that is not declared"
        "a lemma no row names"
        "a level outside the closed set"
        "a case the family does not hold"
        "a family this tree does not hold"
        "a model off the roster"
        "an assumption with no class"
        "a document that does not exist"
        "an empty boundary"
    ]
    |> List.map (sprintf "Proofs.Ladder go-red: %s is refused")

/// The names of the cases a `tested` family holds, by family; `None` for a family this tree does not hold.
let private casesOf (family: string) : string list option =
    match family with
    | "Proofs.Oracle" -> Some(namesOf ModelDifferential.cases)
    | "Proofs.Laws" -> Some(namesOf ModelLaws.cases)
    | "Proofs.Ladder" -> Some(agreesName :: goRedNames)
    | "Suite:KitTests.cases" -> Some(namesOf KitTests.cases)
    | _ -> None

/// The lemmas a model declares: its top-level declarations whose type is a `Lemma`.
let private lemmasOf (modelText: string) : string list = [
    for m in Regex.Matches(modelText, @"(?ms)^let (?:rec )?(\w+)\b[^=]*?:\s*Lemma\b") -> m.Groups.[1].Value
]

/// Hold the ladder text to the tree at `root`; the failures, each naming its row.
let check (root: string) (ladderText: string) : string list =
    let failures = ResizeArray<string>()
    let fail (s: string) = failures.Add s

    let exists (relative: string) =
        File.Exists(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)))

    let roster =
        use doc =
            JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "proofs", "modules.json")))

        [
            for m in doc.RootElement.GetProperty("modules").EnumerateArray() ->
                textOf (m.GetProperty "module"), textOf (m.GetProperty "kind")
        ]

    use doc = JsonDocument.Parse ladderText
    let ladder = doc.RootElement

    if str ladder "kind" <> Some "proofs" then
        fail "the ladder's kind is not \"proofs\""

    if (str ladder "subject" |> Option.defaultValue "") = "" then
        fail "the ladder names no subject"

    let claims =
        match ladder.TryGetProperty "claims" with
        | true, c when c.ValueKind = JsonValueKind.Array -> [ for x in c.EnumerateArray() -> x ]
        | _ ->
            fail "the ladder has no claims array"
            []

    for duplicate in
        claims
        |> List.choose (fun c -> str c "id")
        |> List.countBy id
        |> List.filter (fun (_, n) -> n > 1)
        |> List.map fst do
        fail (sprintf "row id %s is not unique" duplicate)

    // model -> the declarations the proved rows name in it
    let named = ResizeArray<string * string>()

    for c in claims do
        let id = str c "id" |> Option.defaultValue "<no id>"
        let level = str c "level" |> Option.defaultValue ""

        if not (levels.Contains level) then
            fail (sprintf "%s: level %A is not one of proved | tested | assumed | policy" id level)

        for field in [ "statement"; "boundary" ] do
            if (str c field |> Option.defaultValue "").Trim() = "" then
                fail (sprintf "%s: %s is empty" id field)

        match str c "phase" with
        | Some phase when not (Regex.IsMatch(phase, "^[a-z0-9-]+#[0-9]+$")) ->
            fail (sprintf "%s: phase %A is not <side>#<number>" id phase)
        | _ -> ()

        match c.TryGetProperty "evidence" with
        | false, _ -> fail (sprintf "%s: no evidence" id)
        | true, ev ->
            match level with
            | "proved" ->
                let model = str ev "model" |> Option.defaultValue ""

                if not (model.StartsWith "proofs/" && model.EndsWith ".fst" && exists model) then
                    fail (sprintf "%s: model %A is not a model under proofs/" id model)
                else
                    let moduleName = model.Substring(7, model.Length - 11)

                    if not (roster |> List.exists (fun (m, _) -> m = moduleName)) then
                        fail (sprintf "%s: model %s is not on the roster (proofs/modules.json)" id moduleName)

                    let text =
                        File.ReadAllText(Path.Combine(root, model.Replace('/', Path.DirectorySeparatorChar)))

                    for name in (str ev "theorem" |> Option.toList) @ strings ev "supporting" do
                        named.Add(moduleName, name)

                        if not (Regex.IsMatch(text, sprintf "(?m)^(let rec |let |val )%s\\b" (Regex.Escape name))) then
                            fail (sprintf "%s: %s is not a top-level declaration of %s" id name model)

                    if str ev "theorem" = None then
                        fail (sprintf "%s: a proved row names no theorem" id)

                match str ev "prover" with
                | Some prover when not (exists prover) -> fail (sprintf "%s: prover %A does not exist" id prover)
                | _ -> ()
            | "tested" ->
                let family = str ev "family" |> Option.defaultValue ""

                match casesOf family with
                | None -> fail (sprintf "%s: family %A is not one this tree holds" id family)
                | Some known ->
                    let cases = strings ev "cases"

                    if cases.IsEmpty then
                        fail (sprintf "%s: a tested row names no cases" id)

                    for case in cases do
                        if not (List.contains case known) then
                            fail (sprintf "%s: case %A is not in family %s" id case family)

                for field in [ "host"; "model"; "artifact" ] do
                    match str ev field with
                    | Some path when not (exists path) -> fail (sprintf "%s: %s %A does not exist" id field path)
                    | _ -> ()
            | "assumed" ->
                if (str ev "assumption" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row states no assumption" id)

                if not (classes.Contains(str c "class" |> Option.defaultValue "")) then
                    fail (sprintf "%s: an assumed row's class is not one of the closed set" id)

                if (str c "closes" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row does not say what closes it" id)
            | "policy" ->
                match str ev "document" with
                | Some d when exists d -> ()
                | d -> fail (sprintf "%s: document %A does not exist" id d)
            | _ -> ()

    for m, kind in roster do
        if kind = "extracted" || kind = "proofOnly" then
            let mine =
                named |> Seq.filter (fun (model, _) -> model = m) |> Seq.map snd |> Set.ofSeq

            if mine.IsEmpty then
                fail (sprintf "model %s is on the roster and has no proved row" m)

            for lemma in lemmasOf (File.ReadAllText(Path.Combine(root, "proofs", m + ".fst"))) do
                if not (mine.Contains lemma) then
                    fail (sprintf "lemma %s of model %s is named by no proved row" lemma m)

    List.ofSeq failures

let private ladderText =
    lazy (File.ReadAllText(Path.Combine(repoRoot, "proofs.json")))

let private goesRed (what: string) (mutate: string -> string) =
    case (sprintf "Proofs.Ladder go-red: %s is refused" what) (fun expect ->
        let mutated = mutate ladderText.Value
        expect "the mutation took" (mutated <> ladderText.Value)
        expect "the checker refuses it" (not (check repoRoot mutated).IsEmpty))

/// The ladder held to the tree, and the go-red fixtures beside it.
let cases: Case list = [
    case agreesName (fun expect ->
        for failure in check repoRoot ladderText.Value do
            expect failure false)
    goesRed "a theorem that is not declared" (fun t ->
        t.Replace("\"theorem\": \"append_at_head_lands\"", "\"theorem\": \"append_anywhere_lands\""))
    goesRed "a lemma no row names" (fun t -> t.Replace("\"feed_read_ascends\"", "\"feed_read\""))
    goesRed "a level outside the closed set" (fun t -> t.Replace("\"level\": \"policy\"", "\"level\": \"guessed\""))
    goesRed "a case the family does not hold" (fun t ->
        t.Replace(
            "the generated acts reach every answer of every act, and every read class",
            "the generated acts reach a case nobody wrote"
        ))
    goesRed "a family this tree does not hold" (fun t ->
        t.Replace("\"family\": \"Proofs.Laws\"", "\"family\": \"Suite:Nowhere.cases\""))
    goesRed "a model off the roster" (fun t ->
        t.Replace("\"model\": \"proofs/StreamStoreModel.fst\"", "\"model\": \"proofs/check.ps1\""))
    goesRed "an assumption with no class" (fun t -> t.Replace("\"class\": \"premise\"", "\"class\": \"hope\""))
    goesRed "a document that does not exist" (fun t ->
        t.Replace("\"document\": \"DECISIONS.md\"", "\"document\": \"DECIDED.md\""))
    goesRed "an empty boundary" (fun t ->
        Regex.Replace(t, "\"boundary\": \"[^\"]+\"", "\"boundary\": \"\"", RegexOptions.None, TimeSpan.FromSeconds 5.0))
]
