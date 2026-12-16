// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The binding: a Core op stream over a store, and a record kind whose rows leave their place and links implicit.
module Fuaran.StreamStore.Tests.BoundTests

open Fuaran.Core
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check

/// A Core stream of integers, summed, under the portable hash.
let private witness: StreamWitness<int, int, string> = {
    Apply = fun op state -> Ok(state + op)
    Encode = string
    Decode =
        fun text ->
            match System.Int32.TryParse text with
            | true, value -> Ok value
            | _ -> Error(sprintf "%s is not an integer" text)
}

let private stream = OpStream.canonical OpStream.defaultHash witness
let private binding = Bound.ofStream stream
let private actor = Actor.Human "tester"

/// The records of `ops` chained onto `records`.
let private chain (records: OpRecord<int> list) (ops: int list) : OpRecord<int> list =
    match OpStream.appendMany stream actor ops 0 records with
    | Ok(_, all) -> all
    | Error(i, e) -> failwithf "op %d was rejected: %s" i e

let private headOf (records: OpRecord<int> list) : Head =
    match List.tryLast records with
    | Some r -> { Seq = r.Seq + 1; Hash = r.Hash }
    | None -> Head.empty

/// A memory store whose reads `f` rewrites, row by row.
let private readingThrough (f: Row -> Row) : StreamStore =
    let store = MemoryStore.create ()
    let s = StreamStore.streams store

    StreamStore.create {
        s with
            Read = fun name from upTo -> s.Read name from upTo |> Reply.map (Result.map (List.map f))
    }

let private reason (fault: Result<'a, BoundFault>) : ChainBreakReason option =
    match fault with
    | Error(BoundFault.Broken b) -> Some b.Reason
    | _ -> None

/// A record kind in the shape of a journal whose line is a digest and a payload, chained by a hash of its own from a
/// genesis bound to the stream's name: its row's body is the payload alone, and its place and previous link are the
/// row's.
type private Line = {
    Place: int
    Prev: string
    Digest: string
    Payload: string
}

let private lineHash: HashFn =
    fun prev payload -> Hash.sha256Hex (prev + "\n" + payload)

let private journal: Binding<Line> = {
    Shape = {
        SeqOf = _.Place
        PrevOf = _.Prev
        HashOf = _.Digest
        PayloadOf = _.Payload
        Link =
            fun line prev digest -> {
                line with
                    Prev = prev
                    Digest = digest
            }
    }
    Hash = lineHash
    Anchor =
        fun name -> {
            Seq = 0
            PrevHash = Hash.sha256Hex ("journal-v1\n" + name)
        }
    Encode = fun line -> Ok line.Payload
    Decode =
        fun row ->
            Ok {
                Place = row.Seq - 1
                Prev = row.Prev
                Digest = row.Hash
                Payload = row.Body
            }
    Admission = Admission.Full
    Load = LoadVerification.Full
}

let private lines (name: string) (payloads: string list) : Line list =
    payloads
    |> List.fold
        (fun acc payload ->
            ChainShape.append
                journal.Shape
                journal.Hash
                (journal.Anchor name)
                (fun place -> {
                    Place = place
                    Prev = ""
                    Digest = ""
                    Payload = payload
                })
                acc)
        []

let cases: Case list = [
    case "a Core stream's records append in one call and read back verified"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2; 3 ]
        let head = ok "the append" (now (Bound.append binding store "s" Head.empty records))
        equal expect "the head" (headOf records) head
        equal expect "the records read back" (Ok records) (now (Bound.read binding store "s" 1 3))
        let more = chain records [ 4; 5 ]
        let tail = List.skip 3 more
        equal expect "the next append" (Ok(headOf more)) (now (Bound.append binding store "s" head tail))
        equal expect "every record" (Ok more) (now (Bound.read binding store "s" 0 100))
        equal expect "a window" (Ok(more |> List.skip 1 |> List.truncate 2)) (now (Bound.read binding store "s" 2 3))

    case "a Core stream's rows are its record lines: joined, Jsonl.readVerified reads them"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 7; -2; 40 ]

        ok "the append" (now (Bound.append binding store "s" Head.empty records))
        |> ignore

        let rows = ok "the read" (now ((StreamStore.streams store).Read "s" 1 3))
        let text = rows |> List.map _.Body |> String.concat "\n"
        equal expect "the file read back" (Ok records) (Jsonl.readVerified stream text)

        equal
            expect
            "each row's links are its record's"
            true
            (List.forall2
                (fun (row: Row) (r: OpRecord<int>) -> row.Seq = r.Seq + 1 && row.Prev = r.PrevHash && row.Hash = r.Hash)
                rows
                records)

    case "a run that does not chain from the head is refused by the walk, and the store is untouched"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2; 3 ]

        let tampered =
            records |> List.mapi (fun i r -> if i = 1 then { r with Op = 9 } else r)

        let refused = now (Bound.append binding store "s" Head.empty tampered)

        match refused with
        | Error(BoundRefusal.Broken b) ->
            equal expect "the break" ChainBreakReason.HashMismatch b.Reason
            equal expect "where" 1 b.Index
        | other -> expect (sprintf "a tampered run answered %A" other) false

        equal expect "the head" (Ok Head.empty) (now ((StreamStore.streams store).Head "s"))
        let head = ok "the append" (now (Bound.append binding store "s" Head.empty records))
        let again = now (Bound.append binding store "s" head records)

        match again with
        | Error(BoundRefusal.Broken b) ->
            equal expect "a run re-offered at the new head" ChainBreakReason.SequenceMismatch b.Reason
        | other -> expect (sprintf "a run re-offered at the new head answered %A" other) false

    case "a run appended at a stale head is the store's refusal, naming the head it holds"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2 ]
        let head = ok "the append" (now (Bound.append binding store "s" Head.empty records))
        let rival = chain [] [ 5 ]

        equal
            expect
            "the refusal"
            (Error(BoundRefusal.Store(AppendRefusal.Stale(Head.empty, head))))
            (now (Bound.append binding store "s" Head.empty rival))

    case
        "admission off writes what the walk would refuse; a full read then refuses it, and a read with load off does not"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2; 3 ]

        let tampered =
            records |> List.mapi (fun i r -> if i = 2 then { r with Op = 9 } else r)

        let loose = {
            binding with
                Admission = Admission.Off
        }

        ok "the unchecked append" (now (Bound.append loose store "s" Head.empty tampered))
        |> ignore

        equal
            expect
            "the full read"
            (Some ChainBreakReason.HashMismatch)
            (reason (now (Bound.read binding store "s" 1 3)))

        equal
            expect
            "a read with load off"
            (Ok tampered)
            (now (
                Bound.read
                    {
                        binding with
                            Load = LoadVerification.Off
                    }
                    store
                    "s"
                    1
                    3
            ))

        equal
            expect
            "a tail of one"
            (Some ChainBreakReason.HashMismatch)
            (reason (
                now (
                    Bound.read
                        {
                            binding with
                                Load = LoadVerification.Tail 1
                        }
                        store
                        "s"
                        1
                        3
                )
            ))

    case "a record the binding cannot encode is refused before the store"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2 ]

        let picky = {
            binding with
                Encode = fun r -> if r.Op = 2 then Error "two" else binding.Encode r
        }

        equal
            expect
            "the refusal"
            (Error(BoundRefusal.Unencodable(1, "two")))
            (now (Bound.append picky store "s" Head.empty records))

        equal expect "the head" (Ok Head.empty) (now ((StreamStore.streams store).Head "s"))

    case "a body changed in the store is found when it is read"
    <| fun expect ->
        let store =
            readingThrough (fun row ->
                if row.Seq = 2 then
                    {
                        row with
                            Body = row.Body.Replace("\"op\":2", "\"op\":8")
                    }
                else
                    row)

        let records = chain [] [ 1; 2; 3 ]

        ok "the append" (now (Bound.append binding store "s" Head.empty records))
        |> ignore

        equal
            expect
            "the full read"
            (Some ChainBreakReason.HashMismatch)
            (reason (now (Bound.read binding store "s" 1 3)))

        equal
            expect
            "a tail that leaves it out"
            (Ok(List.skip 2 records))
            (now (
                Bound.read
                    {
                        binding with
                            Load = LoadVerification.Tail 1
                    }
                    store
                    "s"
                    1
                    3
             )
             |> Result.map (List.skip 2))

    case "a row whose links are not its body's is undecodable"
    <| fun expect ->
        let store =
            readingThrough (fun row -> if row.Seq = 2 then { row with Hash = "moved" } else row)

        let records = chain [] [ 1; 2; 3 ]

        ok "the append" (now (Bound.append binding store "s" Head.empty records))
        |> ignore

        match
            now (
                Bound.read
                    {
                        binding with
                            Load = LoadVerification.Off
                    }
                    store
                    "s"
                    1
                    3
            )
        with
        | Error(BoundFault.Undecodable(2, _)) -> ()
        | other -> expect (sprintf "the read answered %A" other) false

    case "a window read after a compaction is walked from its first row's own link"
    <| fun expect ->
        let store = MemoryStore.create ()
        let records = chain [] [ 1; 2; 3; 4 ]

        ok "the append" (now (Bound.append binding store "s" Head.empty records))
        |> ignore

        let checkpoints = (StreamStore.checkpoints store).Value

        ok
            "the checkpoint"
            (now (
                checkpoints.Save "s" {
                    Seq = 2
                    Hash = records[1].Hash
                    Body = "3"
                }
            ))
        |> ignore

        ok "the compaction" (now (checkpoints.Compact "s" 2)) |> ignore
        equal expect "the rows above the checkpoint" (Ok(List.skip 2 records)) (now (Bound.read binding store "s" 1 4))

    case "the empty head reads as the binding's anchor"
    <| fun expect ->
        equal expect "a Core stream's" (Anchor.genesis stream.Config) (Bound.anchorOf binding "any" Head.empty)
        equal expect "a later head" { Seq = 3; PrevHash = "h" } (Bound.anchorOf binding "any" { Seq = 3; Hash = "h" })

    case "a record kind whose rows leave place and links implicit binds, with its genesis from the stream's name"
    <| fun expect ->
        let store = MemoryStore.create ()
        let written = lines "run-1" [ "{\"step\":1}"; "{\"step\":2}"; "{\"step\":3}" ]

        let head =
            ok "the append" (now (Bound.append journal store "run-1" Head.empty written))

        equal expect "the head" { Seq = 3; Hash = written[2].Digest } head
        let rows = ok "the read" (now ((StreamStore.streams store).Read "run-1" 1 3))
        equal expect "each body is the payload alone" (written |> List.map _.Payload) (rows |> List.map _.Body)
        equal expect "the lines read back" (Ok written) (now (Bound.read journal store "run-1" 1 3))
        // The same rows under another name hang from another genesis, and the walk says so.
        ok "the copy" (now ((StreamStore.streams store).Append "run-2" Head.empty rows))
        |> ignore

        equal
            expect
            "the rows under another name"
            (Some ChainBreakReason.PrevHashLinkBroken)
            (reason (now (Bound.read journal store "run-2" 1 3)))
]
