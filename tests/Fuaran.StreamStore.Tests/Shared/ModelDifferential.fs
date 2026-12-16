// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The family `Proofs.Oracle`: the extracted model and the shipped memory store, run side by side over generated
/// sequences of acts. After every act the two answers must be equal, and so must everything a caller can observe of the
/// two stores: the names, and for every stream its head, all its rows, a range of them, its checkpoints and the latest
/// checkpoint at a place; and the whole feed and a page of it. A tally holds that the generated acts met every answer
/// each act can give. Runs on .NET and under Fable.
module Fuaran.StreamStore.Tests.ModelDifferential

open System.Collections.Generic
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

/// A xorshift generator: the same numbers on every host.
type private Draw(seed: uint32) =
    let mutable x = if seed = 0u then 2463534242u else seed

    /// A number from 0 to `n - 1`.
    member _.Below(n: int) : int =
        x <- x ^^^ (x <<< 13)
        x <- x ^^^ (x >>> 17)
        x <- x ^^^ (x <<< 5)
        int (x % uint32 n)

    member this.Pick(xs: 'a list) : 'a = xs[this.Below xs.Length]

/// The streams and keys a sequence acts on. `B` sorts before `a` in ordinal order and `é` after both.
let private streams = [ "a"; "B"; "é" ]

let private keys = [ "k1"; "k2" ]

type private Act =
    | Append of stream: string * expected: Head * rows: Row list
    | Keyed of stream: string * key: string * expected: Head * rows: Row list
    | Save of stream: string * checkpoint: Checkpoint
    | Compact of stream: string * through: int
    | Retire of stream: string

type private Answer =
    | Appended of Result<Head, AppendRefusal>
    | KeyedAnswer of Result<KeyedOutcome, AppendRefusal>
    | Saved of Result<unit, string>
    | Compacted of Result<Compaction, string>
    | Retired of Result<unit, string>

let private keyedOf (store: StreamStore) = (StreamStore.keyed store).Value
let private checkpointsOf (store: StreamStore) = (StreamStore.checkpoints store).Value
let private feedOf (store: StreamStore) = (StreamStore.feed store).Value
let private retireOf (store: StreamStore) = (StreamStore.retire store).Value

let private perform (store: StreamStore) (act: Act) : Answer =
    let s = StreamStore.streams store

    match act with
    | Append(stream, expected, rows) -> Appended(now (s.Append stream expected rows))
    | Keyed(stream, key, expected, rows) -> KeyedAnswer(now ((keyedOf store).Append stream key expected rows))
    | Save(stream, checkpoint) -> Saved(now ((checkpointsOf store).Save stream checkpoint))
    | Compact(stream, through) -> Compacted(now ((checkpointsOf store).Compact stream through))
    | Retire stream -> Retired(now ((retireOf store).Retire stream))

/// What a caller can observe of a store, read the same way of both.
type private Observed = {
    Names: Result<string list, string>
    Heads: Result<Head, string> list
    Rows: Result<Row list, string> list
    Ranges: Result<Row list, string> list
    Checkpoints: Result<Checkpoint list, string> list
    Latest: Result<Checkpoint option, string> list
    Feed: Result<FeedEntry list, string>
    Page: Result<FeedEntry list, string>
}

/// The reads of one observation: a range per stream, a place per stream for the latest checkpoint, and a page.
type private Probe = {
    Ranges: (int * int) list
    LatestAt: int list
    PageAfter: int64
    PageCount: int
}

let private observe (store: StreamStore) (probe: Probe) : Observed =
    let s = StreamStore.streams store
    let c = checkpointsOf store
    let f = feedOf store

    {
        Names = now (s.Names())
        Heads = [ for stream in streams -> now (s.Head stream) ]
        Rows = [ for stream in streams -> now (s.Read stream 0 System.Int32.MaxValue) ]
        Ranges = [
            for (stream, (lo, hi)) in List.zip streams probe.Ranges -> now (s.Read stream lo hi)
        ]
        Checkpoints = [ for stream in streams -> now (c.List stream) ]
        Latest = [
            for (stream, at) in List.zip streams probe.LatestAt -> now (c.Latest stream at)
        ]
        Feed = now (f.Read 0L System.Int32.MaxValue)
        Page = now (f.Read probe.PageAfter probe.PageCount)
    }

/// Rows numbered from `head`, `n` of them; when `misplace` is set, the last row names a place one too far.
let private rowsAfter (draw: Draw) (head: Head) (n: int) (misplace: bool) : Row list =
    let tag = draw.Pick [ "x"; "y"; "z" ]

    [
        for i in 1..n ->
            let seq = head.Seq + i
            let seq = if misplace && i = n then seq + 1 else seq

            {
                Seq = seq
                Prev = (if i = 1 then head.Hash else sprintf "%s-%d" tag (seq - 1))
                Hash = sprintf "%s-%d" tag seq
                Body = sprintf "{\"%s\":%d}" tag seq
            }
    ]

/// The head an act is made against: mostly the stream's own, sometimes one it does not hold.
let private expectedOf (draw: Draw) (head: Head) : Head =
    match draw.Below 10 with
    | 0 -> { head with Hash = "elsewhere" }
    | 1 -> Head.empty
    | 2 -> { head with Seq = head.Seq + 1 }
    | _ -> head

/// One act, drawn against the shipped store's state as it stands.
let private nextAct (draw: Draw) (shipped: StreamStore) : Act =
    let s = StreamStore.streams shipped
    let stream = draw.Pick streams
    let head = ok "head" (now (s.Head stream))

    match draw.Below 20 with
    | n when n < 7 ->
        let expected = expectedOf draw head
        Append(stream, expected, rowsAfter draw expected (draw.Below 4) (draw.Below 8 = 0))
    | n when n < 11 ->
        let expected = expectedOf draw head
        Keyed(stream, draw.Pick keys, expected, rowsAfter draw expected (draw.Below 3) (draw.Below 8 = 0))
    | n when n < 15 ->
        let held = ok "checkpoints" (now ((checkpointsOf shipped).List stream))

        let at =
            match draw.Below 6 with
            | 0 -> -1
            | 1 -> head.Seq + 1
            | 2 when not held.IsEmpty -> (draw.Pick held).Seq
            | _ -> draw.Below(head.Seq + 1)

        Save(
            stream,
            {
                Seq = at
                Hash = sprintf "cp-%d" at
                Body = sprintf "{\"through\":%d}" at
            }
        )
    | n when n < 19 ->
        let held = ok "checkpoints" (now ((checkpointsOf shipped).List stream))

        let through =
            if not held.IsEmpty && draw.Below 4 > 0 then
                (draw.Pick held).Seq
            else
                draw.Below(head.Seq + 2)

        Compact(stream, through)
    | _ -> Retire stream

/// The answer class an act's answer belongs to, for the tally.
let private classOf (act: Act) (answer: Answer) : string =
    match act, answer with
    | Append(_, _, rows), Appended(Ok _) ->
        if rows.IsEmpty then
            "append: no rows"
        else
            "append: rows land"
    | _, Appended(Error(AppendRefusal.Stale _)) -> "append: stale"
    | _, Appended(Error(AppendRefusal.Misplaced _)) -> "append: misplaced"
    | Keyed(_, _, _, rows), KeyedAnswer(Ok(KeyedOutcome.Appended _)) ->
        if rows.IsEmpty then "keyed: no rows" else "keyed: appended"
    | _, KeyedAnswer(Ok(KeyedOutcome.Duplicate _)) -> "keyed: duplicate"
    | _, KeyedAnswer(Error(AppendRefusal.Stale _)) -> "keyed: stale"
    | _, KeyedAnswer(Error(AppendRefusal.Misplaced _)) -> "keyed: misplaced"
    | _, Saved(Ok()) -> "save: kept"
    | _, Saved(Error e) when e.StartsWith "the stream has never" -> "save: never appended"
    | _, Saved(Error e) when e.Contains "outside" -> "save: outside the stream"
    | _, Saved(Error _) -> "save: already held"
    | _, Compacted(Ok _) -> "compact: compacted"
    | _, Compacted(Error _) -> "compact: no checkpoint"
    | _, Retired _ -> "retire"
    | _ -> sprintf "unexpected: %A" answer

/// Every answer class the generated acts must meet, with the classes the observations must meet.
let everyClass: string list = [
    "append: rows land"
    "append: no rows"
    "append: stale"
    "append: misplaced"
    "keyed: appended"
    "keyed: no rows"
    "keyed: duplicate"
    "keyed: stale"
    "keyed: misplaced"
    "save: kept"
    "save: never appended"
    "save: outside the stream"
    "save: already held"
    "compact: compacted"
    "compact: no checkpoint"
    "retire"
    "read: rows a compaction removed are not answered"
    "read: a range inside the stream"
    "latest: a checkpoint found"
    "feed: a page of entries"
    "feed: positions a compaction or a retire removed are skipped"
]

let private observedClasses (o: Observed) : string list = [
    for rows in o.Rows do
        match rows with
        | Ok(first :: _) when first.Seq > 1 -> yield "read: rows a compaction removed are not answered"
        | _ -> ()
    for range in o.Ranges do
        match range with
        | Ok(_ :: _) -> yield "read: a range inside the stream"
        | _ -> ()
    for latest in o.Latest do
        match latest with
        | Ok(Some _) -> yield "latest: a checkpoint found"
        | _ -> ()
    match o.Page with
    | Ok(_ :: _) -> yield "feed: a page of entries"
    | _ -> ()
    match o.Feed with
    | Ok entries when entries |> List.mapi (fun i e -> e.Position <> int64 (i + 1)) |> List.exists id ->
        yield "feed: positions a compaction or a retire removed are skipped"
    | _ -> ()
]

/// Run `sequences` sequences of `length` acts from `seed` over two fresh stores at a time, and answer every
/// disagreement found (at most the first per sequence) and the classes met.
let run (seed: uint32) (sequences: int) (length: int) (shipped: unit -> StreamStore) (model: unit -> StreamStore) =
    let draw = Draw seed
    let met = HashSet<string>()
    let failures = ResizeArray<string>()

    for sequence in 1..sequences do
        let a = shipped ()
        let b = model ()
        let mutable stop = false
        let mutable i = 0

        while not stop && i < length do
            i <- i + 1
            let act = nextAct draw a
            let answerA = perform a act
            let answerB = perform b act
            met.Add(classOf act answerA) |> ignore

            let last =
                match now ((feedOf a).Read 0L System.Int32.MaxValue) with
                | Ok entries when not entries.IsEmpty -> (List.last entries).Position
                | _ -> 0L

            let probe = {
                Ranges = [
                    for _ in streams ->
                        let lo = draw.Below 6
                        lo, lo + draw.Below 4
                ]
                LatestAt = [ for _ in streams -> draw.Below 8 ]
                PageAfter = int64 (draw.Below(int last + 1))
                PageCount = 1 + draw.Below 3
            }

            let seenA = observe a probe
            let seenB = observe b probe

            for c in observedClasses seenA do
                met.Add c |> ignore

            let where = sprintf "seed %d, sequence %d, act %d (%A)" seed sequence i act

            if answerA <> answerB then
                failures.Add(sprintf "%s: the memory store answered %A, the model %A" where answerA answerB)
                stop <- true
            elif seenA <> seenB then
                failures.Add(sprintf "%s: after it the memory store holds %A, the model %A" where seenA seenB)
                stop <- true

    List.ofSeq failures, Set.ofSeq met

let private seeds = [ 20261216u; 872u; 31u ]

let private sequences, actsPerSequence = 40, 40

/// Each seed's run against the sound model, run once and read by the cases below.
let private sound =
    lazy
        [
            for seed in seeds ->
                seed,
                run seed sequences actsPerSequence MemoryStore.create (fun () -> ModelStore.create ModelStore.Sound)
        ]

let cases: Case list = [
    for seed in seeds do
        yield
            case (sprintf "the extracted model and the memory store answer alike and hold alike, seed %d" seed)
            <| fun expect ->
                let failures, _ = sound.Value |> List.find (fst >> (=) seed) |> snd

                for f in failures do
                    expect f false

    yield
        case "the generated acts reach every answer of every act, and every read class"
        <| fun expect ->
            let met = sound.Value |> List.map (snd >> snd) |> Set.unionMany

            for c in everyClass do
                expect (sprintf "no generated act met %s" c) (met.Contains c)

            for c in met do
                expect (sprintf "an answer outside the classes: %s" c) (List.contains c everyClass)

    yield
        case "the differential fails a model broken on purpose (a Stale refusal naming the expected head)"
        <| fun expect ->
            let failures, _ =
                run seeds.Head sequences actsPerSequence MemoryStore.create (fun () ->
                    ModelStore.create ModelStore.StaleNamesExpected)

            expect "the broken model passed the differential" (not failures.IsEmpty)
]
