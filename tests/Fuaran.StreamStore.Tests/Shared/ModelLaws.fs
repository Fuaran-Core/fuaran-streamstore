// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The family `Proofs.Laws`: the law kit over the extracted model wrapped as a store. The model is the reference, so it
/// must pass every law a volatile store without a hold can run, by name: a law it could not meet would be a finding
/// against the kit or the model. A model broken on purpose must fail the law named against it, so the run is not
/// vacuous. Runs on .NET and under Fable.
module Fuaran.StreamStore.Tests.ModelLaws

open Fuaran.StreamStore.Testing
open Fuaran.StreamStore.Tests.Check

/// The laws the model does not run: those needing a hold, which the model does not model, and the one about a store
/// that survives a restart, which a volatile store does not claim.
let skipped: string list = [
    "a stream one process holds refuses another process's append and reads"
    "a released stream may be taken by another process"
    "a hold is on one stream"
    "a process that ends without releasing frees what it held"
    "a store that declares it survives a restart reads back every stream as it was left"
]

let private brokenLaw =
    "an append at a stale head writes nothing and names the head the store holds"

let cases: Case list = [
    caseAsync "the extracted model passes every law of the kit but the hold laws and the restart law"
    <| fun expect -> async {
        let! report = Laws.run (Subject.ofFresh "extracted model" (fun () -> ModelStore.create ModelStore.Sound))

        for (law, failures) in Report.failed report do
            expect (sprintf "%s: %s" law (String.concat "; " failures)) false

        equal expect "the laws skipped" (List.sort skipped) (Report.skipped report |> List.map fst |> List.sort)
        equal expect "the laws that ran" (Laws.all.Length - skipped.Length) (Report.ran report).Length
    }

    caseAsync (sprintf "the model broken on purpose fails: %s" brokenLaw)
    <| fun expect -> async {
        match Laws.all |> List.tryFind (fun l -> l.Name = brokenLaw) with
        | None -> expect (sprintf "the kit has no law named %s" brokenLaw) false
        | Some law ->
            let subject =
                Subject.ofFresh "extracted model naming the expected head" (fun () ->
                    ModelStore.create ModelStore.StaleNamesExpected)

            let! result = Laws.check subject law

            match result.Verdict with
            | Verdict.Failed _ -> ()
            | other -> expect (sprintf "the law answered %A" other) false
    }
]
