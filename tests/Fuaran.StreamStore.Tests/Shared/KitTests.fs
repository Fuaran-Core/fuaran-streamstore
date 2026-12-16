// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The law kit over the memory store, the hold store and the durable memory store, each of which must pass every law
/// it runs; and over each broken store, which must fail the law it is named against. A law no broken store fails could
/// be vacuous, so every law of the kit must be named by one.
module Fuaran.StreamStore.Tests.KitTests

open Fuaran.StreamStore
open Fuaran.StreamStore.Testing
open Fuaran.StreamStore.Tests.Check

let private names (laws: Law list) = laws |> List.map _.Name

/// A case that runs every law over `subject` and expects each one that runs to pass, the ones in `skipped` to be
/// skipped, and nothing else to be skipped.
let private passes (subject: Subject) (skipped: string list) : Case =
    caseAsync (sprintf "the %s passes every law it claims, and skips the rest" subject.Name)
    <| fun expect -> async {
        let! report = Laws.run subject

        for line in Report.lines report do
            printfn "  %s" line

        for (law, failures) in Report.failed report do
            expect (sprintf "%s: %s" law (String.concat "; " failures)) false

        equal expect "the laws skipped" (List.sort skipped) (Report.skipped report |> List.map fst |> List.sort)
        equal expect "the laws that ran" (Laws.all.Length - skipped.Length) (Report.ran report).Length
    }

let private holdLaws = [
    "a stream one process holds refuses another process's append and reads"
    "a released stream may be taken by another process"
    "a hold is on one stream"
    "a process that ends without releasing frees what it held"
]

let private durabilityLaw =
    "a store that declares it survives a restart reads back every stream as it was left"

let private needing (capabilities: Capability list) =
    Laws.all
    |> List.filter (fun l -> l.Needs |> List.exists (fun c -> List.contains c capabilities))
    |> names

let cases: Case list =
    [
        passes (Subject.ofFresh "memory store" MemoryStore.create) (holdLaws @ [ durabilityLaw ])

        passes
            (Stores.holdSubject "hold store" Stores.Sound)
            (needing [ Capability.Keyed; Capability.Checkpoints; Capability.Feed; Capability.Retire ]
             @ [ durabilityLaw ])

        passes (Stores.durableSubject "memory store that declares it survives a restart" false) holdLaws

        case "every law of the kit has a broken store named against it, and the names are the kit's"
        <| fun expect ->
            let named = Stores.broken |> List.map fst |> List.distinct |> List.sort
            equal expect "the laws named" (names Laws.all |> List.sort) named
            equal expect "the kit's laws are distinct" Laws.all.Length (names Laws.all |> List.distinct).Length

        caseAsync "a hold law needs a Rival, and says so rather than pass"
        <| fun expect -> async {
            let held = {
                (Stores.holdSubject "hold store" Stores.Sound) with
                    Rival = None
            }

            let! report = Laws.runWith (Laws.all |> List.filter (fun l -> List.contains Capability.Hold l.Needs)) held
            equal expect "the hold laws failed" 4 (Report.failed report).Length
        }

        caseAsync "a report in which no law ran is not mistaken for a pass"
        <| fun expect -> async {
            let! report = Laws.runWith [] (Subject.ofFresh "memory store" MemoryStore.create)
            equal expect "the laws that ran" 0 (Report.ran report).Length
            expect "no failure" (Report.passed report)
        }
    ]
    @ [
        for (lawName, subject) in Stores.broken ->
            caseAsync (sprintf "the store where %s fails: %s" subject.Name lawName)
            <| fun expect -> async {
                match Laws.all |> List.tryFind (fun l -> l.Name = lawName) with
                | None -> expect (sprintf "the kit has no law named %s" lawName) false
                | Some law ->
                    let! result = Laws.check subject law

                    match result.Verdict with
                    | Verdict.Failed _ -> ()
                    | other -> expect (sprintf "the law answered %A" other) false
            }
    ]
