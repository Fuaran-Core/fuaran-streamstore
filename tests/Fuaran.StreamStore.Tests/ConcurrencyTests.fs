// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// What only real threads show, so .NET only: the racing laws find a store that forgets its acts may be called from
/// several threads at once, and a callback that waits on another thread's act holds no one up.
module Fuaran.StreamStore.Tests.ConcurrencyTests

open System.Threading
open System.Threading.Tasks
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing
open Fuaran.StreamStore.Tests.Check

let private racingLaws = Laws.all |> List.filter (fun l -> l.Name.Contains "racing")

let cases: Case list = [
    case "the kit has two racing laws"
    <| fun expect -> equal expect "the racing laws" 2 racingLaws.Length

    // A store with no lock and no wait passes every racing law under Fable, where nothing runs at once; here the laws
    // release their acts together on thread-pool threads, and must find it every time, whatever the machine: the store
    // sleeps between its check and its write, and the pool is asked for a thread for each of the four racers, so a
    // machine with fewer cores than racers still has several acts past the check at once.
    caseAsync "on real threads, the racing laws fail a store that answers at once with no lock"
    <| fun expect -> async {
        let workers, ports = ThreadPool.GetMinThreads()
        ThreadPool.SetMinThreads(max workers 4, ports) |> ignore

        let subject =
            Subject.ofFresh "unlocked store" (Stores.checkThenWrite (Some(fun () -> Thread.Sleep 1)))

        for law in racingLaws do
            let! result = Laws.check subject law

            match result.Verdict with
            | Verdict.Failed _ -> ()
            | other -> expect (sprintf "%s answered %A" law.Name other) false
    }

    case "a callback that waits on another thread's act does not hold the memory store's lock"
    <| fun expect ->
        let s = StreamStore.streams (MemoryStore.create ())

        let row (stream: string) = {
            Seq = 1
            Prev = ""
            Hash = stream
            Body = stream
        }

        let other = new ManualResetEventSlim(false)
        let waited = ref false

        s.Append "a" Head.empty [ row "a" ] (fun _ ->
            // Inside the first act's callback, another thread acts on the store and this one waits for it: a store
            // that called back under its lock would leave the other thread blocked, and this wait would time out.
            Task.Run(fun () -> s.Append "b" Head.empty [ row "b" ] (fun _ -> other.Set()))
            |> ignore

            waited.Value <- other.Wait 10000)

        expect "the other thread's act answered while the callback waited" waited.Value
        equal expect "the names" (Ok [ "a"; "b" ]) (now (s.Names()))
]
