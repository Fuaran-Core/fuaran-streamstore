// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The file store's own cases in one process: a write that fails at each of open, write, flush and cut; one write and
/// one flush for a batch; names and their files; what a read leaves on disk; a directory removed or moved under a live
/// hold; the hold's limit; callbacks outside every lock; and appends that collide where nothing keeps them apart.
module Fuaran.StreamStore.Files.Tests.StoreTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Files.Tests.Dirs

/// Where a fault is put.
type private At =
    | Opening
    | Writing
    | Flushing
    | Cutting

/// The real acts, with `fail` answering whether the act at a point fails now, given the file's path. A write that fails
/// writes half its bytes first, as a write cut short by the disk would.
let private faulting (fail: At -> string -> bool) : FileFaults =
    let real = FileFaults.none

    {
        Open =
            fun path mode ->
                if fail Opening path then
                    raise (IOException "the open failed, as the suite asked")

                real.Open path mode
        Write =
            fun stream bytes ->
                if fail Writing stream.Name then
                    stream.Write(bytes, 0, bytes.Length / 2)
                    stream.Flush true
                    raise (IOException "the write failed after half its bytes, as the suite asked")

                real.Write stream bytes
        Flush =
            fun stream ->
                real.Flush stream

                if fail Flushing stream.Name then
                    raise (IOException "the flush failed after the bytes reached the file, as the suite asked")
        Cut =
            fun stream length ->
                if fail Cutting stream.Name then
                    raise (IOException "the cut failed, as the suite asked")

                real.Cut stream length
        Compared = ignore
    }

let private isData (path: string) =
    path.EndsWith(FileStore.DataExtension, StringComparison.Ordinal)

let private storeWith (faults: FileFaults) (dir: string) : StreamStore =
    FileStore.openWith (table ()) faults true FileSettings.standard dir

let private readAll (store: StreamStore) (name: string) =
    now ((StreamStore.streams store).Read name 1 Int32.MaxValue)

/// Each fault on an append to a stream that holds two rows, and what it answers.
let private faults: (string * (At -> bool) * string) list = [
    "the open fails", (fun at -> at = Opening), "Unavailable"
    "the write fails after half its bytes", (fun at -> at = Writing), "Unavailable"
    "the flush fails after the bytes reached the file", (fun at -> at = Flushing), "Unavailable"
    "the write fails and the cut back fails", (fun at -> at = Writing || at = Cutting), "Indeterminate"
    "the flush fails and the cut back fails", (fun at -> at = Flushing || at = Cutting), "Indeterminate"
]

let private kind (answer: Result<Head, AppendRefusal>) =
    match answer with
    | Ok _ -> "Ok"
    | Error(AppendRefusal.Unavailable _) -> "Unavailable"
    | Error(AppendRefusal.Indeterminate _) -> "Indeterminate"
    | Error other -> sprintf "%A" other

let cases: Case list = [
    for (what, at, answers) in faults do
        case (sprintf "an append where %s answers %s, and the store reads the file again after it" what answers)
        <| fun expect ->
            let name = "faulted"
            let dir = fresh ()
            let armed = ref false

            let store =
                storeWith (faulting (fun point path -> armed.Value && isData path && at point)) dir

            let s = StreamStore.streams store
            let first = rows Head.empty "a" 2
            let h = ok "the first append" (now (s.Append name Head.empty first))
            let before = bytesOf dir name
            let batch = rows h "b" 3
            armed.Value <- true
            let answer = now (s.Append name h batch)
            armed.Value <- false
            equal expect "the answer" answers (kind answer)

            if answers = "Unavailable" then
                expect "the file is as it was before the append" (bytesOf dir name = before)
                equal expect "the head" (Ok h) (now (s.Head name))
                equal expect "the rows" (Ok first) (readAll store name)
            else
                // The store cannot say: what it answers now is what the file holds, the batch whole or not at all. The
                // head is asked first, before a read could refresh what the hold knows.
                let landed = (bytesOf dir name).Length > before.Length + 1
                let head = now (s.Head name)
                let read = readAll store name

                expect (sprintf "the rows are the file's: %A" read) (read = Ok first || read = Ok(first @ batch))
                equal expect "the head is the file's" (Ok(if read = Ok first then h else headAfter h batch)) head

                expect "the cut-short write is a torn tail or the whole batch" (landed || read = Ok first)

            // The next append, at the head the file holds, lands and leaves no torn tail behind it.
            let at' = ok "the head" (now (s.Head name))
            let more = rows at' "c" 2
            equal expect "the next append" (Ok(headAfter at' more)) (now (s.Append name at' more))
            let all = ok "the rows" (readAll store name)
            equal expect "the last rows" more (all |> List.skip (all.Length - 2))

    case "a cut of the torn tail that fails refuses the append as Unavailable, and writes nothing"
    <| fun expect ->
        let name = "torn"
        let dir = fresh ()
        let armed = ref false

        let s =
            StreamStore.streams (
                storeWith (faulting (fun point path -> armed.Value && isData path && point = Cutting)) dir
            )

        let h =
            ok "the first append" (now (s.Append name Head.empty (rows Head.empty "a" 1)))

        File.AppendAllText(fileOf dir FileStore.DataExtension name, "#2\n+a\tb\tc\n")
        let before = bytesOf dir name
        armed.Value <- true

        match now (s.Append name h (rows h "b" 1)) with
        | Error(AppendRefusal.Unavailable _) -> ()
        | other -> expect (sprintf "the append answered %A" other) false

        armed.Value <- false
        expect "the file is as it was" (bytesOf dir name = before)
        equal expect "the append after" (Ok(headAfter h (rows h "b" 1))) (now (s.Append name h (rows h "b" 1)))

    case "a name file that cannot be written refuses the first append as Unavailable, and writes no rows"
    <| fun expect ->
        let dir = fresh ()

        let fail =
            fun point (path: string) -> point = Opening && path.EndsWith FileStore.NameExtension

        let s = StreamStore.streams (storeWith (faulting fail) dir)

        match now (s.Append "unnamed" Head.empty (rows Head.empty "a" 2)) with
        | Error(AppendRefusal.Unavailable _) -> ()
        | other -> expect (sprintf "the append answered %A" other) false

        expect "no rows file" (not (File.Exists(fileOf dir FileStore.DataExtension "unnamed")))
        equal expect "the names" (Ok []) (now (s.Names()))

    case "an append is one open, one write and one flush of the stream's file, and a torn tail one cut more"
    <| fun expect ->
        let dir = fresh ()
        let counts = Collections.Generic.Dictionary<At, int>()

        let count point path =
            if isData path then
                lock counts (fun () ->
                    counts[point] <-
                        (match counts.TryGetValue point with
                         | true, n -> n
                         | _ -> 0)
                        + 1)

            false

        let s = StreamStore.streams (storeWith (faulting count) dir)

        let h =
            ok "the first append" (now (s.Append "counted" Head.empty (rows Head.empty "a" 1)))

        let counted () =
            let c =
                lock counts (fun () -> [
                    for p in [ Opening; Writing; Flushing; Cutting ] ->
                        match counts.TryGetValue p with
                        | true, n -> n
                        | _ -> 0
                ])

            lock counts (fun () -> counts.Clear())
            c

        counted () |> ignore
        let h2 = ok "a batch of five" (now (s.Append "counted" h (rows h "b" 5)))
        equal expect "opens, writes, flushes and cuts for a batch" [ 1; 1; 1; 0 ] (counted ())
        File.AppendAllText(fileOf dir FileStore.DataExtension "counted", "+torn")

        ok "an append after a torn tail" (now (s.Append "counted" h2 (rows h2 "c" 2)))
        |> ignore

        equal expect "opens, writes, flushes and cuts after a torn tail" [ 1; 1; 1; 1 ] (counted ())

        ok "an empty append at the head" (now (s.Append "counted" (headAfter h2 (rows h2 "c" 2)) []))
        |> ignore

        equal expect "an empty append touches no file" [ 0; 0; 0; 0 ] (counted ())

    case
        "a stream's name is written beside its rows; retire removes both; a name with no rows, or empty rows, is no stream"
    <| fun expect ->
        let dir = fresh ()
        let store = FileStore.create dir
        let s = StreamStore.streams store
        let name = "kept/é 中 😀"

        ok "an append" (now (s.Append name Head.empty (rows Head.empty "a" 2)))
        |> ignore

        equal expect "the name file" (utf8 name) (File.ReadAllBytes(fileOf dir FileStore.NameExtension name))
        equal expect "the names" (Ok [ name ]) (now (s.Names()))
        ok "a retire" (now ((StreamStore.retire store).Value.Retire name)) |> ignore
        expect "no rows file" (not (File.Exists(fileOf dir FileStore.DataExtension name)))
        expect "no name file" (not (File.Exists(fileOf dir FileStore.NameExtension name)))

        File.WriteAllBytes(fileOf dir FileStore.NameExtension "only a name", utf8 "only a name")
        File.WriteAllBytes(fileOf dir FileStore.NameExtension "empty rows", utf8 "empty rows")
        File.WriteAllBytes(fileOf dir FileStore.DataExtension "empty rows", [||])
        File.WriteAllBytes(fileOf dir FileStore.NameExtension "torn rows", utf8 "torn rows")
        File.WriteAllText(fileOf dir FileStore.DataExtension "torn rows", "#2\n+a\tb\tc\n")
        equal expect "the names" (Ok []) (now (s.Names()))
        equal expect "a read of the empty stream" (Ok []) (now (s.Read "empty rows" 1 10))

    case "a name file that is not the name of its rows' file makes Names an error naming the file"
    <| fun expect ->
        let dir = fresh ()
        let s = StreamStore.streams (FileStore.create dir)

        ok "an append" (now (s.Append "right" Head.empty (rows Head.empty "a" 1)))
        |> ignore

        File.WriteAllBytes(fileOf dir FileStore.NameExtension "right", utf8 "wrong")

        match now (s.Names()) with
        | Error why -> expect (sprintf "the error names the file: %s" why) (why.Contains(FileStore.stemOf "right"))
        | Ok names -> expect (sprintf "Names answered %A" names) false

    case "a read of a stream that does not exist leaves the directory and the lock file while held, and nothing after"
    <| fun expect ->
        let dir = fresh ()
        let store = FileStore.create dir
        equal expect "the read" (Ok []) (now ((StreamStore.streams store).Read "absent" 1 10))

        let listed () =
            if Directory.Exists dir then
                Directory.GetFiles dir |> Array.map Path.GetFileName |> Array.sort
            else
                [||]

        equal expect "the files while held" [| FileStore.stemOf "absent" + FileStore.LockExtension |] (listed ())

        ok "the release" (now ((StreamStore.hold store).Value.Release "absent"))
        |> ignore

        if OperatingSystem.IsWindows() || OperatingSystem.IsLinux() then
            equal expect "the files after the release" [||] (listed ())

        equal expect "the names" (Ok []) (now ((StreamStore.streams store).Names()))

    case "a retire of a stream in a directory that is not there answers Ok, and makes no directory"
    <| fun expect ->
        let dir = fresh ()

        ok "the retire" (now ((StreamStore.retire (FileStore.create dir)).Value.Retire "nothing"))
        |> ignore

        expect "no directory" (not (Directory.Exists dir))
        equal expect "the names" (Ok []) (now ((StreamStore.streams (FileStore.create dir)).Names()))
        expect "still no directory" (not (Directory.Exists dir))

    case "a directory removed under a live hold: the next act is refused, nothing is written, and none remakes it"
    <| fun expect ->
        let dir = fresh ()
        let store = FileStore.create dir
        let s = StreamStore.streams store
        let h = ok "an append" (now (s.Append "gone" Head.empty (rows Head.empty "a" 2)))
        Directory.Delete(dir, true)

        match now (s.Append "gone" h (rows h "b" 1)) with
        | Error(AppendRefusal.Unavailable why) ->
            expect (sprintf "the refusal says the hold was lost: %s" why) (why.Contains "lost")
        | other -> expect (sprintf "the append answered %A" other) false

        expect "no directory after the refused append" (not (Directory.Exists dir))
        ok "a release" (now ((StreamStore.hold store).Value.Release "gone")) |> ignore
        ok "a retire" (now ((StreamStore.retire store).Value.Retire "gone")) |> ignore
        expect "no directory after the release and retire" (not (Directory.Exists dir))

    case "a directory moved under a live hold: Windows refuses the move; elsewhere the next act is refused"
    <| fun expect ->
        let dir = fresh ()
        let moved = dir + "-moved"
        let store = FileStore.create dir
        let s = StreamStore.streams store
        let first = rows Head.empty "a" 2
        let h = ok "an append" (now (s.Append "moved" Head.empty first))

        match
            (try
                Ok(Directory.Move(dir, moved))
             with ex ->
                 Error ex.Message)
        with
        | Error why ->
            expect (sprintf "only Windows refuses the move: %s" why) (OperatingSystem.IsWindows())

            equal
                expect
                "the holder appends on"
                (Ok(headAfter h (rows h "b" 1)))
                (now (s.Append "moved" h (rows h "b" 1)))
        | Ok() ->
            expect "Windows refuses a move under a live hold" (not (OperatingSystem.IsWindows()))

            match now (s.Append "moved" h (rows h "b" 1)) with
            | Error(AppendRefusal.Unavailable _) -> ()
            | other -> expect (sprintf "the append after the move answered %A" other) false

            equal expect "the moved rows" (Ok first) (readAll (FileStore.create moved) "moved")

            ok "a release" (now ((StreamStore.hold (FileStore.create moved)).Value.Release "moved"))
            |> ignore

    case "a process holds at most as many streams as its table allows, and a release makes room"
    <| fun expect ->
        let dir = fresh ()

        let store =
            FileStore.openWith (HoldTable 2) FileFaults.none true FileSettings.standard dir

        let s = StreamStore.streams store

        for n in [ "one"; "two" ] do
            ok n (now (s.Append n Head.empty (rows Head.empty n 1))) |> ignore

        match now (s.Append "three" Head.empty (rows Head.empty "three" 1)) with
        | Error(AppendRefusal.Unavailable _) -> ()
        | other -> expect (sprintf "the third stream answered %A" other) false

        ok "a release" (now ((StreamStore.hold store).Value.Release "one")) |> ignore

        equal
            expect
            "the third stream after a release"
            (Ok { Seq = 1; Hash = "three-1" })
            (now (s.Append "three" Head.empty (rows Head.empty "three" 1)))

        ok "a release" (now ((StreamStore.hold store).Value.Release "two")) |> ignore
        ok "a release" (now ((StreamStore.hold store).Value.Release "three")) |> ignore

    case "a callback runs outside every lock: from inside it, another thread's act on the stream answers at once"
    <| fun expect ->
        let dir = fresh ()
        let s = StreamStore.streams (FileStore.create dir)

        let h =
            ok "an append" (now (s.Append "callback" Head.empty (rows Head.empty "a" 1)))

        let mutable inner = None

        s.Append "callback" h (rows h "b" 1) (fun answer ->
            let next = ok "the append" answer

            let other = Task.Run(fun () -> now (s.Append "callback" next (rows next "c" 1)))

            inner <- Some(other.Wait(TimeSpan.FromSeconds 10.0), other))

        match inner with
        | Some(true, other) -> expect (sprintf "the inner append answered %A" other.Result) (Result.isOk other.Result)
        | _ -> expect "the inner act waited on a lock the callback ran under" false

    caseAsync "appends racing one head where nothing keeps them apart collide; under the hold's order exactly one lands"
    <| fun expect -> async {
        // Both appends pass the comparison of the head before either writes: forced, not left to the cores' timing.
        let collide (serialise: bool) =
            let dir = fresh ()
            let arrived = new CountdownEvent(2)
            let passed = ref 0

            let faults = {
                FileFaults.none with
                    Compared =
                        fun () ->
                            arrived.Signal() |> ignore
                            arrived.Wait(TimeSpan.FromSeconds(if serialise then 1.0 else 10.0)) |> ignore

                            // The second through writes after the first has finished, from the head it compared.
                            if Interlocked.Increment &passed.contents = 2 then
                                Thread.Sleep 300
            }

            let s =
                StreamStore.streams (FileStore.openWith (table ()) faults serialise FileSettings.standard dir)

            let racer tag =
                Task.Run(fun () -> now (s.Append "race" Head.empty (rows Head.empty tag 1)))

            let answers = [ racer "x"; racer "y" ] |> List.map _.Result
            answers, ok "a read" (now (s.Read "race" 1 10))

        let answers, read = collide false
        equal expect "with nothing to keep them apart, both answer Ok" [ true; true ] (answers |> List.map Result.isOk)
        expect (sprintf "and one acknowledged row is lost: the file holds %A" read) (read.Length = 1)

        let answers, read = collide true

        equal
            expect
            "under the hold's order, one lands and one is Stale"
            [ "Ok"; "Stale" ]
            (answers
             |> List.map (function
                 | Ok _ -> "Ok"
                 | Error(AppendRefusal.Stale _) -> "Stale"
                 | Error other -> sprintf "%A" other)
             |> List.sort)

        equal expect "and the file holds one row" 1 read.Length
    }
]
