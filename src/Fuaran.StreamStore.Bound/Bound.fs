// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open Fuaran.Core

/// How much of an offered run of records `Bound.append` checks before it reaches the store.
[<RequireQualifiedAccess>]
type Admission =
    /// Walk the whole run from the expected head with Core's chain walker: every record at its place, linked to its
    /// predecessor, and hashing to what it says. The default.
    | Full
    /// Admit whatever is offered: for a caller deliberately writing what the walk would refuse, such as a corruption
    /// fixture or a migration that verifies afterwards. The store still refuses a row out of place.
    | Off

/// How much of a read window `Bound.read` walks after it decodes it.
[<RequireQualifiedAccess>]
type LoadVerification =
    /// Walk the whole window. The default.
    | Full
    /// Walk only the last `records` of the window, hung from the first of them. `records <= 0` walks nothing.
    | Tail of records: int
    /// Walk nothing: the caller takes integrity on itself.
    | Off

/// How one kind of chained record is stored (DECISIONS.md D6, D7): its shape and hash, which are Core's; where an
/// empty stream's chain hangs from; its text; and how hard to check it.
type Binding<'R> = {
    /// Where a record sits, what it links to, what it hashes to and what its hash is computed over. A record at Core's
    /// zero-based place `n` is stored as the row at sequence `n + 1`.
    Shape: ChainShape<'R>
    /// The chain hash, `hash previous payload`.
    Hash: HashFn
    /// Where a stream's chain hangs from while the stream is empty: its genesis, by the stream's name. A store holds no
    /// genesis, so `Head.empty` reads as this anchor.
    Anchor: string -> Anchor
    /// A record's body: its text, as the row keeps it.
    Encode: 'R -> Result<string, string>
    /// The record a row holds. Given the whole row, so a record whose text leaves its place and links implicit takes
    /// them from the row.
    Decode: Row -> Result<'R, string>
    Admission: Admission
    Load: LoadVerification
}

/// Why `Bound.append` did not land: it wrote nothing, unless the store answered `AppendRefusal.Indeterminate`, when the
/// store cannot say whether the rows landed (DECISIONS.md D4).
[<RequireQualifiedAccess>]
type BoundRefusal =
    /// The store refused the rows, or cannot say whether they landed (`AppendRefusal.Indeterminate`).
    | Store of AppendRefusal
    /// The run does not chain from the expected head: Core's walker's first break, indexed within the run.
    | Broken of ChainBreak
    /// The binding could not encode the record at `index` in the run.
    | Unencodable of index: int * reason: string

/// Why `Bound.read` answered no records.
[<RequireQualifiedAccess>]
type BoundFault =
    /// The store could not read.
    | Store of reason: string
    /// The row at `seq` does not decode to a record, or decodes to one whose place or links are not the row's.
    | Undecodable of seq: int * reason: string
    /// The records do not chain: Core's walker's first break, indexed within the window walked.
    | Broken of ChainBreak

/// A chained record of any kind over a store (DECISIONS.md D6): the chain is checked here, by Core's walker, when
/// records are appended and when they are read, so no store checks one.
[<RequireQualifiedAccess>]
module Bound =

    /// The anchor the next record hangs from when the stream stands at `head`.
    let anchorOf (binding: Binding<'R>) (stream: string) (head: Head) : Anchor =
        if head = Head.empty then
            binding.Anchor stream
        else
            { Seq = head.Seq; PrevHash = head.Hash }

    /// The row a record is stored as.
    let private rowOf (binding: Binding<'R>) (record: 'R) (body: string) : Row = {
        Seq = binding.Shape.SeqOf record + 1
        Prev = binding.Shape.PrevOf record
        Hash = binding.Shape.HashOf record
        Body = body
    }

    let private encodeAll (binding: Binding<'R>) (records: 'R list) : Result<Row list, BoundRefusal> =
        let rec go (i: int) (acc: Row list) =
            function
            | [] -> Ok(List.rev acc)
            | record :: rest ->
                match binding.Encode record with
                | Ok body -> go (i + 1) (rowOf binding record body :: acc) rest
                | Error reason -> Error(BoundRefusal.Unencodable(i, reason))

        go 0 [] records

    /// Append records to a stream that stands at `expected`, in one call to the store: walked from the expected head
    /// under the binding's admission, encoded, and appended as rows, every one or none. Answers the new head.
    let append
        (binding: Binding<'R>)
        (store: StreamStore)
        (stream: string)
        (expected: Head)
        (records: 'R list)
        : Reply<Result<Head, BoundRefusal>> =
        let broken =
            match binding.Admission with
            | Admission.Off -> None
            | Admission.Full -> ChainShape.walk binding.Shape binding.Hash (anchorOf binding stream expected) records

        match broken with
        | Some b -> Reply.now (Error(BoundRefusal.Broken b))
        | None ->
            match encodeAll binding records with
            | Error refusal -> Reply.now (Error refusal)
            | Ok rows ->
                (StreamStore.streams store).Append stream expected rows
                |> Reply.map (Result.mapError BoundRefusal.Store)

    let private decodeAll (binding: Binding<'R>) (rows: Row list) : Result<'R list, BoundFault> =
        let rec go (acc: 'R list) =
            function
            | [] -> Ok(List.rev acc)
            | (row: Row) :: rest ->
                match binding.Decode row with
                | Error reason -> Error(BoundFault.Undecodable(row.Seq, reason))
                | Ok record ->
                    let shape = binding.Shape

                    if shape.SeqOf record + 1 <> row.Seq then
                        Error(
                            BoundFault.Undecodable(
                                row.Seq,
                                sprintf "the record names place %d, the row %d" (shape.SeqOf record + 1) row.Seq
                            )
                        )
                    elif shape.PrevOf record <> row.Prev || shape.HashOf record <> row.Hash then
                        Error(BoundFault.Undecodable(row.Seq, "the record's links are not the row's"))
                    else
                        go (record :: acc) rest

        go [] rows

    /// Walk a window of rows and their records: hung from the binding's anchor when the window begins at the
    /// stream's first row, and from its first row's own link otherwise.
    let private walkWindow (binding: Binding<'R>) (stream: string) (window: (Row * 'R) list) : BoundFault option =
        match window with
        | [] -> None
        | (first, _) :: _ ->
            let anchor =
                if first.Seq = 1 then
                    binding.Anchor stream
                else
                    {
                        Seq = first.Seq - 1
                        PrevHash = first.Prev
                    }

            ChainShape.walk binding.Shape binding.Hash anchor (List.map snd window)
            |> Option.map BoundFault.Broken

    /// The stream's records between two sequences, both included: read from the store, decoded, and walked under the
    /// binding's load verification.
    let read
        (binding: Binding<'R>)
        (store: StreamStore)
        (stream: string)
        (from: int)
        (upTo: int)
        : Reply<Result<'R list, BoundFault>> =
        (StreamStore.streams store).Read stream from upTo
        |> Reply.map (fun read ->
            match read with
            | Error reason -> Error(BoundFault.Store reason)
            | Ok rows ->
                decodeAll binding rows
                |> Result.bind (fun records ->
                    let window = List.zip rows records

                    let walked =
                        match binding.Load with
                        | LoadVerification.Off -> None
                        | LoadVerification.Full -> walkWindow binding stream window
                        | LoadVerification.Tail n when n <= 0 -> None
                        | LoadVerification.Tail n ->
                            walkWindow binding stream (List.skip (max 0 (window.Length - n)) window)

                    match walked with
                    | Some fault -> Error fault
                    | None -> Ok records))

    /// The binding for a Core op stream (DECISIONS.md D7): a row's body is Core's own record line, so a stream's rows
    /// written one per line are a file `Jsonl.readVerified` reads. Admission and load are `Full`; the stream's genesis
    /// is its config's, whatever the stream's name.
    let ofStream (s: Stream<'Op, 'State, 'Rej>) : Binding<OpRecord<'Op>> = {
        Shape = ChainShape.records s.Config s.Witness.Encode
        Hash = s.HashFn
        Anchor = fun _ -> Anchor.genesis s.Config
        Encode = fun record -> Jsonl.tryWrite s.Witness [ record ] |> Result.mapError JsonlWriteFault.toString
        Decode =
            fun row ->
                match Jsonl.read s.Witness row.Body with
                | Ok [ record ] -> Ok record
                | Ok records -> Error(sprintf "the body holds %d records, not one" records.Length)
                | Error fault -> Error(StreamLoadFault.toString fault)
        Admission = Admission.Full
        Load = LoadVerification.Full
    }
