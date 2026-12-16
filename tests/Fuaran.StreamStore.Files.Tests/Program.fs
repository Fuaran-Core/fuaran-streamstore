// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Expecto host of the file store's suite; started with `--child`, one of the suite's child processes instead.
module Fuaran.StreamStore.Files.Tests.Program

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

// The cases share the process's hold table, and the process cases time their children by the clock: they run one
// after another.
let private tests =
    testSequenced
    <| testList "Fuaran.StreamStore.Files" [
        ofCases "Laws" LawTests.cases
        ofCases "Form" FormTests.cases
        ofCases "Store" StoreTests.cases
        ofCases "Processes" ProcessTests.cases
    ]

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "--child" :: mode -> Children.run mode
    | _ ->
        try
            runTestsWithCLIArgs [] argv tests
        finally
            Children.killAll ()
            Dirs.cleanUp ()
