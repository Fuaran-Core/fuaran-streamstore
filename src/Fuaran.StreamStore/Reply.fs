// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

/// One answer, through a callback (DECISIONS.md D5). An act's reply does its work when it is given its callback, and
/// is given one once. A store that answers at once calls the callback before the reply returns; a store over a network
/// calls it later. Either way it calls it exactly once. `Reply.tryNow` adapts a reply for a synchronous caller and
/// `Reply.toAsync` for an `Async` one; `Reply.now` and `Reply.ofAsync` build one.
type Reply<'a> = ('a -> unit) -> unit

[<RequireQualifiedAccess>]
module Reply =

    /// A reply that answers `value` at once.
    let now (value: 'a) : Reply<'a> = fun answer -> answer value

    /// A reply whose answer is `f` of `reply`'s.
    let map (f: 'a -> 'b) (reply: Reply<'a>) : Reply<'b> = fun answer -> reply (f >> answer)

    /// A reply that answers `reply`, then the reply `f` makes of its answer.
    let bind (f: 'a -> Reply<'b>) (reply: Reply<'a>) : Reply<'b> =
        fun answer -> reply (fun a -> f a answer)

    /// The synchronous adapter: the answer, when the store gave it before the act returned; `None` when it will answer
    /// later. A synchronous caller over a store that answers later takes `toAsync` instead. Both hosts answer the same
    /// way: nothing here waits.
    let tryNow (reply: Reply<'a>) : 'a option =
        let mutable answered = None
        reply (fun a -> answered <- Some a)
        answered

    /// The `Async` adapter: an `Async` that completes with the reply's answer, whenever the store gives it.
    let toAsync (reply: Reply<'a>) : Async<'a> =
        Async.FromContinuations(fun (completed, _, _) -> reply completed)

    /// A reply over an `Async` act, started when the reply is asked for. An exception the act raises is answered as
    /// `recover` of it, so a reply always answers.
    let ofAsync (recover: exn -> 'a) (work: Async<'a>) : Reply<'a> =
        fun answer ->
            Async.StartWithContinuations(
                work,
                answer,
                recover >> answer,
                (fun (e: System.OperationCanceledException) -> answer (recover e))
            )
