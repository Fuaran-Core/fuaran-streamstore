// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore.Testing

open Fuaran.StreamStore

/// What a law is about. A law runs for a store only when the store claims every capability the law needs; `Base` and
/// `Durability` every store has.
[<RequireQualifiedAccess>]
type Capability =
    | Base
    | Keyed
    | Checkpoints
    | Feed
    | Hold
    | Retire
    | Durability

[<RequireQualifiedAccess>]
module Capability =

    /// Whether `store` claims `capability`.
    let claimed (store: StreamStore) (capability: Capability) : bool =
        match capability with
        | Capability.Base
        | Capability.Durability -> true
        | Capability.Keyed -> (StreamStore.keyed store).IsSome
        | Capability.Checkpoints -> (StreamStore.checkpoints store).IsSome
        | Capability.Feed -> (StreamStore.feed store).IsSome
        | Capability.Hold -> (StreamStore.hold store).IsSome
        | Capability.Retire -> (StreamStore.retire store).IsSome

/// The store a host runs the laws over, and the ways to reach it that some laws need.
type Subject = {
    /// The store's name, as the report shows it.
    Name: string
    /// A new, empty store. Every law runs over a store of its own.
    Fresh: unit -> StreamStore
    /// End a store's handle as a process ending would, and open the same storage again, as a restarted process would.
    /// The durability law needs it of a store that declares `SurvivesRestart`.
    Reopen: (StreamStore -> StreamStore) option
    /// A second handle on a store's storage, as another live process would open it. The hold laws need it.
    Rival: (StreamStore -> StreamStore) option
    /// End a store's handle without releasing what it holds, as a killed process would. The last hold law needs it.
    Abandon: (StreamStore -> unit) option
}

[<RequireQualifiedAccess>]
module Subject =

    /// A subject that can only make fresh stores: enough for every law but the durability law of a store that survives
    /// a restart and the hold laws.
    let ofFresh (name: string) (fresh: unit -> StreamStore) : Subject = {
        Name = name
        Fresh = fresh
        Reopen = None
        Rival = None
        Abandon = None
    }

/// What a law found.
[<RequireQualifiedAccess>]
type Verdict =
    | Passed
    /// Each failure, in the order the law met it.
    | Failed of failures: string list
    /// Why the law did not run.
    | Skipped of reason: string

/// One law: plain code over a store, with no test framework.
type Law = {
    Name: string
    /// The capabilities the store must claim for the law to run.
    Needs: Capability list
    /// The law over the subject and a fresh store of it that claims every need.
    Check: Subject -> StreamStore -> Async<Verdict>
}

/// One law's verdict on one store.
type LawResult = {
    Law: string
    Needs: Capability list
    Verdict: Verdict
}

/// Every law's verdict on one store.
type Report = {
    Subject: string
    Results: LawResult list
}

[<RequireQualifiedAccess>]
module Report =

    /// The laws that ran, passed or failed.
    let ran (report: Report) : LawResult list =
        report.Results
        |> List.filter (fun r ->
            match r.Verdict with
            | Verdict.Skipped _ -> false
            | _ -> true)

    /// The laws that did not run, each with its reason.
    let skipped (report: Report) : (string * string) list =
        report.Results
        |> List.choose (fun r ->
            match r.Verdict with
            | Verdict.Skipped why -> Some(r.Law, why)
            | _ -> None)

    /// The laws that failed, each with its failures.
    let failed (report: Report) : (string * string list) list =
        report.Results
        |> List.choose (fun r ->
            match r.Verdict with
            | Verdict.Failed failures -> Some(r.Law, failures)
            | _ -> None)

    /// Whether no law failed. A report in which nothing ran is not a pass: see `ran`.
    let passed (report: Report) : bool = List.isEmpty (failed report)

    /// One line per law, then a tally: what a host prints.
    let lines (report: Report) : string list = [
        for r in report.Results do
            match r.Verdict with
            | Verdict.Passed -> yield sprintf "PASS %s: %s" report.Subject r.Law
            | Verdict.Skipped why -> yield sprintf "SKIP %s: %s (%s)" report.Subject r.Law why
            | Verdict.Failed failures ->
                yield sprintf "FAIL %s: %s" report.Subject r.Law

                for f in failures do
                    yield sprintf "     %s" f
        yield
            sprintf
                "%s: %d law(s) ran, %d skipped, %d failed"
                report.Subject
                (ran report).Length
                (skipped report).Length
                (failed report).Length
    ]

/// What a law records as it runs.
type internal Expect() =
    let failures = ResizeArray<string>()

    member _.That(what: string, holds: bool) : unit =
        if not holds then
            failures.Add what

    member this.Equal<'T when 'T: equality>(what: string, expected: 'T, actual: 'T) : unit =
        this.That(sprintf "%s: expected %A, got %A" what expected actual, (expected = actual))

    member _.Verdict: Verdict =
        if failures.Count = 0 then
            Verdict.Passed
        else
            Verdict.Failed(List.ofSeq failures)

/// The acts a law makes, as `Async`, whether the store answers at once or later.
module internal Act =

    let private ok (what: string) (result: Result<'a, 'e>) : 'a =
        match result with
        | Ok value -> value
        | Error e -> failwithf "%s was refused: %A" what e

    let private keyedOf (store: StreamStore) : Keyed =
        StreamStore.keyed store
        |> Option.defaultWith (fun () -> failwith "the store claims no keyed append")

    let private checkpointsOf (store: StreamStore) : Checkpoints =
        StreamStore.checkpoints store
        |> Option.defaultWith (fun () -> failwith "the store claims no checkpoints")

    let private feedOf (store: StreamStore) : Feed =
        StreamStore.feed store
        |> Option.defaultWith (fun () -> failwith "the store claims no feed")

    let tryAppend (store: StreamStore) (stream: string) (expected: Head) (rows: Row list) =
        Reply.toAsync ((StreamStore.streams store).Append stream expected rows)

    /// An append that must land.
    let append (store: StreamStore) (stream: string) (expected: Head) (rows: Row list) : Async<Head> = async {
        let! result = tryAppend store stream expected rows
        return ok (sprintf "an append to %s at %A" stream expected) result
    }

    let tryRead (store: StreamStore) (stream: string) (from: int) (upTo: int) =
        Reply.toAsync ((StreamStore.streams store).Read stream from upTo)

    let read (store: StreamStore) (stream: string) (from: int) (upTo: int) : Async<Row list> = async {
        let! result = tryRead store stream from upTo
        return ok (sprintf "a read of %s" stream) result
    }

    /// Every row a stream holds.
    let all (store: StreamStore) (stream: string) : Async<Row list> =
        read store stream 0 System.Int32.MaxValue

    let tryHead (store: StreamStore) (stream: string) =
        Reply.toAsync ((StreamStore.streams store).Head stream)

    let head (store: StreamStore) (stream: string) : Async<Head> = async {
        let! result = tryHead store stream
        return ok (sprintf "the head of %s" stream) result
    }

    let names (store: StreamStore) : Async<string list> = async {
        let! result = Reply.toAsync ((StreamStore.streams store).Names())
        return ok "the names" result
    }

    let keyed (store: StreamStore) (stream: string) (key: string) (expected: Head) (rows: Row list) =
        Reply.toAsync ((keyedOf store).Append stream key expected rows)

    let trySave (store: StreamStore) (stream: string) (checkpoint: Checkpoint) =
        Reply.toAsync ((checkpointsOf store).Save stream checkpoint)

    let save (store: StreamStore) (stream: string) (checkpoint: Checkpoint) : Async<unit> = async {
        let! result = trySave store stream checkpoint
        return ok (sprintf "a checkpoint of %s at %d" stream checkpoint.Seq) result
    }

    let latest (store: StreamStore) (stream: string) (upTo: int) : Async<Checkpoint option> = async {
        let! result = Reply.toAsync ((checkpointsOf store).Latest stream upTo)
        return ok (sprintf "the latest checkpoint of %s at or below %d" stream upTo) result
    }

    let checkpoints (store: StreamStore) (stream: string) : Async<Checkpoint list> = async {
        let! result = Reply.toAsync ((checkpointsOf store).List stream)
        return ok (sprintf "the checkpoints of %s" stream) result
    }

    let tryCompact (store: StreamStore) (stream: string) (through: int) =
        Reply.toAsync ((checkpointsOf store).Compact stream through)

    let feed (store: StreamStore) (after: int64) (count: int) : Async<FeedEntry list> = async {
        let! result = Reply.toAsync ((feedOf store).Read after count)
        return ok (sprintf "a feed read after %d" after) result
    }

    let retire (store: StreamStore) (stream: string) : Async<unit> = async {
        let retire =
            StreamStore.retire store
            |> Option.defaultWith (fun () -> failwith "the store claims no retire")

        let! result = Reply.toAsync (retire.Retire stream)
        return ok (sprintf "the retire of %s" stream) result
    }

    let release (store: StreamStore) (stream: string) : Async<unit> = async {
        let hold =
            StreamStore.hold store
            |> Option.defaultWith (fun () -> failwith "the store claims no hold")

        let! result = Reply.toAsync (hold.Release stream)
        return ok (sprintf "the release of %s" stream) result
    }

/// Acts started together, for the laws about acts that race (DECISIONS.md D9). The same code on both hosts: on .NET,
/// `Async.Parallel` starts each act on a thread-pool thread, and each waits until every act has arrived or until a
/// moment the first to arrive set, whichever comes first, so the acts that are running leave together on real
/// threads even when there are fewer threads than acts; under Fable there is one thread, each act waits out that
/// moment alone, and the acts interleave wherever a store's reply waits.
module internal Race =

    /// How long, in ticks of 100 nanoseconds, the acts wait for one another after the first arrives: 2 ms.
    let private window = 20000L

    /// Run `acts` together, answering each one's result in order.
    let together (acts: (unit -> Async<'a>) list) : Async<'a list> =
        let n = List.length acts
        let arrived = ref 0
        let deadline = ref 0L

        let arrive () =
            lock arrived (fun () ->
                if arrived.Value = 0 then
                    deadline.Value <- System.DateTime.UtcNow.Ticks + window

                arrived.Value <- arrived.Value + 1
                deadline.Value)

        let allHere () =
            lock arrived (fun () -> arrived.Value >= n)

        let wait (until: int64) =
            while not (allHere ()) && System.DateTime.UtcNow.Ticks < until do
                ()

        let racer (act: unit -> Async<'a>) = async {
            wait (arrive ())
            return! act ()
        }

        async {
            let! results = acts |> List.map racer |> Async.Parallel
            return List.ofArray results
        }

/// Rows for a law to append: numbered from a head, each linked to the one before it, with hashes no store checks.
module internal Rows =

    /// Rows after `head`, one per body, their hashes named by `tag` and their sequence.
    let after (head: Head) (tag: string) (bodies: string list) : Row list =
        bodies
        |> List.mapi (fun i body -> head.Seq + 1 + i, body)
        |> List.fold
            (fun (prev, acc) (seq, body) ->
                let hash = sprintf "%s-%d" tag seq

                hash,
                {
                    Seq = seq
                    Prev = prev
                    Hash = hash
                    Body = body
                }
                :: acc)
            (head.Hash, [])
        |> snd
        |> List.rev

    /// `n` rows after `head`.
    let count (head: Head) (tag: string) (n: int) : Row list =
        after head tag (List.init n (fun i -> sprintf "{\"%s\":%d}" tag (head.Seq + 1 + i)))

    /// The head a stream stands at after `rows`, appended at `head`.
    let headAfter (head: Head) (rows: Row list) : Head =
        rows |> List.tryLast |> Option.map Head.ofRow |> Option.defaultValue head
