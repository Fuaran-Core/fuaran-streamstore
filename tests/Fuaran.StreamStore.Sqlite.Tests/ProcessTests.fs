// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The SQLite store across processes: several processes racing one head, a process killed between a write and its
/// answer, and a process killed holding a write it never committed. Each child is this executable (`Children`).
module Fuaran.StreamStore.Sqlite.Tests.ProcessTests

open System
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Sqlite.Tests.Databases

let private headOf (seq: string) (hash: string) : Head = { Seq = int seq; Hash = hash }

/// How many processes race, and how many rounds.
let private racers, rounds = 4, 24

let cases: Case list = [
    case "four processes racing one head, round after round: exactly one lands and every other answers Stale naming it"
    <| fun expect ->
        // No process makes the file: they all open it at one instant, so the opening races too. Each round then starts
        // at one instant in every process, a fixed step after the last.
        let path = fresh ()
        let start = DateTime.UtcNow.AddSeconds(6.0).Ticks
        let step = 60

        let children = [
            for id in 1..racers ->
                id, Children.start [ "race"; path; string id; string rounds; string start; string step ]
        ]

        let lines = [
            for (id, child) in children do
                let output = child.StandardOutput.ReadToEnd()
                let errors = child.StandardError.ReadToEnd()
                child.WaitForExit()
                equal expect (sprintf "child %d's exit (stderr: %s)" id errors) 0 child.ExitCode
                yield! output.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map _.Trim()
        ]

        let store = opening path

        for round in 1..rounds do
            let answers =
                lines
                |> List.map (fun l -> l.Split '|')
                |> List.filter (fun f -> f.Length > 2 && f[0] = string round)

            equal expect (sprintf "round %d's answers" round) racers answers.Length

            let winners = answers |> List.filter (fun f -> f[2] = "ok")

            match winners with
            | [ w ] ->
                let won = headOf w[3] w[4]
                let id = w[1]
                let expectedRows = rows Head.empty (sprintf "c%s" id) 2
                equal expect (sprintf "round %d's winner's head" round) (headAfter Head.empty expectedRows) won

                for f in answers |> List.filter (fun f -> f[2] <> "ok") do
                    let answer =
                        if f[2] = "stale" then
                            Some(headOf f[3] f[4], headOf f[5] f[6])
                        else
                            None

                    equal expect (sprintf "round %d, child %s's answer" round f[1]) (Some(Head.empty, won)) answer

                equal
                    expect
                    (sprintf "round %d's rows" round)
                    (Ok expectedRows)
                    (now ((StreamStore.streams store).Read (sprintf "race-%d" round) 0 99))
            | _ -> expect (sprintf "round %d: %d of %d landed: %A" round winners.Length racers answers) false

    case "a process killed between a write and its answer: the keyed retry answers Duplicate, the unkeyed one Stale"
    <| fun expect ->
        let path = fresh ()
        let _ = opening path
        let child = Children.start [ "kill-after-write"; path; "orders"; "command-1" ]

        let said =
            Children.readUntil
                child
                (fun l -> l.StartsWith "answered" || l.StartsWith "other")
                (TimeSpan.FromSeconds 60.0)

        Children.kill child
        let first = rows Head.empty "first" 2
        let receipt = headAfter Head.empty first

        equal
            expect
            "what the killed process was answered"
            [ sprintf "answered|%d|%s" receipt.Seq receipt.Hash ]
            (said |> List.filter (fun l -> l.StartsWith "answered" || l.StartsWith "other"))

        expect "the process was killed, not ended" (child.ExitCode <> 1)
        closeAll ()
        let store = opening path
        let retryRows = rows Head.empty "retry" 2

        equal
            expect
            "the retry under the same key"
            (Ok(KeyedOutcome.Duplicate receipt))
            (now ((StreamStore.keyed store).Value.Append "orders" "command-1" Head.empty retryRows))

        equal
            expect
            "an unkeyed retry at the head the process was at"
            (Error(AppendRefusal.Stale(Head.empty, receipt)))
            (now ((StreamStore.streams store).Append "orders" Head.empty retryRows))

        equal expect "the rows" (Ok first) (now ((StreamStore.streams store).Read "orders" 0 99))
        let next = rows receipt "next" 1

        equal
            expect
            "the next append"
            (Ok(headAfter receipt next))
            (now ((StreamStore.streams store).Append "orders" receipt next))

    case "a process killed holding a write it never committed leaves nothing, and frees the lock"
    <| fun expect ->
        let path = fresh ()

        let store =
            openWith
                {
                    BusyTimeout = TimeSpan.FromSeconds 10.0
                }
                path

        let child = Children.start [ "hold-write"; path; "orders" ]

        let said =
            Children.readUntil child (fun l -> l = "holding") (TimeSpan.FromSeconds 60.0)

        equal expect "the child held the write" [ "holding" ] said
        Children.kill child
        equal expect "the head" (Ok Head.empty) (now ((StreamStore.streams store).Head "orders"))
        equal expect "the rows" (Ok []) (now ((StreamStore.streams store).Read "orders" 0 99))
        let first = rows Head.empty "after" 1

        equal
            expect
            "an append once the process is gone"
            (Ok(headAfter Head.empty first))
            (now ((StreamStore.streams store).Append "orders" Head.empty first))
]
