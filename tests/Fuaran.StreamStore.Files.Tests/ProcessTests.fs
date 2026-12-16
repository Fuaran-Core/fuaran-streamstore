// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The hold across real processes: a second live process refused before it reads or writes, a killed holder that
/// blocks no one, a release another process takes up, two processes racing for one stream, and a runtime that gives no
/// exclusive lock. Each child is this executable (`Children`).
module Fuaran.StreamStore.Files.Tests.ProcessTests

open System
open System.IO
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Files.Tests.Dirs

let private isHeld (answer: Result<'a, AppendRefusal>) =
    match answer with
    | Error(AppendRefusal.Held _) -> true
    | _ -> false

let private lockOf (dir: string) (name: string) = fileOf dir FileStore.LockExtension name

let cases: Case list = [
    case "a stream another live process holds refuses this one's acts, naming the stream, and nothing is written"
    <| fun expect ->
        let dir = fresh ()
        let holder = Children.Remote.start dir

        let h =
            ok
                "the holder's append"
                (now ((StreamStore.streams holder.Store).Append "run" Head.empty (rows Head.empty "a" 2)))

        let before = bytesOf dir "run"
        let mine = FileStore.create dir
        let s = StreamStore.streams mine

        match now (s.Append "run" h (rows h "b" 1)) with
        | Error(AppendRefusal.Held detail) ->
            expect (sprintf "the refusal names the stream: %s" detail) (detail.Contains "'run'")
        | other -> expect (sprintf "the append answered %A" other) false

        expect "the read is refused" (Result.isError (now (s.Read "run" 1 10)))
        expect "the head is refused" (Result.isError (now (s.Head "run")))
        expect "nothing was written" (bytesOf dir "run" = before)
        Children.kill holder.Child

    case "a killed holder blocks no one: the next process takes the stream and appends on"
    <| fun expect ->
        let dir = fresh ()
        let holder = Children.Remote.start dir
        let first = rows Head.empty "a" 2

        let h =
            ok "the holder's append" (now ((StreamStore.streams holder.Store).Append "run" Head.empty first))

        expect "the lock file is there while it is held" (File.Exists(lockOf dir "run"))
        Children.kill holder.Child

        // Windows removes the lock file with the killed holder's handle; Linux leaves it for the next holder to take.
        if OperatingSystem.IsWindows() then
            expect "Windows removed the killed holder's lock file" (not (File.Exists(lockOf dir "run")))
        elif OperatingSystem.IsLinux() then
            expect "Linux left the killed holder's lock file" (File.Exists(lockOf dir "run"))

        let store = FileStore.create dir
        let s = StreamStore.streams store
        equal expect "the rows" (Ok first) (now (s.Read "run" 1 10))
        equal expect "the next append" (Ok(headAfter h (rows h "b" 1))) (now (s.Append "run" h (rows h "b" 1)))
        ok "the release" (now ((StreamStore.hold store).Value.Release "run")) |> ignore

        if OperatingSystem.IsWindows() || OperatingSystem.IsLinux() then
            expect "the release removed the lock file" (not (File.Exists(lockOf dir "run")))

    case "a release lets another process take the stream; the first's append then answers Held, and after Stale"
    <| fun expect ->
        let dir = fresh ()
        let first = Children.Remote.start dir
        let theirs = StreamStore.streams first.Store

        let h =
            ok "the first's append" (now (theirs.Append "run" Head.empty (rows Head.empty "a" 2)))

        ok "the first's release" (now ((StreamStore.hold first.Store).Value.Release "run"))
        |> ignore

        let store = FileStore.create dir
        let s = StreamStore.streams store
        let mine = rows h "b" 1
        equal expect "this process's append" (Ok(headAfter h mine)) (now (s.Append "run" h mine))

        let again = rows h "c" 1
        let answer = now (theirs.Append "run" h again)
        expect (sprintf "the first's append, while this one holds it, is Held, not %A" answer) (isHeld answer)

        // No mark of the release is kept: the head the first process compares against is what refuses it now.
        ok "this process's release" (now ((StreamStore.hold store).Value.Release "run"))
        |> ignore

        equal
            expect
            "the first's append at the head it last knew, after the release"
            (Error(AppendRefusal.Stale(h, headAfter h mine)))
            (now (theirs.Append "run" h again))

        ok "the first's release" (now ((StreamStore.hold first.Store).Value.Release "run"))
        |> ignore

        Children.kill first.Child

        expect
            "no lock file is left"
            (not (File.Exists(lockOf dir "run"))
             || not (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))

    case "a retire in another process removes the rows, the name and the lock file, and the stream is new again"
    <| fun expect ->
        let dir = fresh ()
        let other = Children.Remote.start dir

        ok "the append" (now ((StreamStore.streams other.Store).Append "run" Head.empty (rows Head.empty "a" 2)))
        |> ignore

        ok "the retire" (now ((StreamStore.retire other.Store).Value.Retire "run"))
        |> ignore

        Children.kill other.Child
        let left = Directory.GetFiles dir |> Array.map Path.GetFileName

        if OperatingSystem.IsWindows() || OperatingSystem.IsLinux() then
            equal expect "the files left" [||] left

        let s = StreamStore.streams (FileStore.create dir)
        equal expect "the stream is new" (Ok Head.empty) (now (s.Head "run"))

        ok "a release" (now ((StreamStore.hold (FileStore.create dir)).Value.Release "run"))
        |> ignore

    case "two processes racing for one stream, round after round: one lands and the other is refused as Held"
    <| fun expect ->
        let dir = fresh ()
        let rounds = 12
        let start = DateTime.UtcNow.AddSeconds(4.0).Ticks

        let children = [
            for id in 1..2 -> id, Children.start [ "race"; dir; string id; string rounds; string start; "80" ]
        ]

        let lines = [
            for (id, child) in children do
                let output = child.StandardOutput.ReadToEnd()
                let errors = child.StandardError.ReadToEnd()
                child.WaitForExit()
                equal expect (sprintf "child %d's exit (stderr: %s)" id errors) 0 child.ExitCode

                yield!
                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun l -> l.Trim().Split '\t')
        ]

        let s = StreamStore.streams (FileStore.create dir)

        for round in 1..rounds do
            let answers = lines |> List.filter (fun f -> f[0] = string round)
            let kinds = answers |> List.map (fun f -> f[2]) |> List.sort

            match answers |> List.tryFind (fun f -> f[2] = "ok") with
            | Some winner when kinds = [ "ok"; "refused" ] ->
                let loser = answers |> List.find (fun f -> f[2] = "refused")
                equal expect (sprintf "round %d's loser's refusal" round) "held" loser[3]

                equal
                    expect
                    (sprintf "round %d's rows" round)
                    (Ok(rows Head.empty (sprintf "c%s" winner[1]) 2))
                    (now (s.Read (sprintf "race-%d" round) 1 10))
            | _ -> expect (sprintf "round %d answered %A" round answers) false

    case
        "a runtime that gives no exclusive lock is refused as Unavailable and writes nothing (Windows: always exclusive)"
    <| fun expect ->
        let dir = fresh ()

        let child =
            Children.Remote.startWith [ "DOTNET_SYSTEM_IO_DISABLEFILELOCKING", "1" ] dir

        let answer =
            now ((StreamStore.streams child.Store).Append "run" Head.empty (rows Head.empty "a" 1))

        Children.kill child.Child

        if OperatingSystem.IsWindows() then
            // The setting governs the runtime's advisory locks elsewhere; Windows's share modes are kept regardless.
            expect (sprintf "on Windows the append lands: %A" answer) (Result.isOk answer)
        else
            match answer with
            | Error(AppendRefusal.Unavailable why) ->
                expect (sprintf "the refusal says no exclusive lock is given: %s" why) (why.Contains "exclusive")
            | other -> expect (sprintf "the append answered %A" other) false

            expect "no rows file" (not (File.Exists(fileOf dir FileStore.DataExtension "run")))
]
