// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The extracted model (`proofs/oracle/StreamStoreModel.fs`, written by the prover from `proofs/StreamStoreModel.fst`)
/// wrapped as a store, so the law kit can be run over the proved model itself, and its answers translated to the port's
/// types, so the differential can compare it with the shipped memory store. The wrapper holds the model's state in one
/// cell and takes each act as `MemoryStore.create` does: the next state on an answer, the same state on a refusal, one
/// step under one lock, the callback called outside it. It adds nothing to an answer the model gives but its type.
module Fuaran.StreamStore.Tests.ModelStore

open Fuaran.StreamStore

type private M<'t when 't: equality> = StreamStoreModel.memory<'t>

/// The empty head's hash: `Head.empty.Hash`.
let blank = ""

/// The order the store answers its names in.
let before (a: string) (b: string) : bool = System.String.CompareOrdinal(a, b) < 0

let toHead (h: Head) : StreamStoreModel.head<string> = {
    h_seq = bigint h.Seq
    h_hash = h.Hash
}

let ofHead (h: StreamStoreModel.head<string>) : Head = { Seq = int h.h_seq; Hash = h.h_hash }

let toRow (r: Row) : StreamStoreModel.row<string> = {
    r_seq = bigint r.Seq
    r_prev = r.Prev
    r_hash = r.Hash
    r_body = r.Body
}

let ofRow (r: StreamStoreModel.row<string>) : Row = {
    Seq = int r.r_seq
    Prev = r.r_prev
    Hash = r.r_hash
    Body = r.r_body
}

let toCheckpoint (c: Checkpoint) : StreamStoreModel.checkpoint<string> = {
    c_seq = bigint c.Seq
    c_hash = c.Hash
    c_body = c.Body
}

let ofCheckpoint (c: StreamStoreModel.checkpoint<string>) : Checkpoint = {
    Seq = int c.c_seq
    Hash = c.c_hash
    Body = c.c_body
}

let ofEntry (e: StreamStoreModel.entry<string>) : FeedEntry = {
    Position = int64 e.e_pos
    Stream = e.e_stream
    Row = ofRow e.e_row
}

let ofOpt (o: StreamStoreModel.opt<'a>) : 'a option =
    match o with
    | StreamStoreModel.OSome x -> Some x
    | StreamStoreModel.ONone -> None

let ofRefusal (r: StreamStoreModel.refusal<string>) : AppendRefusal =
    match r with
    | StreamStoreModel.Stale(expected, actual) -> AppendRefusal.Stale(ofHead expected, ofHead actual)
    | StreamStoreModel.Misplaced(want, got) -> AppendRefusal.Misplaced(int want, int got)

/// The memory store's message for each refusal of a checkpoint act, word for word.
let ofCpRefusal (r: StreamStoreModel.cp_refusal) : string =
    match r with
    | StreamStoreModel.NeverAppended ->
        "the stream has never been appended: there is nothing for a checkpoint to stand for"
    | StreamStoreModel.Outside(at, head) ->
        sprintf "a checkpoint at %d lies outside the stream, whose head is at %d" (int at) (int head)
    | StreamStoreModel.AlreadyAt at -> sprintf "the stream already holds a checkpoint at %d" (int at)
    | StreamStoreModel.NoCheckpointAt at -> sprintf "the stream holds no checkpoint at %d to compact through" (int at)

let ofKeyed (o: StreamStoreModel.keyed_outcome<string>) : KeyedOutcome =
    match o with
    | StreamStoreModel.Appended h -> KeyedOutcome.Appended(ofHead h)
    | StreamStoreModel.Duplicate h -> KeyedOutcome.Duplicate(ofHead h)

/// What the wrapper does to the model's answers. `Sound` adds nothing; each other case is a model broken on purpose,
/// which the law named against it must fail.
type Flaw =
    | Sound
    /// A Stale refusal names the head the caller expected, not the head the store holds.
    | StaleNamesExpected

/// The extracted model as a store: the base acts, keyed append, checkpoints, the feed and retire, as the memory store
/// claims them. Volatile, as the memory store declares.
let create (flaw: Flaw) : StreamStore =
    let state = ref (StreamStoreModel.empty ())

    let reading (f: M<string> -> 'a) : Reply<Result<'a, string>> =
        fun answer ->
            let m = lock state (fun () -> state.Value)
            answer (Ok(f m))

    let stepping (f: M<string> -> Result<M<string> * 'a, 'e>) : Reply<Result<'a, 'e>> =
        fun answer ->
            let result =
                lock state (fun () ->
                    match f state.Value with
                    | Ok(next, value) ->
                        state.Value <- next
                        Ok value
                    | Error e -> Error e)

            answer result

    let landed
        (result: StreamStoreModel.res<StreamStoreModel.pair<M<string>, 'a>, 'e>)
        (ofA: 'a -> 'b)
        (ofE: 'e -> 'f)
        =
        match result with
        | StreamStoreModel.Good p -> Ok(p.first, ofA p.second)
        | StreamStoreModel.Bad e -> Error(ofE e)

    let refusal (r: StreamStoreModel.refusal<string>) : AppendRefusal =
        match flaw, ofRefusal r with
        | StaleNamesExpected, AppendRefusal.Stale(expected, _) -> AppendRefusal.Stale(expected, expected)
        | _, refused -> refused

    let streams: Streams = {
        Append =
            fun stream expected rows ->
                stepping (fun m ->
                    landed
                        (StreamStoreModel.append_at blank m stream (toHead expected) (List.map toRow rows))
                        ofHead
                        refusal)
        Read =
            fun stream from upTo ->
                reading (fun m ->
                    StreamStoreModel.read blank m stream (bigint from) (bigint upTo)
                    |> List.map ofRow)
        Head = fun stream -> reading (fun m -> ofHead (StreamStoreModel.head_of blank m stream))
        Names = fun () -> reading (fun m -> StreamStoreModel.names blank before m)
        Durability = Durability.Volatile
    }

    StreamStore.create streams
    |> StreamStore.withKeyed {
        Append =
            fun stream key expected rows ->
                stepping (fun m ->
                    landed
                        (StreamStoreModel.append_keyed blank m stream key (toHead expected) (List.map toRow rows))
                        ofKeyed
                        refusal)
    }
    |> StreamStore.withCheckpoints {
        Save =
            fun stream checkpoint ->
                stepping (fun m ->
                    match StreamStoreModel.save blank m stream (toCheckpoint checkpoint) with
                    | StreamStoreModel.Good m' -> Ok(m', ())
                    | StreamStoreModel.Bad e -> Error(ofCpRefusal e))
        Latest =
            fun stream upTo ->
                reading (fun m ->
                    StreamStoreModel.latest blank m stream (bigint upTo)
                    |> ofOpt
                    |> Option.map ofCheckpoint)
        List = fun stream -> reading (fun m -> StreamStoreModel.checkpoints blank m stream |> List.map ofCheckpoint)
        Compact =
            fun stream through ->
                stepping (fun m ->
                    landed
                        (StreamStoreModel.compact blank m stream (bigint through))
                        (fun (c: StreamStoreModel.compaction) -> {
                            Rows = int c.gone_rows
                            Checkpoints = int c.gone_cps
                        })
                        ofCpRefusal)
    }
    |> StreamStore.withFeed {
        Read =
            fun after count ->
                reading (fun m ->
                    StreamStoreModel.feed_read blank m (bigint after) (bigint count)
                    |> List.map ofEntry)
    }
    |> StreamStore.withRetire {
        Retire = fun stream -> stepping (fun m -> Ok(StreamStoreModel.retire blank m stream, ()))
    }
