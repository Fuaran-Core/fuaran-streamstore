// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Child processes: this same executable, started with `--child` and a mode, acting on a directory another process
/// also acts on. `serve` is a store in another process: it reads one act per line from its standard input and writes
/// one answer per line, fields split by tabs and escaped as a full line's are. `Remote.store` is the store that drives
/// it, so the law kit's own laws run with a real second process.
module Fuaran.StreamStore.Files.Tests.Children

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Threading
open Fuaran.StreamStore
open Fuaran.StreamStore.Files.Tests.Dirs

let private started = List<Process>()

/// Start this executable as a child in `mode`, with `environment` set in it, its input and output the caller's.
let startWith (environment: (string * string) list) (mode: string list) : Process =
    let info = ProcessStartInfo()
    let host = Environment.ProcessPath

    // Run as `dotnet <the test assembly>`, the host is `dotnet` and the assembly is its first argument; run as the
    // executable itself, it is the host.
    if Path.GetFileNameWithoutExtension host = "dotnet" then
        info.FileName <- host
        info.ArgumentList.Add(Assembly.GetEntryAssembly().Location)
    else
        info.FileName <- host

    info.ArgumentList.Add "--child"

    for argument in mode do
        info.ArgumentList.Add argument

    for (key, value) in environment do
        info.Environment[key] <- value

    info.UseShellExecute <- false
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    let child = Process.Start info
    lock started (fun () -> started.Add child)
    child

let start (mode: string list) : Process = startWith [] mode

/// Kill a child and wait for it to be gone.
let kill (child: Process) =
    if not child.HasExited then
        child.Kill true

    child.WaitForExit()

/// Kill every child this run started that is still running.
let killAll () =
    for child in lock started (fun () -> List.ofSeq started) do
        try
            kill child
        with _ ->
            ()

// ---------------------------------------------------------------------------------------------------------------------
//  The line protocol.
// ---------------------------------------------------------------------------------------------------------------------

let private line (fields: string list) : string =
    fields |> List.map field |> String.concat "\t"

let private fieldsOf (text: string) : string list =
    text.Split '\t' |> Array.map unfield |> List.ofArray

let private rowFields (rows: Row list) : string list = [
    for r in rows do
        yield string r.Seq
        yield r.Prev
        yield r.Hash
        yield r.Body
]

let private rowsOf (fields: string list) : Row list =
    fields
    |> List.chunkBySize 4
    |> List.map (fun f -> {
        Seq = int f[0]
        Prev = f[1]
        Hash = f[2]
        Body = f[3]
    })

let private refusalFields (refusal: AppendRefusal) : string list =
    match refusal with
    | AppendRefusal.Stale(e, a) -> [ "stale"; string e.Seq; e.Hash; string a.Seq; a.Hash ]
    | AppendRefusal.Misplaced(e, a) -> [ "misplaced"; string e; string a ]
    | AppendRefusal.Held detail -> [ "held"; detail ]
    | AppendRefusal.Unkeepable why -> [ "unkeepable"; why ]
    | AppendRefusal.Unavailable why -> [ "unavailable"; why ]
    | AppendRefusal.Indeterminate why -> [ "indeterminate"; why ]

let private refusalOf (fields: string list) : AppendRefusal =
    match fields with
    | [ "stale"; es; eh; a; ah ] -> AppendRefusal.Stale({ Seq = int es; Hash = eh }, { Seq = int a; Hash = ah })
    | [ "misplaced"; e; a ] -> AppendRefusal.Misplaced(int e, int a)
    | [ "held"; detail ] -> AppendRefusal.Held detail
    | [ "unkeepable"; why ] -> AppendRefusal.Unkeepable why
    | [ "unavailable"; why ] -> AppendRefusal.Unavailable why
    | [ "indeterminate"; why ] -> AppendRefusal.Indeterminate why
    | other -> failwithf "an unknown refusal: %A" other

/// `serve <dir>`: the file store over `dir` in this process, one act per line of standard input, one answer per line
/// of standard output. Ends at the end of its input, or when killed.
let private serve (dir: string) : int =
    let store = FileStore.create dir
    let s = StreamStore.streams store
    let out = Console.Out

    let say (fields: string list) =
        out.WriteLine(line fields)
        out.Flush()

    let answered (reply: Reply<'a>) (f: 'a -> string list) =
        let mutable answer = None
        reply (fun a -> answer <- Some a)

        match answer with
        | Some a -> say (f a)
        | None -> say [ "error"; "no answer" ]

    say [ "ready"; string Environment.ProcessId ]
    let mutable text = Console.In.ReadLine()

    while not (isNull text) do
        match fieldsOf text with
        | "append" :: stream :: seq :: hash :: rows ->
            answered (s.Append stream { Seq = int seq; Hash = hash } (rowsOf rows)) (function
                | Ok head -> [ "ok"; string head.Seq; head.Hash ]
                | Error refusal -> "refused" :: refusalFields refusal)
        | [ "read"; stream; from; upTo ] ->
            answered (s.Read stream (int from) (int upTo)) (function
                | Ok rows -> "ok" :: rowFields rows
                | Error why -> [ "error"; why ])
        | [ "head"; stream ] ->
            answered (s.Head stream) (function
                | Ok head -> [ "ok"; string head.Seq; head.Hash ]
                | Error why -> [ "error"; why ])
        | [ "names" ] ->
            answered (s.Names()) (function
                | Ok names -> "ok" :: names
                | Error why -> [ "error"; why ])
        | [ "release"; stream ] ->
            answered ((StreamStore.hold store).Value.Release stream) (function
                | Ok() -> [ "ok" ]
                | Error why -> [ "error"; why ])
        | [ "retire"; stream ] ->
            answered ((StreamStore.retire store).Value.Retire stream) (function
                | Ok() -> [ "ok" ]
                | Error why -> [ "error"; why ])
        | other -> say [ "error"; sprintf "unknown act %A" other ]

        text <- Console.In.ReadLine()

    0

/// Wait until `ticks` (UTC), spinning for the last moment so several processes leave it together.
let private waitUntil (ticks: int64) =
    let left () =
        TimeSpan.FromTicks(ticks - DateTime.UtcNow.Ticks)

    while left () > TimeSpan.FromMilliseconds 20.0 do
        Thread.Sleep 5

    while DateTime.UtcNow.Ticks < ticks do
        ()

/// `race <dir> <id> <rounds> <start ticks> <step ms>`: in each round, at the round's instant, append two rows to that
/// round's stream at the empty head, and say what the store answered. Holds every stream it wins until it ends.
let private race (dir: string) (id: string) (rounds: int) (start: int64) (stepMs: int) : int =
    let s = StreamStore.streams (FileStore.create dir)

    for round in 1..rounds do
        waitUntil (start + TimeSpan.FromMilliseconds(float (round * stepMs)).Ticks)

        s.Append (sprintf "race-%d" round) Head.empty (rows Head.empty (sprintf "c%s" id) 2) (fun answer ->
            let fields =
                match answer with
                | Ok head -> [ "ok"; string head.Seq; head.Hash ]
                | Error refusal -> "refused" :: refusalFields refusal

            Console.Out.WriteLine(line (string round :: id :: fields))
            Console.Out.Flush())

    0

/// Run the child `mode` names, answering its exit code.
let run (mode: string list) : int =
    match mode with
    | [ "serve"; dir ] -> serve dir
    | [ "race"; dir; id; rounds; start; step ] -> race dir id (int rounds) (int64 start) (int step)
    | _ ->
        eprintfn "unknown child mode: %A" mode
        64

// ---------------------------------------------------------------------------------------------------------------------
//  A store in another process.
// ---------------------------------------------------------------------------------------------------------------------

/// A `serve` child and the store that drives it.
type Remote = { Child: Process; Store: StreamStore }

[<RequireQualifiedAccess>]
module Remote =

    /// Start a `serve` child over `dir`, with `environment` set in it, and wait until it is ready.
    let startWith (environment: (string * string) list) (dir: string) : Remote =
        let child = startWith environment [ "serve"; dir ]
        let gate = obj ()

        let ask (fields: string list) : string list =
            lock gate (fun () ->
                child.StandardInput.WriteLine(line fields)
                child.StandardInput.Flush()

                match child.StandardOutput.ReadLine() with
                | null -> [ "error"; sprintf "the child ended: %s" (child.StandardError.ReadToEnd()) ]
                | text -> fieldsOf text)

        match child.StandardOutput.ReadLine() with
        | null -> failwithf "the child did not start: %s" (child.StandardError.ReadToEnd())
        | _ -> ()

        let unit (fields: string list) : Result<unit, string> =
            match fields with
            | [ "ok" ] -> Ok()
            | [ "error"; why ] -> Error why
            | other -> Error(sprintf "an unknown answer %A" other)

        let store =
            StreamStore.create {
                Append =
                    fun stream expected rows answer ->
                        answer (
                            match
                                ask ("append" :: stream :: string expected.Seq :: expected.Hash :: rowFields rows)
                            with
                            | [ "ok"; seq; hash ] -> Ok { Seq = int seq; Hash = hash }
                            | "refused" :: refusal -> Error(refusalOf refusal)
                            | other -> Error(AppendRefusal.Unavailable(sprintf "an unknown answer %A" other))
                        )
                Read =
                    fun stream from upTo answer ->
                        answer (
                            match ask [ "read"; stream; string from; string upTo ] with
                            | "ok" :: rows -> Ok(rowsOf rows)
                            | [ "error"; why ] -> Error why
                            | other -> Error(sprintf "an unknown answer %A" other)
                        )
                Head =
                    fun stream answer ->
                        answer (
                            match ask [ "head"; stream ] with
                            | [ "ok"; seq; hash ] -> Ok { Seq = int seq; Hash = hash }
                            | [ "error"; why ] -> Error why
                            | other -> Error(sprintf "an unknown answer %A" other)
                        )
                Names =
                    fun () answer ->
                        answer (
                            match ask [ "names" ] with
                            | "ok" :: names -> Ok names
                            | [ "error"; why ] -> Error why
                            | other -> Error(sprintf "an unknown answer %A" other)
                        )
                Durability = Durability.SurvivesRestart
            }
            |> StreamStore.withHold {
                Release = fun stream answer -> answer (unit (ask [ "release"; stream ]))
            }
            |> StreamStore.withRetire {
                Retire = fun stream answer -> answer (unit (ask [ "retire"; stream ]))
            }

        { Child = child; Store = store }

    let start (dir: string) : Remote = startWith [] dir
