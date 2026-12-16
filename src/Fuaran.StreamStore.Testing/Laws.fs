// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore.Testing

open Fuaran.StreamStore

/// The law kit (DECISIONS.md D9): the laws every store is held to, as plain functions over a store. A host runs its own
/// store through them with one call, `Laws.run`, and reads the report: which laws ran, which passed, and which it
/// skipped because the store does not claim the capability they are about.
[<RequireQualifiedAccess>]
module Laws =

    let private law (name: string) (needs: Capability list) (check: Subject -> StreamStore -> Async<Verdict>) : Law = {
        Name = name
        Needs = needs
        Check = check
    }

    /// Run a law's body, recording what it expects: an exception it raises is recorded after what it found before it,
    /// so a law that stops early still names the failure that stopped it.
    let private checking (body: Expect -> Async<unit>) : Async<Verdict> = async {
        let e = Expect()

        try
            do! body e
        with ex ->
            e.That(sprintf "raised: %s" ex.Message, false)

        return e.Verdict
    }

    /// A law over a fresh store alone.
    let private simple (name: string) (needs: Capability list) (body: Expect -> StreamStore -> Async<unit>) : Law =
        law name needs (fun _ store -> checking (fun e -> body e store))

    let private stale (expected: Head) (actual: Head) : Result<Head, AppendRefusal> =
        Error(AppendRefusal.Stale(expected, actual))

    // ---------------------------------------------------------------------------------------------------------------
    //  The base acts.
    // ---------------------------------------------------------------------------------------------------------------

    let emptyStream =
        simple "an empty stream has the empty head, no rows and no name" [ Capability.Base ] (fun e store -> async {
            let! head = Act.head store "alpha"
            e.Equal("the head of a stream never appended", Head.empty, head)
            let! rows = Act.all store "alpha"
            e.Equal("its rows", [], rows)
            let! names = Act.names store
            e.Equal("the names of an empty store", [], names)
        })

    let appendLands =
        simple
            "an append at the head lands every row, in order, and answers the last row's head"
            [ Capability.Base ]
            (fun e store -> async {
                let first = Rows.count Head.empty "a" 3
                let! h1 = Act.append store "alpha" Head.empty first
                e.Equal("the head after the first append", Rows.headAfter Head.empty first, h1)
                let! rows = Act.all store "alpha"
                e.Equal("the rows, field for field", first, rows)
                let second = Rows.count h1 "a" 2
                let! h2 = Act.append store "alpha" h1 second
                e.Equal("the head after the second append", Rows.headAfter h1 second, h2)
                let! head = Act.head store "alpha"
                e.Equal("the head the store reports", h2, head)
                let! rows = Act.all store "alpha"
                e.Equal("every row, in order", first @ second, rows)
                let! names = Act.names store
                e.Equal("the names", [ "alpha" ], names)
            })

    let staleRefused =
        simple
            "an append at a stale head writes nothing and names the head the store holds"
            [ Capability.Base ]
            (fun e store -> async {
                let first = Rows.count Head.empty "a" 2
                let! h2 = Act.append store "alpha" Head.empty first
                let behind = Head.ofRow first.Head
                let wrongHash = { h2 with Hash = "another" }
                let ahead = { Seq = 5; Hash = "a-5" }

                for expected in [ behind; Head.empty; wrongHash; ahead ] do
                    let! result = Act.tryAppend store "alpha" expected (Rows.count expected "x" 1)
                    e.Equal(sprintf "an append at %A" expected, stale expected h2, result)

                let! rows = Act.all store "alpha"
                e.Equal("the rows after the refusals", first, rows)
                let! head = Act.head store "alpha"
                e.Equal("the head after the refusals", h2, head)
            })

    let everyRowOrNone =
        simple
            "an append lands every row or none: a row out of place writes nothing"
            [ Capability.Base ]
            (fun e store -> async {
                let first = Rows.count Head.empty "a" 2
                let! h2 = Act.append store "alpha" Head.empty first
                let good = Rows.count h2 "b" 3
                let gap = [ good[0]; good[1]; { good[2] with Seq = 6 } ]
                let! result = Act.tryAppend store "alpha" h2 gap
                e.Equal("a batch whose third row skips a place", Error(AppendRefusal.Misplaced(5, 6)), result)
                let repeat = [ { good[0] with Seq = 2 } ]
                let! result = Act.tryAppend store "alpha" h2 repeat
                e.Equal("a row at a place already taken", Error(AppendRefusal.Misplaced(3, 2)), result)
                let skip = [ { good[0] with Seq = 4 } ]
                let! result = Act.tryAppend store "alpha" h2 skip
                e.Equal("a first row past the next place", Error(AppendRefusal.Misplaced(3, 4)), result)
                let! rows = Act.all store "alpha"
                e.Equal("the rows after the refusals", first, rows)
                let! head = Act.head store "alpha"
                e.Equal("the head after the refusals", h2, head)
            })

    let emptyAppend =
        simple "an empty append at the head writes nothing and answers the head" [ Capability.Base ] (fun e store -> async {
            let! h0 = Act.append store "alpha" Head.empty []
            e.Equal("an empty append to an empty stream", Head.empty, h0)
            let! names = Act.names store
            e.Equal("the names after an empty append to an empty stream", [], names)
            let first = Rows.count Head.empty "a" 2
            let! h2 = Act.append store "alpha" Head.empty first
            let! again = Act.append store "alpha" h2 []
            e.Equal("an empty append at the head", h2, again)
            let! rows = Act.all store "alpha"
            e.Equal("the rows", first, rows)
        })

    let readRange =
        simple
            "a read answers the rows between two sequences, both included, and nothing else"
            [ Capability.Base ]
            (fun e store -> async {
                let rows = Rows.count Head.empty "a" 5
                let! _ = Act.append store "alpha" Head.empty rows

                let pick (seqs: int list) =
                    rows |> List.filter (fun r -> List.contains r.Seq seqs)

                for (from, upTo, want) in
                    [
                        2, 4, [ 2; 3; 4 ]
                        3, 3, [ 3 ]
                        4, 2, []
                        0, 1, [ 1 ]
                        5, 99, [ 5 ]
                        6, 9, []
                        -3, -1, []
                    ] do
                    let! got = Act.read store "alpha" from upTo
                    e.Equal(sprintf "a read from %d to %d" from upTo, pick want, got)

                let! other = Act.read store "beta" 1 10
                e.Equal("a read of a stream never appended", [], other)
            })

    let independentStreams =
        simple
            "streams are independent, and the names are each stream with a row, once, in ordinal order"
            [ Capability.Base ]
            (fun e store -> async {
                let b1 = Rows.count Head.empty "b" 2
                let! hb = Act.append store "b" Head.empty b1
                let a1 = Rows.count Head.empty "a" 1
                let! ha = Act.append store "a" Head.empty a1
                let b2 = Rows.count hb "b" 1
                let! hb2 = Act.append store "b" hb b2
                let upper = Rows.count Head.empty "B" 1
                let! hB = Act.append store "B" Head.empty upper
                let odd = "flux/é 中"
                let! _ = Act.append store odd Head.empty (Rows.count Head.empty "o" 1)
                let! head = Act.head store "a"
                e.Equal("the head of a", ha, head)
                let! head = Act.head store "b"
                e.Equal("the head of b", hb2, head)
                let! head = Act.head store "B"
                e.Equal("the head of B", hB, head)
                let! rows = Act.all store "a"
                e.Equal("the rows of a", a1, rows)
                let! rows = Act.all store "b"
                e.Equal("the rows of b", b1 @ b2, rows)
                let! names = Act.names store
                e.Equal("the names", [ "B"; "a"; "b"; odd ], names)
            })

    let refusedLeavesNoStream =
        simple "a refused append leaves no stream behind" [ Capability.Base ] (fun e store -> async {
            let! misplaced =
                Act.tryAppend store "alpha" Head.empty [
                    {
                        (Rows.count Head.empty "a" 1).Head with
                            Seq = 2
                    }
                ]

            e.Equal("a first row out of place", Error(AppendRefusal.Misplaced(1, 2)), misplaced)
            let expected = { Seq = 1; Hash = "a-1" }
            let! staleFirst = Act.tryAppend store "alpha" expected (Rows.count expected "a" 1)
            e.Equal("an append to an empty stream at a head it does not have", stale expected Head.empty, staleFirst)
            let! names = Act.names store
            e.Equal("the names", [], names)
            let! head = Act.head store "alpha"
            e.Equal("the head", Head.empty, head)
        })

    /// Text a store must keep byte for byte, whatever its medium reserves.
    let private bodies = [
        "{\"op\":\"insert\",\"at\":[0,1]}"
        ""
        " leading and trailing space "
        "a line\nbreak, a\ttab, a carriage\rreturn and both\r\n"
        "a quote \" and a backslash \\ and a \\n spelled out"
        "accents éè, CJK 中文, astral \U0001F600"
        "controls \u0000 \u0001 \u001f \u007f"
        String.replicate 2000 "0123456789"
    ]

    let anyText =
        simple "a body is any text, kept byte for byte" [ Capability.Base ] (fun e store -> async {
            let rows = Rows.after Head.empty "t" bodies
            let! _ = Act.append store "text" Head.empty rows
            let! back = Act.all store "text"
            e.Equal("the number of rows", rows.Length, back.Length)

            for (sent, got) in List.zip rows (List.truncate rows.Length back) do
                e.Equal(sprintf "the body of row %d" sent.Seq, sent.Body, got.Body)
        })

    let linksUnchecked =
        simple "the store keeps the links it is given and checks none" [ Capability.Base ] (fun e store -> async {
            let rows = [
                {
                    Seq = 1
                    Prev = "not the genesis"
                    Hash = ""
                    Body = "{}"
                }
                {
                    Seq = 2
                    Prev = "not row one's hash"
                    Hash = "not a hash at all"
                    Body = "{}"
                }
            ]

            let! head = Act.append store "loose" Head.empty rows
            e.Equal("the head", { Seq = 2; Hash = "not a hash at all" }, head)
            let! back = Act.all store "loose"
            e.Equal("the rows, links as given", rows, back)
        })

    /// Text holding an unpaired surrogate, built from its code units: a string literal may not keep one.
    let private unpaired: (string * string) list = [
        "a lone high surrogate", System.String [| 'h'; char 0xD800; 'i' |]
        "a lone low surrogate", System.String [| 'l'; char 0xDC00; 'o' |]
        "a pair reversed", System.String [| char 0xDC00; char 0xD83D |]
        "a high surrogate at the end", System.String [| 'e'; char 0xDBFF |]
    ]

    let unkeepableRefused =
        simple
            "text a store cannot keep exactly is refused as Unkeepable and writes nothing; it is never changed"
            [ Capability.Base ]
            (fun e store -> async {
                let kept (result: Result<'a, AppendRefusal>) =
                    match result with
                    | Ok _ -> Some true
                    | Error(AppendRefusal.Unkeepable _) -> Some false
                    | Error _ -> None

                for (what, text) in unpaired do
                    let! head = Act.head store "body"
                    let rows = Rows.after head "u" [ text ]
                    let! result = Act.tryAppend store "body" head rows
                    let! back = Act.all store "body"

                    match kept result with
                    | Some true -> e.Equal(sprintf "a body with %s, kept" what, text, (List.last back).Body)
                    | Some false ->
                        let! head' = Act.head store "body"
                        e.Equal(sprintf "the head after a body with %s was refused" what, head, head')
                    | None ->
                        e.That(sprintf "a body with %s answered neither Ok nor Unkeepable: %A" what result, false)

                for (what, name) in unpaired do
                    let! before = Act.names store
                    let rows = Rows.count Head.empty "n" 1
                    let! result = Act.tryAppend store name Head.empty rows
                    let! names = Act.names store

                    match kept result with
                    | Some true ->
                        e.That(sprintf "a stream named with %s is named as given" what, List.contains name names)
                        let! back = Act.all store name
                        e.Equal(sprintf "the rows of a stream named with %s" what, rows, back)
                    | Some false ->
                        e.Equal(sprintf "the names after a stream named with %s was refused" what, before, names)
                    | None ->
                        e.That(
                            sprintf "a stream named with %s answered neither Ok nor Unkeepable: %A" what result,
                            false
                        )

                if Capability.claimed store Capability.Keyed then
                    // Two keys that differ only in their unpaired surrogate: a store that changed them would take the
                    // second for the first.
                    let first = System.String [| 'k'; char 0xD800 |]
                    let second = System.String [| 'k'; char 0xDBFF |]
                    let! head = Act.head store "keys"
                    let rows = Rows.count head "k" 1
                    let! one = Act.keyed store "keys" first head rows

                    match kept one with
                    | Some true ->
                        let next = Rows.headAfter head rows
                        let more = Rows.count next "k" 1
                        let! two = Act.keyed store "keys" second next more

                        e.Equal(
                            "a second key differing in its surrogate",
                            Ok(KeyedOutcome.Appended(Rows.headAfter next more)),
                            two
                        )
                    | Some false ->
                        let! head' = Act.head store "keys"
                        e.Equal("the head after a key was refused", head, head')
                    | None ->
                        e.That(sprintf "a key with a lone surrogate answered neither Ok nor Unkeepable: %A" one, false)

                if Capability.claimed store Capability.Checkpoints then
                    let! head = Act.append store "saved" Head.empty (Rows.count Head.empty "s" 1)
                    let body = snd unpaired.Head

                    let! saved =
                        Act.trySave store "saved" {
                            Seq = 1
                            Hash = head.Hash
                            Body = body
                        }

                    let! listed = Act.checkpoints store "saved"

                    match saved with
                    | Ok() ->
                        e.Equal("a checkpoint body with a lone surrogate, kept", [ body ], listed |> List.map _.Body)
                    | Error _ -> e.Equal("the checkpoints after a body with a lone surrogate was refused", [], listed)
            })

    // ---------------------------------------------------------------------------------------------------------------
    //  Keyed append.
    // ---------------------------------------------------------------------------------------------------------------

    let keyedOnce =
        simple
            "a key's first append writes and answers its head; every later call writes nothing and answers that receipt"
            [ Capability.Keyed ]
            (fun e store -> async {
                let rows = Rows.count Head.empty "a" 2
                let! first = Act.keyed store "alpha" "k" Head.empty rows
                let receipt = Rows.headAfter Head.empty rows
                e.Equal("the first call", Ok(KeyedOutcome.Appended receipt), first)
                let! again = Act.keyed store "alpha" "k" Head.empty rows
                e.Equal("the same call again", Ok(KeyedOutcome.Duplicate receipt), again)
                let other = Rows.count receipt "z" 3
                let! rebuilt = Act.keyed store "alpha" "k" receipt other
                e.Equal("a retry rebuilt at the new head", Ok(KeyedOutcome.Duplicate receipt), rebuilt)
                let! rows' = Act.all store "alpha"
                e.Equal("the rows", rows, rows')
                let! head = Act.head store "alpha"
                e.Equal("the head", receipt, head)
            })

    let keyedRefusedRecordsNoKey =
        simple "a keyed append the store refuses records no key" [ Capability.Keyed ] (fun e store -> async {
            let! h1 = Act.append store "alpha" Head.empty (Rows.count Head.empty "a" 1)
            let! refused = Act.keyed store "alpha" "k" Head.empty (Rows.count Head.empty "x" 1)
            e.Equal("at a stale head", Error(AppendRefusal.Stale(Head.empty, h1)), refused)

            let! misplaced =
                Act.keyed store "alpha" "k" h1 [
                    {
                        (Rows.count h1 "x" 1).Head with
                            Seq = 9
                    }
                ]

            e.Equal("with a row out of place", Error(AppendRefusal.Misplaced(2, 9)), misplaced)
            let rows = Rows.count h1 "a" 1
            let! landed = Act.keyed store "alpha" "k" h1 rows
            e.Equal("the key at the true head", Ok(KeyedOutcome.Appended(Rows.headAfter h1 rows)), landed)
        })

    let keyedEmptyLeavesKeyFresh =
        simple
            "a keyed append of no rows is decided by the head alone, writes nothing and leaves its key fresh"
            [ Capability.Keyed ]
            (fun e store -> async {
                let! onEmpty = Act.keyed store "alpha" "k" Head.empty []
                e.Equal("no rows under a fresh key on an empty stream", Ok(KeyedOutcome.Appended Head.empty), onEmpty)
                let! names = Act.names store
                e.Equal("the names", [], names)
                let first = Rows.count Head.empty "a" 2
                let! h2 = Act.append store "alpha" Head.empty first
                let! atHead = Act.keyed store "alpha" "k" h2 []
                e.Equal("no rows under the key at the head", Ok(KeyedOutcome.Appended h2), atHead)
                let! stale = Act.keyed store "alpha" "k" Head.empty []
                e.Equal("no rows under the key at a stale head", Error(AppendRefusal.Stale(Head.empty, h2)), stale)
                let rows = Rows.count h2 "a" 1
                let! landed = Act.keyed store "alpha" "k" h2 rows
                e.Equal("the key's first rows", Ok(KeyedOutcome.Appended(Rows.headAfter h2 rows)), landed)
                let! again = Act.keyed store "alpha" "k" (Rows.headAfter h2 rows) []

                e.Equal(
                    "no rows under the key once it has landed",
                    Ok(KeyedOutcome.Duplicate(Rows.headAfter h2 rows)),
                    again
                )

                let! all = Act.all store "alpha"
                e.Equal("the rows", first @ rows, all)
            })

    let keysPerStream =
        simple "keys are the stream's own" [ Capability.Keyed ] (fun e store -> async {
            let a = Rows.count Head.empty "a" 1
            let! onA = Act.keyed store "alpha" "k" Head.empty a
            e.Equal("the key on alpha", Ok(KeyedOutcome.Appended(Rows.headAfter Head.empty a)), onA)
            let b = Rows.count Head.empty "b" 2
            let! onB = Act.keyed store "beta" "k" Head.empty b
            e.Equal("the same key on beta", Ok(KeyedOutcome.Appended(Rows.headAfter Head.empty b)), onB)
        })

    let keysOutliveCompaction =
        simple "keys outlive compaction" [ Capability.Keyed; Capability.Checkpoints ] (fun e store -> async {
            let rows = Rows.count Head.empty "a" 2
            let receipt = Rows.headAfter Head.empty rows
            let! _ = Act.keyed store "alpha" "k" Head.empty rows

            do!
                Act.save store "alpha" {
                    Seq = 2
                    Hash = receipt.Hash
                    Body = "state"
                }

            let! compacted = Act.tryCompact store "alpha" 2
            e.That("the compaction through 2 lands", Result.isOk compacted)
            let! retry = Act.keyed store "alpha" "k" Head.empty rows
            e.Equal("the key after its rows were compacted", Ok(KeyedOutcome.Duplicate receipt), retry)
            let! all = Act.all store "alpha"
            e.Equal("the rows", [], all)
        })

    let keysLeaveWithRetire =
        simple "a retired stream's keys leave with it" [ Capability.Keyed; Capability.Retire ] (fun e store -> async {
            let rows = Rows.count Head.empty "a" 2
            let! _ = Act.keyed store "alpha" "k" Head.empty rows
            do! Act.retire store "alpha"
            let fresh = Rows.count Head.empty "n" 1
            let! again = Act.keyed store "alpha" "k" Head.empty fresh
            e.Equal("the key on the retired stream", Ok(KeyedOutcome.Appended(Rows.headAfter Head.empty fresh)), again)
        })

    // ---------------------------------------------------------------------------------------------------------------
    //  Checkpoints and compaction.
    // ---------------------------------------------------------------------------------------------------------------

    let private at (seq: int) : Checkpoint = {
        Seq = seq
        Hash = sprintf "a-%d" seq
        Body = sprintf "{\"state\":%d}" seq
    }

    let checkpointsFound =
        simple "a checkpoint is listed, and found at or above its sequence" [ Capability.Checkpoints ] (fun e store -> async {
            let! _ = Act.append store "alpha" Head.empty (Rows.count Head.empty "a" 4)
            do! Act.save store "alpha" (at 4)
            do! Act.save store "alpha" (at 2)
            let! all = Act.checkpoints store "alpha"
            e.Equal("the checkpoints, in sequence order", [ at 2; at 4 ], all)

            for (upTo, want) in [ 1, None; 2, Some(at 2); 3, Some(at 2); 4, Some(at 4); 100, Some(at 4) ] do
                let! found = Act.latest store "alpha" upTo
                e.Equal(sprintf "the latest at or below %d" upTo, want, found)

            let! none = Act.checkpoints store "beta"
            e.Equal("the checkpoints of a stream never appended", [], none)
        })

    let checkpointsRefused =
        simple
            "a checkpoint outside the stream, or at a sequence already taken, is refused"
            [ Capability.Checkpoints ]
            (fun e store -> async {
                let! _ = Act.append store "alpha" Head.empty (Rows.count Head.empty "a" 4)
                do! Act.save store "alpha" (at 2)

                for (what, checkpoint) in
                    [
                        "above the head", at 5
                        "below 0", at -1
                        "at a taken sequence", { at 2 with Body = "other" }
                    ] do
                    let! result = Act.trySave store "alpha" checkpoint
                    e.That(sprintf "a checkpoint %s is refused" what, Result.isError result)

                let! zero = Act.trySave store "alpha" { at 0 with Hash = "" }
                e.That("a checkpoint at 0, before any row, is kept", Result.isOk zero)
                let! beyond = Act.trySave store "beta" (at 1)
                e.That("a checkpoint of a stream never appended is refused", Result.isError beyond)
                let! none = Act.trySave store "beta" { at 0 with Hash = "" }
                e.That("a checkpoint at 0 of a stream never appended is refused", Result.isError none)
                let! listed = Act.checkpoints store "beta"
                e.Equal("the checkpoints of a stream never appended", [], listed)
                let! names = Act.names store
                e.Equal("the names", [ "alpha" ], names)
                let! all = Act.checkpoints store "alpha"
                e.Equal("the checkpoints", [ { at 0 with Hash = "" }; at 2 ], all)
            })

    let compactionInOneStep =
        simple
            "compaction through a checkpoint removes the rows at or below it and the checkpoints below it, and keeps the head"
            [ Capability.Checkpoints ]
            (fun e store -> async {
                let rows = Rows.count Head.empty "a" 5
                let! head = Act.append store "alpha" Head.empty rows
                do! Act.save store "alpha" (at 1)
                do! Act.save store "alpha" (at 3)
                let! compacted = Act.tryCompact store "alpha" 3
                e.Equal("what the compaction removed", Ok { Rows = 3; Checkpoints = 1 }, compacted)
                let! left = Act.all store "alpha"
                e.Equal("the rows left", rows |> List.filter (fun r -> r.Seq > 3), left)
                let! head' = Act.head store "alpha"
                e.Equal("the head", head, head')
                let! kept = Act.checkpoints store "alpha"
                e.Equal("the checkpoints left", [ at 3 ], kept)
                let next = Rows.count head "a" 1
                let! after = Act.append store "alpha" head next
                e.Equal("the next append", Rows.headAfter head next, after)
            })

    let compactionNeedsCheckpoint =
        simple
            "compaction with no checkpoint at its sequence is refused and removes nothing"
            [ Capability.Checkpoints ]
            (fun e store -> async {
                let rows = Rows.count Head.empty "a" 3
                let! _ = Act.append store "alpha" Head.empty rows
                do! Act.save store "alpha" (at 1)
                let! refused = Act.tryCompact store "alpha" 2
                e.That("compaction through 2, which holds no checkpoint, is refused", Result.isError refused)
                let! all = Act.all store "alpha"
                e.Equal("the rows", rows, all)
                let! kept = Act.checkpoints store "alpha"
                e.Equal("the checkpoints", [ at 1 ], kept)
            })

    let compactionThroughHead =
        simple
            "compaction through the head keeps the head and the stream's name"
            [ Capability.Checkpoints ]
            (fun e store -> async {
                let rows = Rows.count Head.empty "a" 2
                let! head = Act.append store "alpha" Head.empty rows
                do! Act.save store "alpha" (at 2)
                let! compacted = Act.tryCompact store "alpha" 2
                e.Equal("what the compaction removed", Ok { Rows = 2; Checkpoints = 0 }, compacted)
                let! all = Act.all store "alpha"
                e.Equal("the rows", [], all)
                let! head' = Act.head store "alpha"
                e.Equal("the head", head, head')
                let! names = Act.names store
                e.Equal("the names", [ "alpha" ], names)
                let next = Rows.count head "a" 1
                let! after = Act.append store "alpha" head next
                e.Equal("the next append", Rows.headAfter head next, after)
            })

    // ---------------------------------------------------------------------------------------------------------------
    //  The feed.
    // ---------------------------------------------------------------------------------------------------------------

    /// Append to each stream in turn, one append answered before the next, and answer every row in append order.
    let private appendInTurn (store: StreamStore) (plan: (string * int) list) : Async<(string * Row) list> = async {
        let heads = System.Collections.Generic.Dictionary<string, Head>()
        let order = ResizeArray<string * Row>()

        for (stream, n) in plan do
            let head =
                match heads.TryGetValue stream with
                | true, h -> h
                | _ -> Head.empty

            let rows = Rows.count head stream n
            let! next = Act.append store stream head rows
            heads[stream] <- next

            for r in rows do
                order.Add((stream, r))

        return List.ofSeq order
    }

    let private served (entries: FeedEntry list) : (string * Row) list =
        entries |> List.map (fun f -> f.Stream, f.Row)

    let private rising (entries: FeedEntry list) : bool =
        entries |> List.pairwise |> List.forall (fun (a, b) -> a.Position < b.Position)

    let feedOneOrder =
        simple
            "the feed serves every row once, in the order the appends landed, across every stream"
            [ Capability.Feed ]
            (fun e store -> async {
                let! order = appendInTurn store [ "a", 2; "b", 1; "a", 1; "c", 2; "b", 2 ]
                let! all = Act.feed store 0L 1000
                e.Equal("the rows served", order, served all)
                e.That("the positions rise", rising all)
                e.That("the first position is at least 1", all |> List.forall (fun f -> f.Position >= 1L))
            })

    let feedNeverBehind =
        simple "the feed never serves a row behind a served position" [ Capability.Feed ] (fun e store -> async {
            let! first = appendInTurn store [ "a", 2; "b", 1 ]
            let! servedFirst = Act.feed store 0L 1000
            e.Equal("the first rows served", first, served servedFirst)
            let last = servedFirst |> List.last |> _.Position

            let aHead =
                Rows.headAfter Head.empty (first |> List.filter (fst >> (=) "a") |> List.map snd)

            let more = Rows.count aHead "a" 2
            let! _ = Act.append store "a" aHead more
            let bHead = Head.ofRow (first |> List.find (fst >> (=) "b") |> snd)
            let moreB = Rows.count bHead "b" 1
            let! _ = Act.append store "b" bHead moreB
            let! next = Act.feed store last 1000

            e.That(
                "every row served after the last position lies after it",
                next |> List.forall (fun f -> f.Position > last)
            )

            e.Equal(
                "the rows served after the last position",
                (more |> List.map (fun r -> "a", r)) @ (moreB |> List.map (fun r -> "b", r)),
                served next
            )

            let! again = Act.feed store 0L 1000

            e.Equal(
                "a read from the start serves the first rows at their positions again",
                servedFirst,
                List.truncate servedFirst.Length again
            )

            e.Equal("and then the later ones", next, List.skip (min servedFirst.Length again.Length) again)
        })

    let feedPages =
        simple
            "a feed read serves only rows after its position, and at most the count asked"
            [ Capability.Feed ]
            (fun e store -> async {
                let! _ = appendInTurn store [ "a", 3; "b", 2; "a", 2 ]
                let! all = Act.feed store 0L 1000
                let! none = Act.feed store 0L 0
                e.Equal("a read of count 0", [], none)
                let! one = Act.feed store 0L 1
                e.Equal("a read of count 1", List.truncate 1 all, one)
                let middle = all[2].Position
                let! after = Act.feed store middle 2
                e.Equal("two rows after the third position", all |> List.skip 3 |> List.truncate 2, after)

                let rec pages (from: int64) (acc: FeedEntry list) = async {
                    let! page = Act.feed store from 2

                    if List.isEmpty page then
                        return acc
                    else
                        e.That("a page holds at most 2 rows", page.Length <= 2)
                        return! pages (List.last page).Position (acc @ page)
                }

                let! paged = pages 0L []
                e.Equal("the feed read two rows at a time", all, paged)
                let! past = Act.feed store (List.last all).Position 10
                e.Equal("a read after the last position", [], past)
            })

    let feedDropsCompacted =
        simple
            "compacted rows leave the feed, and no position is given out twice"
            [ Capability.Feed; Capability.Checkpoints ]
            (fun e store -> async {
                let! _ = appendInTurn store [ "a", 3; "b", 1 ]
                let! before = Act.feed store 0L 1000
                do! Act.save store "a" (at 2)
                let! _ = Act.tryCompact store "a" 2
                let! after = Act.feed store 0L 1000

                e.Equal(
                    "the feed after compacting a through 2",
                    before |> List.filter (fun f -> not (f.Stream = "a" && f.Row.Seq <= 2)),
                    after
                )

                let! head = Act.head store "a"
                let! _ = Act.append store "a" head (Rows.count head "a" 1)
                let! later = Act.feed store 0L 1000
                let top = before |> List.map _.Position |> List.max
                e.That("a row appended later lies after every position given out", (List.last later).Position > top)
            })

    let feedDropsRetired =
        simple
            "retired rows leave the feed, and no position is given out twice"
            [ Capability.Feed; Capability.Retire ]
            (fun e store -> async {
                let! _ = appendInTurn store [ "a", 2; "b", 1; "a", 1 ]
                let! before = Act.feed store 0L 1000
                do! Act.retire store "a"
                let! after = Act.feed store 0L 1000
                e.Equal("the feed after retiring a", before |> List.filter (fun f -> f.Stream <> "a"), after)
                let! _ = Act.append store "a" Head.empty (Rows.count Head.empty "a" 1)
                let! later = Act.feed store 0L 1000
                let top = before |> List.map _.Position |> List.max
                e.That("a row appended later lies after every position given out", (List.last later).Position > top)
            })

    // ---------------------------------------------------------------------------------------------------------------
    //  Retire.
    // ---------------------------------------------------------------------------------------------------------------

    let retiredIsNew =
        simple "a retired stream reads as one never appended" [ Capability.Retire ] (fun e store -> async {
            let rows = Rows.count Head.empty "a" 3
            let! head = Act.append store "alpha" Head.empty rows

            if Capability.claimed store Capability.Checkpoints then
                do!
                    Act.save store "alpha" {
                        Seq = 3
                        Hash = head.Hash
                        Body = "state"
                    }

            do! Act.retire store "alpha"
            let! head' = Act.head store "alpha"
            e.Equal("the head", Head.empty, head')
            let! all = Act.all store "alpha"
            e.Equal("the rows", [], all)
            let! names = Act.names store
            e.Equal("the names", [], names)

            if Capability.claimed store Capability.Checkpoints then
                let! kept = Act.checkpoints store "alpha"
                e.Equal("the checkpoints", [], kept)

            let fresh = Rows.count Head.empty "n" 1
            let! again = Act.append store "alpha" Head.empty fresh
            e.Equal("an append at the empty head", Rows.headAfter Head.empty fresh, again)
        })

    let retireTouchesNoOther =
        simple
            "a retire touches no other stream, and retiring a stream never appended answers Ok"
            [ Capability.Retire ]
            (fun e store -> async {
                let a = Rows.count Head.empty "a" 2
                let! _ = Act.append store "alpha" Head.empty a
                let b = Rows.count Head.empty "b" 2
                let! hb = Act.append store "beta" Head.empty b
                do! Act.retire store "alpha"
                do! Act.retire store "never"
                let! rows = Act.all store "beta"
                e.Equal("the rows of beta", b, rows)
                let! head = Act.head store "beta"
                e.Equal("the head of beta", hb, head)
                let! names = Act.names store
                e.Equal("the names", [ "beta" ], names)
            })

    // ---------------------------------------------------------------------------------------------------------------
    //  The hold.
    // ---------------------------------------------------------------------------------------------------------------

    let private withRival (subject: Subject) (body: (StreamStore -> StreamStore) -> Async<Verdict>) : Async<Verdict> =
        match subject.Rival with
        | None ->
            async.Return(
                Verdict.Failed [
                    "the store claims a hold, and the subject gives no Rival to open another process's handle"
                ]
            )
        | Some rival -> body rival

    let private isHeld (result: Result<'a, AppendRefusal>) : bool =
        match result with
        | Error(AppendRefusal.Held _) -> true
        | _ -> false

    let heldRefusesRival =
        law
            "a stream one process holds refuses another process's append and reads"
            [ Capability.Hold ]
            (fun subject store ->
                withRival subject (fun rival ->
                    checking (fun e -> async {
                        let rows = Rows.count Head.empty "a" 2
                        let! head = Act.append store "held" Head.empty rows
                        let other = rival store
                        let! append = Act.tryAppend other "held" head (Rows.count head "x" 1)
                        e.That(sprintf "the rival's append is refused as held, not %A" append, isHeld append)
                        let! read = Act.tryRead other "held" 1 10
                        e.That("the rival's read is refused", Result.isError read)
                        let! head' = Act.tryHead other "held"
                        e.That("the rival's head is refused", Result.isError head')
                        let! mine = Act.all store "held"
                        e.Equal("the holder's rows", rows, mine)
                        let! more = Act.append store "held" head (Rows.count head "a" 1)
                        e.Equal("the holder appends on", Rows.headAfter head (Rows.count head "a" 1), more)
                    })))

    let releaseFrees =
        law "a released stream may be taken by another process" [ Capability.Hold ] (fun subject store ->
            withRival subject (fun rival ->
                checking (fun e -> async {
                    let rows = Rows.count Head.empty "a" 2
                    let! head = Act.append store "held" Head.empty rows
                    let other = rival store
                    do! Act.release store "held"
                    let! seen = Act.tryRead other "held" 1 10
                    e.Equal("the rival's read after the release", Ok rows, seen)
                    let next = Rows.count head "b" 1
                    let! taken = Act.tryAppend other "held" head next
                    e.Equal("the rival's append after the release", Ok(Rows.headAfter head next), taken)

                    let! mine =
                        Act.tryAppend
                            store
                            "held"
                            (Rows.headAfter head next)
                            (Rows.count (Rows.headAfter head next) "a" 1)

                    e.That(
                        sprintf "the first process's append, now the rival holds it, is refused as held, not %A" mine,
                        isHeld mine
                    )

                    do! Act.release store "never held"
                })))

    let holdPerStream =
        law "a hold is on one stream" [ Capability.Hold ] (fun subject store ->
            withRival subject (fun rival ->
                checking (fun e -> async {
                    let! _ = Act.append store "mine" Head.empty (Rows.count Head.empty "a" 1)
                    let other = rival store
                    let rows = Rows.count Head.empty "b" 2
                    let! theirs = Act.tryAppend other "theirs" Head.empty rows
                    e.Equal("the rival's append to another stream", Ok(Rows.headAfter Head.empty rows), theirs)
                })))

    let abandonedFrees =
        law "a process that ends without releasing frees what it held" [ Capability.Hold ] (fun subject store ->
            match subject.Abandon with
            | None ->
                async.Return(Verdict.Skipped "the subject gives no Abandon to end a handle as a killed process would")
            | Some abandon ->
                withRival subject (fun rival ->
                    checking (fun e -> async {
                        let rows = Rows.count Head.empty "a" 2
                        let! head = Act.append store "held" Head.empty rows
                        let other = rival store
                        abandon store
                        let next = Rows.count head "b" 1
                        let! taken = Act.tryAppend other "held" head next
                        e.Equal("the rival's append after the holder ended", Ok(Rows.headAfter head next), taken)
                    })))

    // ---------------------------------------------------------------------------------------------------------------
    //  The declared durability.
    // ---------------------------------------------------------------------------------------------------------------

    let durability =
        law
            "a store that declares it survives a restart reads back every stream as it was left"
            [ Capability.Durability ]
            (fun subject store ->
                match (StreamStore.streams store).Durability, subject.Reopen with
                | Durability.Volatile, _ ->
                    async.Return(Verdict.Skipped "the store declares Volatile: it promises nothing of a restart")
                | Durability.SurvivesRestart, None ->
                    async.Return(
                        Verdict.Failed [
                            "the store declares SurvivesRestart, and the subject gives no Reopen to show it"
                        ]
                    )
                | Durability.SurvivesRestart, Some reopen ->
                    checking (fun e -> async {
                        let a = Rows.count Head.empty "a" 3
                        let! ha = Act.append store "alpha" Head.empty a
                        let b = Rows.count Head.empty "b" 1
                        let! hb = Act.append store "beta" Head.empty b
                        let keyed = Capability.claimed store Capability.Keyed
                        let checkpoints = Capability.claimed store Capability.Checkpoints
                        let feed = Capability.claimed store Capability.Feed
                        let k = Rows.count hb "k" 1

                        if keyed then
                            let! _ = Act.keyed store "beta" "key" hb k
                            ()

                        if checkpoints then
                            do!
                                Act.save store "alpha" {
                                    Seq = 2
                                    Hash = "a-2"
                                    Body = "state"
                                }

                        let! feedBefore = if feed then Act.feed store 0L 1000 else async.Return []
                        let again = reopen store
                        let! names = Act.names again
                        e.Equal("the names", [ "alpha"; "beta" ], names)
                        let! head = Act.head again "alpha"
                        e.Equal("the head of alpha", ha, head)
                        let! rows = Act.all again "alpha"
                        e.Equal("the rows of alpha", a, rows)
                        let hb' = if keyed then Rows.headAfter hb k else hb
                        let! head = Act.head again "beta"
                        e.Equal("the head of beta", hb', head)

                        if keyed then
                            let! retry = Act.keyed again "beta" "key" hb k
                            e.Equal("the key", Ok(KeyedOutcome.Duplicate hb'), retry)

                        if checkpoints then
                            let! kept = Act.checkpoints again "alpha"

                            e.Equal(
                                "the checkpoints",
                                [
                                    {
                                        Seq = 2
                                        Hash = "a-2"
                                        Body = "state"
                                    }
                                ],
                                kept
                            )

                        if feed then
                            let! feedAfter = Act.feed again 0L 1000
                            e.Equal("the feed", feedBefore, feedAfter)

                        let next = Rows.count ha "a" 1
                        let! after = Act.append again "alpha" ha next
                        e.Equal("the next append", Rows.headAfter ha next, after)
                    }))

    // ---------------------------------------------------------------------------------------------------------------
    //  Acts that race. A store's acts may be called from several threads at once (DECISIONS.md D8); these laws release
    //  several acts on one head together, round after round, enough rounds that a store whose guard is not one step
    //  with its write fails on .NET each time they run.
    // ---------------------------------------------------------------------------------------------------------------

    /// How many rounds a racing law runs, and how many acts race in each.
    let private rounds, racers = 64, 4

    /// The head a round races at: empty in odd rounds, one row in even ones.
    let private startOf (store: StreamStore) (stream: string) (round: int) : Async<Row list * Head> = async {
        if round % 2 = 0 then
            let rows = Rows.count Head.empty "s" 1
            let! head = Act.append store stream Head.empty rows
            return rows, head
        else
            return [], Head.empty
    }

    /// Record the rounds that failed: how many, and what the first of them found.
    let private rounding (e: Expect) (failures: string list) =
        match List.rev failures with
        | [] -> ()
        | first :: _ as all -> e.That(sprintf "%d of %d rounds failed; the first: %s" all.Length rounds first, false)

    let racingAppends =
        simple
            "of several appends racing one head, exactly one lands, and every other answers Stale naming the winner's head"
            [ Capability.Base ]
            (fun e store -> async {
                let failures = ref []

                for round in 1..rounds do
                    let stream = sprintf "race-%d" round
                    let! before, start = startOf store stream round
                    let offers = List.init racers (fun i -> Rows.count start (sprintf "r%d" i) 2)

                    let! answers =
                        offers
                        |> List.map (fun rows () -> Act.tryAppend store stream start rows)
                        |> Race.together

                    let! held = Act.all store stream

                    let winners =
                        List.zip offers answers
                        |> List.choose (fun (rows, answer) ->
                            match answer with
                            | Ok head -> Some(rows, head)
                            | Error _ -> None)

                    let problem =
                        match winners with
                        | [ rows, head ] ->
                            let stale = Error(AppendRefusal.Stale(start, head))

                            if head <> Rows.headAfter start rows then
                                Some(sprintf "round %d: the winner answered %A" round head)
                            elif answers |> List.exists (fun a -> Result.isError a && a <> stale) then
                                Some(
                                    sprintf "round %d: a losing append answered other than %A: %A" round stale answers
                                )
                            elif held <> before @ rows then
                                Some(sprintf "round %d: the stream holds %A" round held)
                            else
                                None
                        | _ ->
                            Some(
                                sprintf "round %d: %d of %d racing appends landed, not one" round winners.Length racers
                            )

                    match problem with
                    | Some p -> failures.Value <- p :: failures.Value
                    | None -> ()

                rounding e failures.Value
            })

    let racingKeys =
        simple
            "keyed appends racing under one key write once, and every one answers the same receipt"
            [ Capability.Keyed ]
            (fun e store -> async {
                let failures = ref []

                for round in 1..rounds do
                    let stream = sprintf "race-%d" round
                    let! before, start = startOf store stream round
                    let rows = Rows.count start "k" 2
                    let receipt = Rows.headAfter start rows

                    let! answers =
                        List.init racers (fun _ () -> Act.keyed store stream "the key" start rows)
                        |> Race.together

                    let! held = Act.all store stream

                    let appended =
                        answers
                        |> List.filter (fun a -> a = Ok(KeyedOutcome.Appended receipt))
                        |> List.length

                    let duplicates =
                        answers
                        |> List.filter (fun a -> a = Ok(KeyedOutcome.Duplicate receipt))
                        |> List.length

                    if appended <> 1 || duplicates <> racers - 1 then
                        failures.Value <-
                            sprintf
                                "round %d: %d appended and %d duplicates of %A, not 1 and %d: %A"
                                round
                                appended
                                duplicates
                                receipt
                                (racers - 1)
                                answers
                            :: failures.Value
                    elif held <> before @ rows then
                        failures.Value <- sprintf "round %d: the stream holds %A" round held :: failures.Value

                rounding e failures.Value
            })

    /// Every law, base acts first.
    let all: Law list = [
        emptyStream
        appendLands
        staleRefused
        everyRowOrNone
        emptyAppend
        readRange
        independentStreams
        refusedLeavesNoStream
        anyText
        linksUnchecked
        unkeepableRefused
        racingAppends
        keyedOnce
        keyedRefusedRecordsNoKey
        keyedEmptyLeavesKeyFresh
        keysPerStream
        keysOutliveCompaction
        keysLeaveWithRetire
        racingKeys
        checkpointsFound
        checkpointsRefused
        compactionInOneStep
        compactionNeedsCheckpoint
        compactionThroughHead
        feedOneOrder
        feedNeverBehind
        feedPages
        feedDropsCompacted
        feedDropsRetired
        retiredIsNew
        retireTouchesNoOther
        heldRefusesRival
        releaseFrees
        holdPerStream
        abandonedFrees
        durability
    ]

    /// One law's verdict on a fresh store of the subject: skipped when the store does not claim what it needs, and
    /// failed, never raised, when it throws.
    let check (subject: Subject) (law: Law) : Async<LawResult> = async {
        let result (verdict: Verdict) = {
            Law = law.Name
            Needs = law.Needs
            Verdict = verdict
        }

        try
            let store = subject.Fresh()

            match law.Needs |> List.filter (Capability.claimed store >> not) with
            | [] ->
                let! verdict = law.Check subject store
                return result verdict
            | missing ->
                return
                    result (
                        Verdict.Skipped(
                            sprintf
                                "the store does not claim %s"
                                (missing |> List.map (sprintf "%A") |> String.concat ", ")
                        )
                    )
        with ex ->
            return result (Verdict.Failed [ sprintf "raised: %s" ex.Message ])
    }

    /// The given laws over the subject, one after another, each over a fresh store.
    let runWith (laws: Law list) (subject: Subject) : Async<Report> = async {
        let results = ResizeArray<LawResult>()

        for l in laws do
            let! r = check subject l
            results.Add r

        return {
            Subject = subject.Name
            Results = List.ofSeq results
        }
    }

    /// Every law over the subject: the one call a host makes.
    let run (subject: Subject) : Async<Report> = runWith all subject
