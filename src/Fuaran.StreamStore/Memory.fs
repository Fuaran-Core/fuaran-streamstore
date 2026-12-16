// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

/// One stream as the memory store holds it.
type internal Lane = {
    Head: Head
    /// The rows the stream still holds, by sequence.
    Rows: Map<int, Row>
    /// The receipt each key's first append answered.
    Keys: Map<string, Head>
    Checkpoints: Map<int, Checkpoint>
    /// Each held row's feed position, by sequence.
    Positions: Map<int, int64>
}

/// The memory store's whole state: a value, so every act is a pure step from one state to the next, and an act that
/// refuses leaves the state it was given.
type internal Memory = {
    Lanes: Map<string, Lane>
    /// The stream and sequence of the row at each feed position.
    Feed: Map<int64, string * int>
    /// The last feed position given out.
    Last: int64
}

/// The pure model of the base acts and of each capability the memory store offers (DECISIONS.md D8): every act is a
/// function of the state that answers the next state with its reply.
module internal MemoryModel =

    let empty: Memory = {
        Lanes = Map.empty
        Feed = Map.empty
        Last = 0L
    }

    let private emptyLane: Lane = {
        Head = Head.empty
        Rows = Map.empty
        Keys = Map.empty
        Checkpoints = Map.empty
        Positions = Map.empty
    }

    let private lane (m: Memory) (stream: string) : Lane =
        m.Lanes |> Map.tryFind stream |> Option.defaultValue emptyLane

    let head (m: Memory) (stream: string) : Head = (lane m stream).Head

    /// The first row not at the next place from `expected`, as the place it should have and the place it names.
    let private misplaced (expected: Head) (rows: Row list) : (int * int) option =
        rows
        |> List.mapi (fun i (r: Row) -> expected.Seq + 1 + i, r.Seq)
        |> List.tryFind (fun (want, got) -> want <> got)

    let append (m: Memory) (stream: string) (expected: Head) (rows: Row list) : Result<Memory * Head, AppendRefusal> =
        let l = lane m stream

        if l.Head <> expected then
            Error(AppendRefusal.Stale(expected, l.Head))
        else
            match misplaced expected rows with
            | Some(want, got) -> Error(AppendRefusal.Misplaced(want, got))
            | None when List.isEmpty rows -> Ok(m, expected)
            | None ->
                let (lane', feed', last') =
                    rows
                    |> List.fold
                        (fun (l: Lane, feed, last) (r: Row) ->
                            let position = last + 1L

                            {
                                l with
                                    Head = Head.ofRow r
                                    Rows = Map.add r.Seq r l.Rows
                                    Positions = Map.add r.Seq position l.Positions
                            },
                            Map.add position (stream, r.Seq) feed,
                            position)
                        (l, m.Feed, m.Last)

                Ok(
                    {
                        Lanes = Map.add stream lane' m.Lanes
                        Feed = feed'
                        Last = last'
                    },
                    lane'.Head
                )

    /// The rows between two places, found place by place: a stream's rows are every place from the lowest it still
    /// holds to its head, so the work is bounded by the range asked, never by the stream's length.
    let read (m: Memory) (stream: string) (from: int) (upTo: int) : Row list =
        let l = lane m stream

        if Map.isEmpty l.Rows then
            []
        else
            let lowest = max from (fst (Map.minKeyValue l.Rows))
            let highest = min upTo l.Head.Seq
            [ for seq in lowest..highest -> Map.find seq l.Rows ]

    let names (m: Memory) : string list =
        m.Lanes
        |> Map.toList
        |> List.filter (fun (_, l) -> l.Head <> Head.empty)
        |> List.map fst
        |> List.sortWith (fun a b -> System.String.CompareOrdinal(a, b))

    let appendKeyed
        (m: Memory)
        (stream: string)
        (key: string)
        (expected: Head)
        (rows: Row list)
        : Result<Memory * KeyedOutcome, AppendRefusal> =
        match (lane m stream).Keys |> Map.tryFind key with
        | Some receipt -> Ok(m, KeyedOutcome.Duplicate receipt)
        // No rows: decided by the head alone, nothing lands, and the key stays fresh (DECISIONS.md D10).
        | None when List.isEmpty rows ->
            append m stream expected rows
            |> Result.map (fun (m', head) -> m', KeyedOutcome.Appended head)
        | None ->
            append m stream expected rows
            |> Result.map (fun (m', receipt) ->
                let l = lane m' stream

                {
                    m' with
                        Lanes =
                            Map.add
                                stream
                                {
                                    l with
                                        Keys = Map.add key receipt l.Keys
                                }
                                m'.Lanes
                },
                KeyedOutcome.Appended receipt)

    let save (m: Memory) (stream: string) (checkpoint: Checkpoint) : Result<Memory, string> =
        let l = lane m stream

        if l.Head = Head.empty then
            Error "the stream has never been appended: there is nothing for a checkpoint to stand for"
        elif checkpoint.Seq < 0 || checkpoint.Seq > l.Head.Seq then
            Error(sprintf "a checkpoint at %d lies outside the stream, whose head is at %d" checkpoint.Seq l.Head.Seq)
        elif Map.containsKey checkpoint.Seq l.Checkpoints then
            Error(sprintf "the stream already holds a checkpoint at %d" checkpoint.Seq)
        else
            Ok {
                m with
                    Lanes =
                        Map.add
                            stream
                            {
                                l with
                                    Checkpoints = Map.add checkpoint.Seq checkpoint l.Checkpoints
                            }
                            m.Lanes
            }

    let latest (m: Memory) (stream: string) (upTo: int) : Checkpoint option =
        (lane m stream).Checkpoints
        |> Map.toList
        |> List.filter (fun (seq, _) -> seq <= upTo)
        |> List.tryLast
        |> Option.map snd

    let checkpoints (m: Memory) (stream: string) : Checkpoint list =
        (lane m stream).Checkpoints |> Map.toList |> List.map snd

    let compact (m: Memory) (stream: string) (through: int) : Result<Memory * Compaction, string> =
        let l = lane m stream

        if not (Map.containsKey through l.Checkpoints) then
            Error(sprintf "the stream holds no checkpoint at %d to compact through" through)
        else
            let goneRows = l.Rows |> Map.filter (fun seq _ -> seq <= through)
            let goneCheckpoints = l.Checkpoints |> Map.filter (fun seq _ -> seq < through)

            let goneFeed =
                l.Positions
                |> Map.filter (fun seq _ -> seq <= through)
                |> Map.toList
                |> List.map snd

            Ok(
                {
                    m with
                        Lanes =
                            Map.add
                                stream
                                {
                                    l with
                                        Rows = l.Rows |> Map.filter (fun seq _ -> seq > through)
                                        Positions = l.Positions |> Map.filter (fun seq _ -> seq > through)
                                        Checkpoints = l.Checkpoints |> Map.filter (fun seq _ -> seq >= through)
                                }
                                m.Lanes
                        Feed = goneFeed |> List.fold (fun feed position -> Map.remove position feed) m.Feed
                },
                {
                    Rows = goneRows.Count
                    Checkpoints = goneCheckpoints.Count
                }
            )

    /// Up to `count` entries after a position, found position by position from the first one held: the work is the
    /// entries answered plus the positions a compaction or a retire removed between them, never the feed's length
    /// (DECISIONS.md D8).
    let feed (m: Memory) (after: int64) (count: int) : FeedEntry list =
        if count <= 0 || after >= m.Last || Map.isEmpty m.Feed then
            []
        else
            let rec gather (position: int64) (left: int) (acc: FeedEntry list) =
                if left = 0 || position > m.Last then
                    List.rev acc
                else
                    match Map.tryFind position m.Feed with
                    | Some(stream, seq) ->
                        let entry = {
                            Position = position
                            Stream = stream
                            Row = (lane m stream).Rows |> Map.find seq
                        }

                        gather (position + 1L) (left - 1) (entry :: acc)
                    | None -> gather (position + 1L) left acc

            gather (max (after + 1L) (fst (Map.minKeyValue m.Feed))) count []

    let retire (m: Memory) (stream: string) : Memory =
        let l = lane m stream

        {
            m with
                Lanes = Map.remove stream m.Lanes
                Feed = l.Positions |> Map.fold (fun feed _ position -> Map.remove position feed) m.Feed
        }

/// The memory store (DECISIONS.md D8): the pure model held in one cell, on both hosts. Its acts may be called from
/// several threads at once: each step from one state to the next is taken under one lock, and each read takes one
/// state under it, so a step is atomic and a read sees one state; the caller's callback is called after the lock is
/// released, so a callback that acts on the store again, or waits on another thread's act, holds no one up. It answers
/// every act before the act returns, declares `Volatile`, and claims keyed append, checkpoints, the feed and retire. A
/// hold has no meaning for a store no other process can reach, so it claims none.
[<RequireQualifiedAccess>]
module MemoryStore =

    /// A new, empty memory store.
    let create () : StreamStore =
        // The cell is also the lock. Under Fable, with one thread, `lock` runs its body.
        let state = ref MemoryModel.empty

        /// A reply that reads one state when it is asked for: the state is taken under the lock, and read, and
        /// answered, outside it.
        let reading (f: Memory -> 'a) : Reply<Result<'a, string>> =
            fun answer ->
                let m = lock state (fun () -> state.Value)
                answer (Ok(f m))

        /// A reply that takes a step when it is asked for, under the lock, and answers outside it: a refusal leaves
        /// the state as it was.
        let stepping (f: Memory -> Result<Memory * 'a, 'e>) : Reply<Result<'a, 'e>> =
            fun answer ->
                let result =
                    lock state (fun () ->
                        match f state.Value with
                        | Ok(next, value) ->
                            state.Value <- next
                            Ok value
                        | Error e -> Error e)

                answer result

        let streams: Streams = {
            Append = fun stream expected rows -> stepping (fun m -> MemoryModel.append m stream expected rows)
            Read = fun stream from upTo -> reading (fun m -> MemoryModel.read m stream from upTo)
            Head = fun stream -> reading (fun m -> MemoryModel.head m stream)
            Names = fun () -> reading MemoryModel.names
            Durability = Durability.Volatile
        }

        StreamStore.create streams
        |> StreamStore.withKeyed {
            Append =
                fun stream key expected rows -> stepping (fun m -> MemoryModel.appendKeyed m stream key expected rows)
        }
        |> StreamStore.withCheckpoints {
            Save =
                fun stream checkpoint ->
                    stepping (fun m -> MemoryModel.save m stream checkpoint |> Result.map (fun m' -> m', ()))
            Latest = fun stream upTo -> reading (fun m -> MemoryModel.latest m stream upTo)
            List = fun stream -> reading (fun m -> MemoryModel.checkpoints m stream)
            Compact = fun stream through -> stepping (fun m -> MemoryModel.compact m stream through)
        }
        |> StreamStore.withFeed {
            Read = fun after count -> reading (fun m -> MemoryModel.feed m after count)
        }
        |> StreamStore.withRetire {
            Retire = fun stream -> stepping (fun m -> Ok(MemoryModel.retire m stream, ()))
        }
