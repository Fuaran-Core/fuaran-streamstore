// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The law kit over the SQLite store: every law of every capability it claims, over one handle on each database and
/// over two handles on one database.
module Fuaran.StreamStore.Sqlite.Tests.LawTests

open System.Threading
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing
open Fuaran.StreamStore.Tests.Check

/// The laws the store skips: it claims no hold.
let private holdLaws =
    Laws.all
    |> List.filter (fun l -> List.contains Capability.Hold l.Needs)
    |> List.map _.Name

let private passes (subject: Subject) : Case =
    caseAsync (sprintf "the %s passes every law it claims, and skips only the hold laws" subject.Name)
    <| fun expect -> async {
        // Each racing act waits on a thread-pool thread for the others (D9): give the pool one per racer at once.
        let workers, ports = ThreadPool.GetMinThreads()
        ThreadPool.SetMinThreads(max workers 8, ports) |> ignore
        let! report = Laws.run subject

        for line in Report.lines report do
            printfn "  %s" line

        for (law, failures) in Report.failed report do
            expect (sprintf "%s: %s" law (String.concat "; " failures)) false

        equal expect "the laws skipped" (List.sort holdLaws) (Report.skipped report |> List.map fst |> List.sort)
        equal expect "the laws that ran" (Laws.all.Length - holdLaws.Length) (Report.ran report).Length

        for name in
            [
                "a store that declares it survives a restart reads back every stream as it was left"
                "of several appends racing one head, exactly one lands, and every other answers Stale naming the winner's head"
                "keyed appends racing under one key write once, and every one answers the same receipt"
            ] do
            expect
                (sprintf "%s ran" name)
                (Report.ran report
                 |> List.exists (fun r -> r.Law = name && r.Verdict = Verdict.Passed))
    }

let cases: Case list = [
    case "the store declares that it survives a restart, and claims keyed append, checkpoints, the feed and retire"
    <| fun expect ->
        let store = Databases.opening (Databases.fresh ())
        equal expect "its durability" Durability.SurvivesRestart (StreamStore.streams store).Durability

        for c in [ Capability.Keyed; Capability.Checkpoints; Capability.Feed; Capability.Retire ] do
            expect (sprintf "it claims %A" c) (Capability.claimed store c)

        expect "it claims no hold" (not (Capability.claimed store Capability.Hold))

    passes (Databases.subject "SQLite store" 1)
    passes (Databases.subject "SQLite store over two handles on one file" 2)
]
