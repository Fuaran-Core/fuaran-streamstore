// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The reply and its two adapters.
module Fuaran.StreamStore.Tests.ReplyTests

open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

/// A reply that the case answers later, as a store over a network would: its callback is kept until the answer comes,
/// and an answer that comes before the reply is asked for is kept until it is.
let private later () : Reply<int> * (int -> unit) =
    let callback = ref None
    let value = ref None

    let deliver () =
        let ready =
            lock callback (fun () ->
                match callback.Value, value.Value with
                | Some answer, Some v ->
                    callback.Value <- None
                    Some(answer, v)
                | _ -> None)

        match ready with
        | Some(answer, v) -> answer v
        | None -> ()

    let reply: Reply<int> =
        fun answer ->
            lock callback (fun () -> callback.Value <- Some answer)
            deliver ()

    reply,
    fun v ->
        lock callback (fun () -> value.Value <- Some v)
        deliver ()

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

        let! waiting =
            Async.StartChild(
                async {
                    let! v = Reply.toAsync reply
                    got.Value <- Some v
                    return v
                }
            )

        equal expect "before the answer" None got.Value
        answer 7
        let! v = waiting
        equal expect "after the answer" 7 v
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
