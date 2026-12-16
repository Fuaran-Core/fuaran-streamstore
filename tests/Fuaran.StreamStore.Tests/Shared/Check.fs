// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// A check is a named body that records failures: the same shape runs under Expecto on .NET and under a plain runner
/// on Node, so every case is written once and runs on both hosts. A body may wait (the law kit is `Async`), so every
/// case runs as an `Async`.
module Fuaran.StreamStore.Tests.Check

open Fuaran.StreamStore

/// A named check; `Run` answers the failures, in the order they were recorded.
type Case = {
    Name: string
    Run: unit -> Async<string list>
}

/// Build a case from a body that may wait, handed `expect what holds`.
let caseAsync (name: string) (body: (string -> bool -> unit) -> Async<unit>) : Case = {
    Name = name
    Run =
        fun () -> async {
            let failures = ResizeArray<string>()

            try
                do!
                    body (fun what holds ->
                        if not holds then
                            failures.Add what)
            with ex ->
                failures.Add(sprintf "raised: %s" ex.Message)

            return List.ofSeq failures
        }
}

/// Build a case from a body that does not wait.
let case (name: string) (body: (string -> bool -> unit) -> unit) : Case =
    caseAsync name (fun expect -> async { body expect })

/// `expect` for an equality, naming both sides when they differ.
let equal (expect: string -> bool -> unit) (what: string) (expected: 'T) (actual: 'T) : unit =
    expect (sprintf "%s: expected %A, got %A" what expected actual) (expected = actual)

/// The answer of a reply the store gives at once; a reply that would answer later fails the case.
let now (reply: Reply<'a>) : 'a =
    match Reply.tryNow reply with
    | Some answer -> answer
    | None -> failwith "the store did not answer at once"

/// The value of an `Ok`; an `Error` fails the case.
let ok (what: string) (result: Result<'a, 'e>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s was refused: %A" what e

/// Run every case, print one line each, and answer the number that failed.
let runAll (label: string) (cases: Case list) : Async<int> = async {
    let mutable failed = 0

    for c in cases do
        let! failures = c.Run()

        match failures with
        | [] -> printfn "PASS %s: %s" label c.Name
        | _ ->
            failed <- failed + 1
            printfn "FAIL %s: %s" label c.Name

            for f in failures do
                printfn "     %s" f

    printfn "%s: %d case(s), %d failed" label (List.length cases) failed
    return failed
}
