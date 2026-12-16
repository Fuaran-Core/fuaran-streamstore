// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The reply and its two adapters.
module Fuaran.StreamStore.Tests.ReplyTests

open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

/// A reply that keeps its callback for the case to answer later, as a store over a network would.
let private later () : Reply<int> * (int -> unit) =
    let pending = ref None
    let reply: Reply<int> = fun answer -> pending.Value <- Some answer

    reply,
    fun value ->
        match pending.Value with
        | Some answer -> answer value
        | None -> failwith "the reply was never asked for"

let cases: Case list = [
    case "a reply answered at once reaches the synchronous adapter"
    <| fun expect -> equal expect "tryNow" (Some 3) (Reply.tryNow (Reply.now 3))

    case "a reply that answers later answers the synchronous adapter nothing"
    <| fun expect ->
        let reply, _ = later ()
        equal expect "tryNow" None (Reply.tryNow reply)

    caseAsync "the Async adapter completes when a later reply answers"
    <| fun expect -> async {
        let reply, answer = later ()
        let got = ref None
        Async.StartWithContinuations(Reply.toAsync reply, (fun v -> got.Value <- Some v), ignore, ignore)
        equal expect "before the answer" None got.Value
        answer 7
        do! Async.Sleep 1
        equal expect "after the answer" (Some 7) got.Value
    }

    caseAsync "the Async adapter takes an answer given at once"
    <| fun expect -> async {
        let! v = Reply.toAsync (Reply.now "at once")
        equal expect "the answer" "at once" v
    }

    case "map and bind compose answers"
    <| fun expect ->
        let reply =
            Reply.now 2 |> Reply.map ((+) 1) |> Reply.bind (fun n -> Reply.now (n * 10))

        equal expect "the answer" (Some 30) (Reply.tryNow reply)

    caseAsync "a reply over an Async act answers its value, and an exception through recover"
    <| fun expect -> async {
        let! v = Reply.toAsync (Reply.ofAsync (fun _ -> -1) (async { return 5 }))
        equal expect "the value" 5 v
        let! r = Reply.toAsync (Reply.ofAsync (fun e -> e.Message) (async { return failwith "lost" }))
        equal expect "the recovered value" "lost" r
    }
]
