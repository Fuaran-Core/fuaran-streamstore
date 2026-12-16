// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host. Every case list becomes one Expecto test per case; the shared lists run under Fable too
/// (Node/Main.fs), the package list on .NET only.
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
    ]

[<EntryPoint>]
let main argv = runTestsWithCLIArgs [] argv tests
