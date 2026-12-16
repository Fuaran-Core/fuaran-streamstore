// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Stores built for the suite: a small store that claims the hold, a memory store that declares it survives a
/// restart, and the deliberately broken stores, each of which a named law must fail.
module Fuaran.StreamStore.Tests.Stores

open System.Collections.Generic
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing

/// A store with the base acts of `streams` and every capability `store` claims.
let private rebuild (store: StreamStore) (streams: Streams) : StreamStore =
    let attach (f: 'c -> StreamStore -> StreamStore) (c: 'c option) (s: StreamStore) =
        match c with
        | Some c -> f c s
        | None -> s

    StreamStore.create streams
    |> attach StreamStore.withKeyed (StreamStore.keyed store)
    |> attach StreamStore.withCheckpoints (StreamStore.checkpoints store)
    |> attach StreamStore.withFeed (StreamStore.feed store)
    |> attach StreamStore.withHold (StreamStore.hold store)
    |> attach StreamStore.withRetire (StreamStore.retire store)

// ---------------------------------------------------------------------------------------------------------------------
//  The hold store: memory storage that several handles reach, as several processes reach one file. The first handle to
//  act on a stream holds it until it releases it or ends. The flags break it for the hold laws' broken stores.
// ---------------------------------------------------------------------------------------------------------------------

type HoldFlaw =
    | Sound
    /// A rival is never refused.
    | NoRefusal
    /// A release gives nothing up.
    | ReleaseKeeps
    /// A hold on any stream holds every stream.
    | WholeStore
    /// A handle that ends keeps its holds.
    | AbandonKeeps

type private Backing() =
    member val Inner: Streams = StreamStore.streams (MemoryStore.create ())
    member val Holders = Dictionary<string, int>()
    member val Next = 0 with get, set

/// A handle on `backing`, and the act that ends it without a release.
let private handle (flaw: HoldFlaw) (backing: Backing) : StreamStore * (unit -> unit) =
    backing.Next <- backing.Next + 1
    let me = backing.Next

    let keyOf (stream: string) =
        if flaw = WholeStore then "*" else stream

    /// The handle holding `stream` against this one, or `None` once this one holds it.
    let rival (stream: string) : int option =
        lock backing.Holders (fun () ->
            match backing.Holders.TryGetValue(keyOf stream) with
            | true, holder when holder <> me && flaw <> NoRefusal -> Some holder
            | true, _ -> None
            | _ ->
                backing.Holders[keyOf stream] <- me
                None)

    let guarded (stream: string) (refused: string -> 'a) (act: Reply<'a>) : Reply<'a> =
        fun answer ->
            match rival stream with
            | Some holder -> answer (refused (sprintf "handle %d holds %s" holder stream))
            | None -> act answer

    let streams: Streams = {
        Append =
            fun stream expected rows ->
                guarded stream (AppendRefusal.Held >> Error) (backing.Inner.Append stream expected rows)
        Read = fun stream from upTo -> guarded stream Error (backing.Inner.Read stream from upTo)
        Head = fun stream -> guarded stream Error (backing.Inner.Head stream)
        Names = backing.Inner.Names
        Durability = Durability.Volatile
    }

    let release (stream: string) : Reply<Result<unit, string>> =
        fun answer ->
            lock backing.Holders (fun () ->
                match backing.Holders.TryGetValue(keyOf stream) with
                | true, holder when holder = me && flaw <> ReleaseKeeps ->
                    backing.Holders.Remove(keyOf stream) |> ignore
                | _ -> ())

            answer (Ok())

    let abandon () =
        if flaw <> AbandonKeeps then
            lock backing.Holders (fun () ->
                for key in List.ofSeq backing.Holders.Keys do
                    if backing.Holders[key] = me then
                        backing.Holders.Remove key |> ignore)

    StreamStore.create streams |> StreamStore.withHold { Release = release }, abandon

/// The hold store as a subject: a fresh store is a new backing's first handle, a rival is another handle on the
/// backing of the store it is given, and an abandon ends a handle.
let holdSubject (name: string) (flaw: HoldFlaw) : Subject =
    let handles = ResizeArray<StreamStore * Backing * (unit -> unit)>()

    let find (store: StreamStore) =
        handles |> Seq.find (fun (s, _, _) -> obj.ReferenceEquals(s, store))

    let openOn (backing: Backing) =
        let store, abandon = handle flaw backing
        handles.Add((store, backing, abandon))
        store

    {
        Name = name
        Fresh = fun () -> openOn (Backing())
        Reopen = None
        Rival =
            Some(fun store ->
                let _, backing, _ = find store
                openOn backing)
        Abandon =
            Some(fun store ->
                let _, _, abandon = find store
                abandon ())
    }

/// A memory store that declares it survives a restart, reopened over the same state, or, when `loses`, over nothing.
let durableSubject (name: string) (loses: bool) : Subject =
    let declare (store: StreamStore) =
        rebuild store {
            StreamStore.streams store with
                Durability = Durability.SurvivesRestart
        }

    {
        Subject.ofFresh name (fun () -> declare (MemoryStore.create ())) with
            Reopen =
                Some(fun store ->
                    if loses then
                        declare (MemoryStore.create ())
                    else
                        declare store)
    }

// ---------------------------------------------------------------------------------------------------------------------
//  The broken stores: each a memory store with one act made wrong.
// ---------------------------------------------------------------------------------------------------------------------

/// A memory store whose base acts `f` rewrites, given the memory store's own.
let private breakStreams (f: Streams -> Streams) () : StreamStore =
    let store = MemoryStore.create ()
    rebuild store (f (StreamStore.streams store))

/// A memory store whose capabilities `f` rewrites, given the memory store.
let private breakStore (f: StreamStore -> StreamStore) () : StreamStore = f (MemoryStore.create ())

let private checkpointsOf (store: StreamStore) = (StreamStore.checkpoints store).Value
let private feedOf (store: StreamStore) = (StreamStore.feed store).Value
let private retireOf (store: StreamStore) = (StreamStore.retire store).Value

/// Keyed append kept in a table of its own: `scope` names the table a key lives in, `forget` is called with the
/// table on each compaction and retire, and `recordRefused` records a key whose append was refused.
let private ownKeys
    (scope: string -> string -> string)
    (onCompact: Dictionary<string, Head> -> string -> unit)
    (onRetire: Dictionary<string, Head> -> string -> unit)
    (recordRefused: bool)
    (store: StreamStore)
    : StreamStore =
    let keys = Dictionary<string, Head>()
    let streams = StreamStore.streams store

    let keyed: Keyed = {
        Append =
            fun stream key expected rows ->
                fun answer ->
                    match keys.TryGetValue(scope stream key) with
                    | true, receipt -> answer (Ok(KeyedOutcome.Duplicate receipt))
                    | _ ->
                        streams.Append stream expected rows (fun result ->
                            match result with
                            | Ok head ->
                                keys[scope stream key] <- head
                                answer (Ok(KeyedOutcome.Appended head))
                            | Error e ->
                                if recordRefused then
                                    keys[scope stream key] <- expected

                                answer (Error e))
    }

    let c = checkpointsOf store
    let r = retireOf store

    store
    |> StreamStore.withKeyed keyed
    |> StreamStore.withCheckpoints {
        c with
            Compact =
                fun stream through ->
                    onCompact keys stream
                    c.Compact stream through
    }
    |> StreamStore.withRetire {
        Retire =
            fun stream ->
                onRetire keys stream
                r.Retire stream
    }

let private scoped (stream: string) (key: string) = stream + "\n" + key

let private forgetStream (keys: Dictionary<string, Head>) (stream: string) =
    for k in List.ofSeq keys.Keys do
        if k.StartsWith(stream + "\n") then
            keys.Remove k |> ignore

let private keep (_: Dictionary<string, Head>) (_: string) = ()

/// A feed rewritten as `f` of every entry the memory store's feed holds, then read after a position, up to a count.
let private feedOver (f: FeedEntry list -> FeedEntry list) (store: StreamStore) : StreamStore =
    let inner = feedOf store

    store
    |> StreamStore.withFeed {
        Read =
            fun after count ->
                inner.Read 0L System.Int32.MaxValue
                |> Reply.map (
                    Result.map (fun all ->
                        f all
                        |> List.filter (fun e -> e.Position > after)
                        |> List.truncate (max 0 count))
                )
    }

/// A store whose guards are checked apart from the writes they guard: the head, and a keyed append's key, are read
/// when the act is asked for, and the rows written afterwards without a second look. With no `pause`, it answers later
/// and writes after a wait, so racing acts all pass the check on either host. With one, it answers at once with no
/// lock, as a store does that forgets its acts may be called from several threads at once, and runs the pause between
/// the check and the write: only real threads find it out, and a pause that blocks makes them find it every time.
let checkThenWrite (pause: (unit -> unit) option) () : StreamStore =
    let held = ref Map.empty<string, Row list>
    let keys = ref Map.empty<string * string, Head>

    let rowsOf (stream: string) =
        Map.tryFind stream held.Value |> Option.defaultValue []

    let headOf (stream: string) =
        rowsOf stream
        |> List.tryLast
        |> Option.map Head.ofRow
        |> Option.defaultValue Head.empty

    /// Write after the wait, or at once.
    let afterwards (write: unit -> 'a) : Reply<'a> =
        match pause with
        | None ->
            fun answer ->
                Async.StartWithContinuations(
                    async {
                        do! Async.Sleep 1
                        return write ()
                    },
                    answer,
                    raise,
                    raise
                )
        | Some pause ->
            fun answer ->
                pause ()
                answer (write ())

    let write (stream: string) (expected: Head) (rows: Row list) () =
        held.Value <- Map.add stream (rowsOf stream @ rows) held.Value
        rows |> List.tryLast |> Option.map Head.ofRow |> Option.defaultValue expected

    let append (stream: string) (expected: Head) (rows: Row list) : Reply<Result<Head, AppendRefusal>> =
        fun answer ->
            let actual = headOf stream

            if actual <> expected then
                answer (Error(AppendRefusal.Stale(expected, actual)))
            else
                afterwards (write stream expected rows >> Ok) answer

    StreamStore.create {
        Append = append
        Read =
            fun stream from upTo ->
                fun answer -> answer (Ok(rowsOf stream |> List.filter (fun r -> r.Seq >= from && r.Seq <= upTo)))
        Head = fun stream -> fun answer -> answer (Ok(headOf stream))
        Names =
            fun () ->
                fun answer ->
                    answer (
                        Ok(
                            held.Value
                            |> Map.toList
                            |> List.map fst
                            |> List.sortWith (fun a b -> System.String.CompareOrdinal(a, b))
                        )
                    )
        Durability = Durability.Volatile
    }
    |> StreamStore.withKeyed {
        Append =
            fun stream key expected rows ->
                fun answer ->
                    match Map.tryFind (stream, key) keys.Value with
                    | Some receipt -> answer (Ok(KeyedOutcome.Duplicate receipt))
                    | None ->
                        let actual = headOf stream

                        if actual <> expected then
                            answer (Error(AppendRefusal.Stale(expected, actual)))
                        else
                            afterwards
                                (fun () ->
                                    let receipt = write stream expected rows ()
                                    keys.Value <- Map.add (stream, key) receipt keys.Value
                                    Ok(KeyedOutcome.Appended receipt))
                                answer
    }

/// The broken stores, each with the law it must fail. Every law of the kit is named here at least once.
let broken: (string * Subject) list =
    let memory (name: string) (fresh: unit -> StreamStore) = Subject.ofFresh name fresh

    [
        "an empty stream has the empty head, no rows and no name",
        memory
            "an empty stream's head names a genesis"
            (breakStreams (fun s -> {
                s with
                    Head =
                        fun stream ->
                            s.Head stream
                            |> Reply.map (
                                Result.map (fun h -> if h = Head.empty then { Seq = 0; Hash = "genesis" } else h)
                            )
            }))

        "an append at the head lands every row, in order, and answers the last row's head",
        memory
            "an append answers a head with no hash"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            s.Append stream expected rows
                            |> Reply.map (Result.map (fun h -> { h with Hash = "" }))
            }))

        "an append at a stale head writes nothing and names the head the store holds",
        memory
            "the head guard compares sequences alone"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            s.Head stream
                            |> Reply.bind (fun actual ->
                                match actual with
                                | Ok actual when actual.Seq = expected.Seq -> s.Append stream actual rows
                                | _ -> s.Append stream expected rows)
            }))

        "an append lands every row or none: a row out of place writes nothing",
        memory
            "an append lands the rows before the one out of place"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            s.Append stream expected rows
                            |> Reply.bind (fun result ->
                                match result with
                                | Error(AppendRefusal.Misplaced(want, _)) when want > expected.Seq + 1 ->
                                    s.Append stream expected (rows |> List.filter (fun r -> r.Seq < want))
                                    |> Reply.map (fun _ -> result)
                                | _ -> Reply.now result)
            }))

        "an empty append at the head writes nothing and answers the head",
        memory
            "an empty append answers the empty head"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            if List.isEmpty rows then
                                Reply.now (Ok Head.empty)
                            else
                                s.Append stream expected rows
            }))

        "a read answers the rows between two sequences, both included, and nothing else",
        memory
            "a read leaves out its last sequence"
            (breakStreams (fun s -> {
                s with
                    Read =
                        fun stream from upTo ->
                            s.Read stream from (if upTo = System.Int32.MaxValue then upTo else upTo - 1)
            }))

        "streams are independent, and the names are each stream with a row, once, in ordinal order",
        memory
            "the names come in reverse"
            (breakStreams (fun s -> {
                s with
                    Names = fun () -> s.Names() |> Reply.map (Result.map List.rev)
            }))

        "of several appends racing one head, exactly one lands, and every other answers Stale naming the winner's head",
        memory "the head is checked before a wait and the rows written after it" (checkThenWrite None)

        "keyed appends racing under one key write once, and every one answers the same receipt",
        memory "the key is checked before a wait and the rows written after it" (checkThenWrite None)

        "a refused append leaves no stream behind",
        memory
            "a refused append names its stream"
            (breakStreams (fun s ->
                let tried = HashSet<string>()

                {
                    s with
                        Append =
                            fun stream expected rows ->
                                tried.Add stream |> ignore
                                s.Append stream expected rows
                        Names =
                            fun () ->
                                s.Names()
                                |> Reply.map (
                                    Result.map (fun names -> List.distinct (names @ List.ofSeq tried) |> List.sort)
                                )
                }))

        "a body is any text, kept byte for byte",
        memory
            "a body is trimmed"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            s.Append stream expected (rows |> List.map (fun r -> { r with Body = r.Body.Trim() }))
            }))

        "the store keeps the links it is given and checks none",
        memory
            "the store checks a row's link"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            match rows with
                            | first :: _ when first.Prev <> expected.Hash ->
                                Reply.now (Error(AppendRefusal.Unavailable "the row does not link to the head"))
                            | _ -> s.Append stream expected rows
            }))

        "a key's first append writes and answers its head; every later call writes nothing and answers that receipt",
        memory
            "a duplicate answers a fresh receipt"
            (breakStore (fun store ->
                let k = (StreamStore.keyed store).Value

                store
                |> StreamStore.withKeyed {
                    Append =
                        fun stream key expected rows ->
                            k.Append stream key expected rows
                            |> Reply.map (
                                Result.map (fun outcome ->
                                    match outcome with
                                    | KeyedOutcome.Duplicate receipt ->
                                        KeyedOutcome.Duplicate { receipt with Hash = "fresh" }
                                    | appended -> appended)
                            )
                }))

        "a keyed append the store refuses records no key",
        memory "a refused keyed append records its key" (breakStore (ownKeys scoped forgetStream forgetStream true))

        "text a store cannot keep exactly is refused as Unkeepable and writes nothing; it is never changed",
        memory
            "a body's unpaired surrogates become replacement characters"
            (breakStreams (fun s -> {
                s with
                    Append =
                        fun stream expected rows ->
                            let replace (body: string) =
                                System.String(
                                    body.ToCharArray()
                                    |> Array.mapi (fun i c ->
                                        let paired =
                                            (System.Char.IsHighSurrogate c
                                             && i + 1 < body.Length
                                             && System.Char.IsLowSurrogate body[i + 1])
                                            || (System.Char.IsLowSurrogate c
                                                && i > 0
                                                && System.Char.IsHighSurrogate body[i - 1])

                                        if System.Char.IsSurrogate c && not paired then
                                            char 0xFFFD
                                        else
                                            c)
                                )

                            s.Append stream expected (rows |> List.map (fun r -> { r with Body = replace r.Body }))
            }))

        // `ownKeys` records a key on every append that answers Ok, the empty one at the head included.
        "a keyed append of no rows is decided by the head alone, writes nothing and leaves its key fresh",
        memory "a keyed append of no rows records its key" (breakStore (ownKeys scoped keep forgetStream false))

        "keys are the stream's own",
        memory "keys are shared by every stream" (breakStore (ownKeys (fun _ key -> key) keep keep false))

        "keys outlive compaction",
        memory "a compaction forgets the stream's keys" (breakStore (ownKeys scoped forgetStream forgetStream false))

        "a retired stream's keys leave with it",
        memory "a retire keeps the stream's keys" (breakStore (ownKeys scoped keep keep false))

        "a checkpoint is listed, and found at or above its sequence",
        memory
            "the latest checkpoint is the first above the sequence"
            (breakStore (fun store ->
                let c = checkpointsOf store

                store
                |> StreamStore.withCheckpoints {
                    c with
                        Latest =
                            fun stream upTo ->
                                c.List stream |> Reply.map (Result.map (List.tryFind (fun cp -> cp.Seq > upTo)))
                }))

        "a checkpoint outside the stream, or at a sequence already taken, is refused",
        memory
            "a refused checkpoint answers Ok"
            (breakStore (fun store ->
                let c = checkpointsOf store

                store
                |> StreamStore.withCheckpoints {
                    c with
                        Save = fun stream checkpoint -> c.Save stream checkpoint |> Reply.map (fun _ -> Ok())
                }))

        "compaction through a checkpoint removes the rows at or below it and the checkpoints below it, and keeps the head",
        memory
            "a compaction keeps the checkpoints below it"
            (breakStore (fun store ->
                let c = checkpointsOf store

                store
                |> StreamStore.withCheckpoints {
                    c with
                        Compact =
                            fun stream through ->
                                c.List stream
                                |> Reply.bind (fun before ->
                                    c.Compact stream through
                                    |> Reply.bind (fun compacted ->
                                        fun answer ->
                                            for cp in Result.defaultValue [] before do
                                                if cp.Seq < through then
                                                    c.Save stream cp ignore

                                            answer compacted))
                }))

        "compaction with no checkpoint at its sequence is refused and removes nothing",
        memory
            "a compaction makes the checkpoint it lacks"
            (breakStore (fun store ->
                let c = checkpointsOf store

                store
                |> StreamStore.withCheckpoints {
                    c with
                        Compact =
                            fun stream through ->
                                c.Save stream { Seq = through; Hash = ""; Body = "" }
                                |> Reply.bind (fun _ -> c.Compact stream through)
                }))

        "compaction through the head keeps the head and the stream's name",
        memory
            "the names leave out a stream with no row held"
            (breakStreams (fun s -> {
                s with
                    Names =
                        fun () ->
                            s.Names()
                            |> Reply.map (
                                Result.map (
                                    List.filter (fun name ->
                                        match Reply.tryNow (s.Read name 0 System.Int32.MaxValue) with
                                        | Some(Ok []) -> false
                                        | _ -> true)
                                )
                            )
            }))

        "the feed serves every row once, in the order the appends landed, across every stream",
        memory
            "the feed serves stream by stream"
            (breakStore (
                feedOver (fun all ->
                    all
                    |> List.sortBy (fun e -> e.Stream, e.Row.Seq)
                    |> List.mapi (fun i e -> { e with Position = int64 (i + 1) }))
            ))

        "the feed never serves a row behind a served position",
        memory
            "the feed numbers rows stream by stream"
            (breakStore (
                feedOver (fun all ->
                    all
                    |> List.sortBy (fun e -> e.Stream, e.Row.Seq)
                    |> List.mapi (fun i e -> { e with Position = int64 (i + 1) }))
            ))

        "a feed read serves only rows after its position, and at most the count asked",
        memory
            "the feed ignores its count"
            (breakStore (fun store ->
                let f = feedOf store

                store
                |> StreamStore.withFeed {
                    Read = fun after _ -> f.Read after System.Int32.MaxValue
                }))

        "compacted rows leave the feed, and no position is given out twice",
        memory
            "the feed serves every row it ever served"
            (breakStore (fun store ->
                let seen = ref Map.empty

                store
                |> feedOver (fun all ->
                    seen.Value <- all |> List.fold (fun m e -> Map.add e.Position e m) seen.Value
                    seen.Value |> Map.toList |> List.map snd)))

        "retired rows leave the feed, and no position is given out twice",
        memory
            "the feed serves every row it ever served"
            (breakStore (fun store ->
                let seen = ref Map.empty

                store
                |> feedOver (fun all ->
                    seen.Value <- all |> List.fold (fun m e -> Map.add e.Position e m) seen.Value
                    seen.Value |> Map.toList |> List.map snd)))

        "a retired stream reads as one never appended",
        memory
            "a retired stream keeps its name"
            (breakStore (fun store ->
                let retired = HashSet<string>()
                let r = retireOf store
                let s = StreamStore.streams store

                rebuild store {
                    s with
                        Names =
                            fun () ->
                                s.Names()
                                |> Reply.map (
                                    Result.map (fun names -> List.distinct (names @ List.ofSeq retired) |> List.sort)
                                )
                }
                |> StreamStore.withRetire {
                    Retire =
                        fun stream ->
                            retired.Add stream |> ignore
                            r.Retire stream
                }))

        "a retire touches no other stream, and retiring a stream never appended answers Ok",
        memory
            "a retire removes every stream"
            (breakStore (fun store ->
                let r = retireOf store
                let s = StreamStore.streams store

                store
                |> StreamStore.withRetire {
                    Retire =
                        fun _ ->
                            s.Names()
                            |> Reply.bind (fun names ->
                                fun answer ->
                                    for name in Result.defaultValue [] names do
                                        r.Retire name ignore

                                    answer (Ok()))
                }))

        "a stream one process holds refuses another process's append and reads",
        holdSubject "a rival is never refused" NoRefusal
        "a released stream may be taken by another process", holdSubject "a release gives nothing up" ReleaseKeeps
        "a hold is on one stream", holdSubject "a hold holds every stream" WholeStore
        "a process that ends without releasing frees what it held",
        holdSubject "an ended handle keeps its holds" AbandonKeeps
        "a store that declares it survives a restart reads back every stream as it was left",
        durableSubject "a store that declares it survives a restart and loses everything" true
    ]
