// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the shared lists run under Fable too
/// (Node/Main.fs), the package list and the ladder on .NET only. The lists are labelled so that the proof leg's host
/// step can select a family with `--filter` (`Proofs.Oracle`, `Proofs.Laws`, `Proofs.Ladder`).
module Fuaran.StreamStore.Tests.Program

open Expecto
open Fuaran.StreamStore.Tests.Check

let private ofCases (label: string) (cases: Case list) =
    testList label [
        for c in cases ->
            testCaseAsync
                c.Name
                (async {
                    let! failures = c.Run()

                    match failures with
                    | [] -> ()
                    | _ -> failtestf "%s" (String.concat "\n" failures)
                })
    ]

let private tests =
    testList "Fuaran.StreamStore" [
        for (label, cases) in Suites.shared do
            yield ofCases label cases
        yield ofCases "Package" PackageTests.cases
        yield ofCases "Concurrency" ConcurrencyTests.cases
        yield ofCases "Proofs.Ladder" Ladder.cases
    ]

/// The proof leg's host step runs `--filter <family>`. Expecto's own `--filter` matches a full test path, not a
/// family's label, so the host selects the family itself: every test whose joined name contains the hint. A hint that
/// selects NOTHING is refused (exit 2) rather than passed vacuously: a host step that ran no test proved nothing.
[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "--filter" :: hint :: rest ->
        let selected =
            Test.filter "." (fun parts -> (String.concat "." parts).Contains hint) tests

        let count = Test.toTestCodeList selected |> Seq.length

        if count = 0 then
            eprintfn "the filter %A selects no test; a host step that runs nothing cannot pass" hint
            2
        else
            printfn "filter %A selects %d test(s)" hint count
            runTestsWithCLIArgs [] (Array.ofList rest) selected
    | _ -> runTestsWithCLIArgs [] argv tests
