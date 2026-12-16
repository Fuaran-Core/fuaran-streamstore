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

    let read (m: Memory) (stream: string) (from: int) (upTo: int) : Row list =
        (lane m stream).Rows
        |> Map.toList
        |> List.filter (fun (seq, _) -> seq >= from && seq <= upTo)
        |> List.map snd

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

        if checkpoint.Seq < 0 || checkpoint.Seq > l.Head.Seq then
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

    let feed (m: Memory) (after: int64) (count: int) : FeedEntry list =
        if count <= 0 then
            []
        else
            m.Feed
            |> Map.toList
            |> List.filter (fun (position, _) -> position > after)
            |> List.truncate count
            |> List.map (fun (position, (stream, seq)) -> {
                Position = position
                Stream = stream
                Row = (lane m stream).Rows |> Map.find seq
            })

    let retire (m: Memory) (stream: string) : Memory =
        let l = lane m stream

        {
            m with
                Lanes = Map.remove stream m.Lanes
                Feed = l.Positions |> Map.fold (fun feed _ position -> Map.remove position feed) m.Feed
        }

/// The memory store (DECISIONS.md D8): the pure model held in one cell, on both hosts. It answers every act before the
/// act returns, declares `Volatile`, and claims keyed append, checkpoints, the feed and retire. A hold has no meaning
/// for a store no other process can reach, so it claims none.
[<RequireQualifiedAccess>]
module MemoryStore =

    /// A new, empty memory store.
    let create () : StreamStore =
        let state = ref MemoryModel.empty

        /// A reply that reads the state when it is asked for.
        let reading (f: Memory -> 'a) : Reply<Result<'a, string>> =
            fun answer -> answer (Ok(f state.Value))

        /// A reply that takes a step when it is asked for: a refusal leaves the state as it was.
        let stepping (f: Memory -> Result<Memory * 'a, 'e>) : Reply<Result<'a, 'e>> =
            fun answer ->
                let result =
                    match f state.Value with
                    | Ok(next, value) ->
                        state.Value <- next
                        Ok value
                    | Error e -> Error e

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
