// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

/// A stored row (DECISIONS.md D3, D6): its place in its stream, the two hash links a chained record carries, and its
/// text. A store keeps all four exactly as given. It never reads `Body` and never computes, or checks, `Hash` or
/// `Prev`: whether a row chains is the binding's question (`Fuaran.StreamStore.Bound`), asked before a row reaches a
/// store and again when it is read.
type Row = {
    /// The row's place in its stream, counted from 1: the first row ever appended is 1, the next 2, and so on.
    Seq: int
    /// The hash the row's record names as its predecessor's.
    Prev: string
    /// The row's record's own hash: the stream's head hash once this is its last row.
    Hash: string
    /// The record's text, opaque to the store.
    Body: string
}

/// Where a stream stands (DECISIONS.md D4): its last row's sequence and hash. The head is the guard every append is
/// made against. An empty stream is at `Head.empty`, sequence 0 with no hash; the store holds no genesis, so a binding
/// reads that head as its own anchor. A compaction never moves a head, and a retire returns it to `Head.empty`.
type Head = {
    /// The last row's sequence: the number of rows the stream has ever been appended, compacted ones included.
    Seq: int
    /// The last row's `Hash`, or `""` for an empty stream.
    Hash: string
}

[<RequireQualifiedAccess>]
module Head =

    /// The head of a stream that holds no row and never has.
    let empty: Head = { Seq = 0; Hash = "" }

    /// The head a stream stands at once `row` is its last.
    let ofRow (row: Row) : Head = { Seq = row.Seq; Hash = row.Hash }

/// Why a store wrote nothing (DECISIONS.md D4). Every refusal leaves the stream exactly as it was.
[<RequireQualifiedAccess>]
type AppendRefusal =
    /// The stream is not at the head the caller expected. `actual` is the head the store holds, so a caller can rebuild
    /// its rows against it without a second read.
    | Stale of expected: Head * actual: Head
    /// The head matched, and a row is not at the next place: the rows of an append are numbered from the head's
    /// sequence plus one, one after another. `expected` is the place the row should have, `actual` the one it names.
    | Misplaced of expected: int * actual: int
    /// Another live process holds the stream (`Hold`). `detail` says what the store knows of the holder.
    | Held of detail: string
    /// The store cannot keep the append's text exactly as given (DECISIONS.md D3): a body, the stream's name or a key
    /// holds what the store's medium cannot represent, such as an unpaired surrogate in a store that keeps UTF-8.
    /// `detail` names what and where. A store never changes such text to keep it; it refuses, and writes nothing.
    | Unkeepable of detail: string
    /// The store could not do the act: its storage failed or could not be reached. Nothing was written.
    | Unavailable of reason: string

[<RequireQualifiedAccess>]
type Durability =
    /// Gone when the process that holds the store ends.
    | Volatile
    /// A store opened again over the same storage, after the process that wrote it ended, reads back every stream as
    /// the last answered act left it.
    | SurvivesRestart

/// What every store does (DECISIONS.md D2). This record is frozen at 1.0: a store grows by capabilities
/// (`StreamStore.withKeyed` and the rest), never by a field here.
///
/// A store's acts, these and its capabilities', may be called from several threads at once (DECISIONS.md D8). Each
/// act is one step: of several appends racing one head exactly one lands and every other is refused `Stale`, and a
/// read sees the stream as one act left it, never half of one. A store calls the caller's callback once, and holds no
/// lock of its own while it does, so a callback may act on the store again.
type Streams = {
    /// Append every row to the stream, hung from `expected`, or none of them. The rows are numbered from
    /// `expected.Seq + 1`. Answers the new head; an empty list at the head answers the head and writes nothing.
    Append: string -> Head -> Row list -> Reply<Result<Head, AppendRefusal>>
    /// The stream's rows whose sequence lies between two sequences, both included, in sequence order. Rows a
    /// compaction removed are not answered; a range beyond the head answers what lies inside the head.
    Read: string -> int -> int -> Reply<Result<Row list, string>>
    /// The stream's head; `Head.empty` for a stream the store has never been appended.
    Head: string -> Reply<Result<Head, string>>
    /// The streams whose head is not `Head.empty`, each once, in ordinal order.
    Names: unit -> Reply<Result<string list, string>>
    /// What the store promises of a restart.
    Durability: Durability
}
