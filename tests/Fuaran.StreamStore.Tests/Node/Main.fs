// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The Node runner: the shared cases under Fable. The exit code starts at 1 and is set to 0 only when every case ran
/// and passed, so a run that stops early, or never completes, cannot read as a pass.
module Fuaran.StreamStore.Tests.NodeMain

open Fable.Core
open Fuaran.StreamStore.Tests.Check

[<Emit("process.exitCode = $0")>]
let private exitWith (code: int) : unit = jsNative

exitWith 1

let private all = async {
    let mutable failed = 0
    let mutable count = 0

    for (label, cases) in Suites.shared do
        let! f = runAll label cases
        failed <- failed + f
        count <- count + List.length cases

    return count, failed
}

Async.StartWithContinuations(
    all,
    (fun (count, failed) ->
        if failed > 0 then
            printfn "fable: %d of %d case(s) failed" failed count
        elif count = 0 then
            printfn "fable: no case ran"
        else
            printfn "fable: every shared case passed (%d)" count
            exitWith 0),
    (fun ex -> printfn "fable: the run raised %s" ex.Message),
    (fun _ -> printfn "fable: the run was cancelled")
)
