// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

/// What a keyed append did. Both cases carry the receipt of the FIRST call made under the key: the head that call
/// left the stream at. The case says whether this call is the one that wrote.
[<RequireQualifiedAccess>]
type KeyedOutcome =
    | Appended of receipt: Head
    | Duplicate of receipt: Head

/// Keyed append: an append under a caller's key, so a retry after a lost answer writes nothing twice.
type Keyed = {
    /// Append rows to a stream under a key, as `Streams.Append` does. The first call for a `(stream, key)` that writes
    /// answers `Appended` with the new head. Every later call for that key writes nothing and answers `Duplicate` with
    /// the first call's receipt, whatever its head and rows say: a retry is known by its key. A refused call records
    /// no key. A call with no rows under a fresh key is decided by the head alone, as an empty `Streams.Append` is: at
    /// the head it answers `Appended` with the head, writes nothing and records no key, since nothing landed for the key
    /// to name; anywhere else it is `Stale`. Keys outlive compaction, and leave with their stream when it is retired.
    Append: string -> string -> Head -> Row list -> Reply<Result<KeyedOutcome, AppendRefusal>>
}

/// A body kept at a sequence: what a reader resumes from instead of the rows at or below it.
type Checkpoint = {
    /// The sequence the body stands at: it covers the stream's rows 1 to `Seq`.
    Seq: int
    /// The stream's head hash at `Seq`, so the rows above hang from `{ Seq = Seq; Hash = Hash }`. Kept as given.
    Hash: string
    /// The checkpoint's text, opaque to the store.
    Body: string
}

/// What one compaction removed.
type Compaction = {
    /// Rows removed: those at or below the checkpoint.
    Rows: int
    /// Checkpoints removed: those below the checkpoint compacted through.
    Checkpoints: int
}

/// Checkpoints, and compaction through one in a single step. A refused save or compaction writes nothing, and its
/// error says why. An error from a store whose storage failed once the write had been asked to commit says instead that
/// the store cannot say whether it was written, as `AppendRefusal.Indeterminate` does: read the stream's checkpoints,
/// or its rows, to find out (DECISIONS.md D4).
type Checkpoints = {
    /// Keep a checkpoint on a stream with rows (DECISIONS.md D10). Refused when the stream has never been appended
    /// (its head is `Head.empty`, so there is nothing to stand for, at 0 or anywhere), when its sequence lies above the
    /// stream's head or below 0, when the stream already holds a checkpoint at that sequence, and when the store cannot
    /// keep its text exactly as given (DECISIONS.md D3).
    Save: string -> Checkpoint -> Reply<Result<unit, string>>
    /// The stream's checkpoint with the greatest sequence at or below the one given, if any.
    Latest: string -> int -> Reply<Result<Checkpoint option, string>>
    /// Every checkpoint of the stream, in sequence order.
    List: string -> Reply<Result<Checkpoint list, string>>
    /// Compact a stream through the checkpoint at a sequence, in one step: the rows at or below it and the checkpoints
    /// below it go, and the head, the checkpoint and every key stay. Refused, removing nothing, when the stream holds
    /// no checkpoint at that sequence.
    Compact: string -> int -> Reply<Result<Compaction, string>>
}

/// One row as the feed serves it.
type FeedEntry = {
    /// The row's place in the feed. Positions start at 1, rise with every row appended to any stream, and are never
    /// reused.
    Position: int64
    /// The stream the row is in.
    Stream: string
    Row: Row
}

/// The feed: one order across every stream.
type Feed = {
    /// At most `count` of the rows the store holds whose position lies after `position`, in position order; 0 reads
    /// from the start. No row is ever served at or behind a position a read has already served: a row appended later
    /// lies after every row before it. Rows a compaction or a retire removed are no longer served.
    Read: int64 -> int -> Reply<Result<FeedEntry list, string>>
}

/// A hold across processes: one live process may use a stream at a time.
type Hold = {
    /// Give up this process's hold on a stream, so another may take it. `Ok` for a stream this process does not hold.
    /// A stream is held by the first act a process makes on it; while it is held, another process's append is refused
    /// `AppendRefusal.Held` and its reads are refused, before anything is read or written. A process that ends gives up
    /// every hold it had.
    Release: string -> Reply<Result<unit, string>>
}

/// Retire: remove a stream and everything under it.
type Retire = {
    /// Remove the stream's rows, head, keys and checkpoints, and its rows from the feed. The stream then reads as one
    /// never appended. Whether a stream may be retired is the caller's rule. `Ok` for a stream the store does not hold.
    /// An error removed nothing, unless it says the store cannot say whether the retire was written, as `Checkpoints`
    /// errors do: read the stream to find out.
    Retire: string -> Reply<Result<unit, string>>
}
