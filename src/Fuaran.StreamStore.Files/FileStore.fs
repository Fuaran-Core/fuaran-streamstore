// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open System
open System.IO
open System.Security.Cryptography

/// What a file store is told of its streams that only its caller knows (DECISIONS.md D13).
type FileSettings = {
    /// A stream's genesis, by its name: the `Prev` its first row has when that row is written, and read, as a plain
    /// line. A writer whose first line hangs from a genesis bound to the stream (a journal chained from its run) gives
    /// it, so the file it wrote reads as a stream and the store writes such a first row the same way. `None`: every first
    /// row is written as a full line, and a plain first line is read as damage.
    Genesis: (string -> string) option
    /// The name of a stream whose file has no name file beside it (a directory an older writer kept, which named no
    /// stream), from the body of the stream's first row. `None`, or an answer of `None`, makes `Names` an error naming
    /// the file: a stream is never left out of the names silently.
    NameOf: (string -> string option) option
}

[<RequireQualifiedAccess>]
module FileSettings =

    /// No genesis and no way to name a stream from its rows: what a directory only this store has written needs.
    let standard: FileSettings = { Genesis = None; NameOf = None }

/// Where a write can be made to fail, for the suite only (DECISIONS.md D13): each is the real act, which the suite
/// replaces with one that fails before, during or after it. Internal: no caller of the store reaches it.
type internal FileFaults = {
    /// Open a file for writing: a stream's file, or its name file.
    Open: string -> FileMode -> FileStream
    Write: FileStream -> byte[] -> unit
    /// Flush through to the disk.
    Flush: FileStream -> unit
    /// Cut a file back to a length, and flush the cut.
    Cut: FileStream -> int64 -> unit
    /// Called once an append's head has been compared, before it writes: a seam to make appends collide.
    Compared: unit -> unit
}

[<RequireQualifiedAccess>]
module internal FileFaults =

    /// No fault: each act is the file's own. A stream's file is written through to the disk, unbuffered.
    let none: FileFaults = {
        Open =
            fun path mode -> new FileStream(path, mode, FileAccess.Write, FileShare.Read, 0, FileOptions.WriteThrough)
        Write = fun stream bytes -> stream.Write(bytes, 0, bytes.Length)
        Flush = fun stream -> stream.Flush true
        Cut =
            fun stream length ->
                stream.SetLength length
                stream.Flush true
        Compared = ignore
    }

/// One directory of streams, as one handle opens it.
type internal FileDirectory = {
    Directory: string
    Settings: FileSettings
    Holds: HoldTable
    Faults: FileFaults
    /// Whether the acts on one stream run one at a time under its hold. Off only for the suite's case that shows the
    /// racing law failing without it.
    Serialise: bool
}

/// The file store (DECISIONS.md D13): a directory with one file for each stream, in the line form a journal chained
/// from its run already has, so such a journal reads as a stream. It claims the hold and retire, and declares
/// `SurvivesRestart`. Every act on a stream takes this process's hold on it first and runs under it, one at a time;
/// `Names` takes none. The caller's callback runs after every lock is released.
///
/// An answered append has been flushed to the disk, and survives the process being killed. The directory that names
/// a stream's files is never synced (a known limit, D13): a power loss is survived only by a stream whose files'
/// directory entries are already on the disk, on a disk that honours a flush. On Linux a power loss soon after a
/// stream's first append can lose the whole stream, and one soon after a retire can bring it back. Windows is not
/// measured.
[<RequireQualifiedAccess>]
module FileStore =

    /// The file of a stream's rows is named by the SHA-256 of its name, in lowercase hexadecimal, with this extension.
    [<Literal>]
    let DataExtension = ".journal"

    /// The file of a stream's name, beside its rows: the name's UTF-8 bytes.
    [<Literal>]
    let NameExtension = ".name"

    /// The file whose exclusive open is the hold on a stream.
    [<Literal>]
    let LockExtension = ".lock"

    /// The SHA-256 of a stream's name's UTF-8 bytes, in lowercase hexadecimal: the stem of its files.
    let stemOf (name: string) : string =
        Convert.ToHexString(SHA256.HashData(FileForm.utf8.GetBytes name)).ToLowerInvariant()

    let private pathOf (dir: FileDirectory) (extension: string) (name: string) : string =
        Path.Combine(dir.Directory, stemOf name + extension)

    // -------------------------------------------------------------------------------------------------------------
    //  Text the file cannot keep. A stream's file and its name file are UTF-8, and an unpaired surrogate has no UTF-8
    //  form: such text is refused (DECISIONS.md D3), and two names that would meet in U+FFFD never do.
    // -------------------------------------------------------------------------------------------------------------

    /// The index of the first unpaired surrogate in `text`, if it holds one.
    let private unpaired (text: string) : int option =
        let mutable i = 0
        let mutable found = None

        while found.IsNone && i < text.Length do
            if
                Char.IsHighSurrogate text[i]
                && i + 1 < text.Length
                && Char.IsLowSurrogate text[i + 1]
            then
                i <- i + 2
            elif Char.IsSurrogate text[i] then
                found <- Some i
            else
                i <- i + 1

        found

    let private keeps (text: string) : bool = (unpaired text).IsNone

    let private unkept (texts: (string * string) list) : string option =
        texts
        |> List.tryPick (fun (what, text) ->
            unpaired text
            |> Option.map (fun i ->
                sprintf
                    "%s holds an unpaired surrogate at index %d, which a UTF-8 file cannot keep; nothing was written"
                    what
                    i))

    let private rowTexts (rows: Row list) : (string * string) list = [
        for r in rows do
            yield sprintf "row %d's body" r.Seq, r.Body
            yield sprintf "row %d's Prev" r.Seq, r.Prev
            yield sprintf "row %d's Hash" r.Seq, r.Hash
    ]

    // -------------------------------------------------------------------------------------------------------------
    //  Reading a stream's file.
    // -------------------------------------------------------------------------------------------------------------

    /// A file's bytes, read whole while other opens may write or remove it; an absent file is empty.
    let private bytesOf (path: string) : byte[] =
        if not (File.Exists path) then
            [||]
        else
            use stream =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

            let bytes = Array.zeroCreate<byte> (int stream.Length)
            stream.ReadExactly(bytes, 0, bytes.Length)
            bytes

    /// The genesis of a stream's plain first line, or why there is none.
    let private genesisOf (dir: FileDirectory) (name: string) () : Result<string, string> =
        match dir.Settings.Genesis with
        | Some genesis -> Ok(genesis name)
        | None -> Error "a plain first line's Prev is the stream's genesis, and the store is given no genesis"

    /// A stream's file read whole, under its hold.
    let private parsed (dir: FileDirectory) (name: string) : Result<FileForm.Parsed * int64, string> =
        let path = pathOf dir DataExtension name

        try
            let bytes = bytesOf path

            FileForm.parse path (genesisOf dir name) false bytes bytes.Length
            |> Result.map (fun p -> p, bytes.LongLength)
        with ex ->
            Error(sprintf "the stream file %s could not be read: %s" path ex.Message)

    /// What is known of a stream's file, read again unless the hold already knows it and the file's length agrees.
    let private known (dir: FileDirectory) (name: string) (holding: Holding) : Result<Known, string> =
        let length =
            try
                let info = FileInfo(pathOf dir DataExtension name)
                if info.Exists then info.Length else 0L
            with _ ->
                -1L

        match holding.Known with
        | Some k when k.Length = length -> Ok k
        | _ ->
            holding.Known <- None

            parsed dir name
            |> Result.map (fun (p, length) ->
                let k = {
                    Head =
                        p.Rows
                        |> List.tryLast
                        |> Option.map Head.ofRow
                        |> Option.defaultValue Head.empty
                    Whole = p.Whole
                    Length = length
                }

                holding.Known <- Some k
                k)

    // -------------------------------------------------------------------------------------------------------------
    //  The hold. Every act on a stream takes it, and runs under it.
    // -------------------------------------------------------------------------------------------------------------

    /// `act` under this process's hold on the stream, one at a time with every other act on it in the process. A hold
    /// given up while `act` waited is taken afresh; a hold that no longer guards its stream (its directory removed or
    /// moved under it) is given up and the act refused, so nothing is ever written under it.
    let private holding (dir: FileDirectory) (name: string) (act: Holding -> 'a) : Result<'a, HoldRefusal> =
        let lockPath = Path.GetFullPath(pathOf dir LockExtension name)

        let rec attempt () =
            match dir.Holds.Take(name, dir.Directory, lockPath) with
            | Error refusal -> Error refusal
            | Ok held ->
                let run () =
                    if not (dir.Holds.Live held) then
                        None
                    elif not (Locks.intact held) then
                        dir.Holds.GiveUp held

                        Some(
                            Error(
                                HoldRefusal.Unavailable(
                                    sprintf
                                        "the hold on the stream '%s' was lost: its lock file %s was removed or moved under it; the hold is given up"
                                        name
                                        lockPath
                                )
                            )
                        )
                    else
                        Some(Ok(act held))

                match (if dir.Serialise then lock held run else run ()) with
                | Some result -> result
                | None -> attempt ()

        attempt ()

    let private refusalOf (refusal: HoldRefusal) : AppendRefusal =
        match refusal with
        | HoldRefusal.Elsewhere detail -> AppendRefusal.Held detail
        | HoldRefusal.Unavailable reason -> AppendRefusal.Unavailable reason

    let private errorOf (refusal: HoldRefusal) : string =
        match refusal with
        | HoldRefusal.Elsewhere detail -> detail
        | HoldRefusal.Unavailable reason -> reason

    // -------------------------------------------------------------------------------------------------------------
    //  Writing.
    // -------------------------------------------------------------------------------------------------------------

    /// Write a stream's name file, flushed, unless it already holds the name.
    let private named (dir: FileDirectory) (name: string) : Result<unit, string> =
        let path = pathOf dir NameExtension name
        let bytes = FileForm.utf8.GetBytes name

        try
            if File.Exists path && File.ReadAllBytes path = bytes then
                Ok()
            else
                use stream = dir.Faults.Open path FileMode.Create
                dir.Faults.Write stream bytes
                dir.Faults.Flush stream
                Ok()
        with ex ->
            Error(sprintf "the name file %s could not be written: %s" path ex.Message)

    /// Write `bytes` after the stream's whole lines, in one write and one flush: the torn tail cut off first, and the
    /// name file written first on a stream's first rows. A write or flush that fails is cut back to what was there and
    /// the cut flushed: then nothing was written (`Unavailable`); a cut that fails too leaves the store unable to say
    /// (`Indeterminate`).
    let private write (dir: FileDirectory) (name: string) (k: Known) (bytes: byte[]) : Result<unit, AppendRefusal> =
        let path = pathOf dir DataExtension name

        let unavailable (why: string) =
            Error(AppendRefusal.Unavailable(why + "; nothing was written"))

        let first = if k.Whole = 0L then named dir name else Ok()

        match first with
        | Error why -> unavailable why
        | Ok() ->
            match
                (try
                    Ok(dir.Faults.Open path FileMode.OpenOrCreate)
                 with ex ->
                     Error ex.Message)
            with
            | Error why -> unavailable (sprintf "the stream file %s could not be opened: %s" path why)
            | Ok stream ->
                try
                    let trimmed =
                        try
                            if stream.Length > k.Whole then
                                dir.Faults.Cut stream k.Whole

                            Ok()
                        with ex ->
                            Error ex.Message

                    match trimmed with
                    | Error why -> unavailable (sprintf "the torn tail of %s could not be cut off: %s" path why)
                    | Ok() ->
                        try
                            stream.Seek(k.Whole, SeekOrigin.Begin) |> ignore
                            dir.Faults.Write stream bytes
                            dir.Faults.Flush stream
                            Ok()
                        with ex ->
                            match
                                (try
                                    dir.Faults.Cut stream k.Whole
                                    Ok()
                                 with cut ->
                                     Error cut.Message)
                            with
                            | Ok() ->
                                unavailable (sprintf "the write to %s failed (%s) and was cut back" path ex.Message)
                            | Error cut ->
                                Error(
                                    AppendRefusal.Indeterminate(
                                        sprintf
                                            "the write to %s failed (%s), and cutting it back failed too (%s): the rows may have landed"
                                            path
                                            ex.Message
                                            cut
                                    )
                                )
                finally
                    try
                        stream.Dispose()
                    with _ ->
                        ()

    /// The first row not at the next place from `expected`, as the place it should have and the place it names.
    let private misplaced (expected: Head) (rows: Row list) : (int * int) option =
        rows
        |> List.mapi (fun i (r: Row) -> expected.Seq + 1 + i, r.Seq)
        |> List.tryFind (fun (want, got) -> want <> got)

    let private appendHeld
        (dir: FileDirectory)
        (name: string)
        (expected: Head)
        (rows: Row list)
        (held: Holding)
        : Result<Head, AppendRefusal> =
        match known dir name held with
        | Error damage -> Error(AppendRefusal.Unavailable damage)
        | Ok k when k.Head <> expected -> Error(AppendRefusal.Stale(expected, k.Head))
        | Ok k ->
            match misplaced expected rows with
            | Some(want, got) -> Error(AppendRefusal.Misplaced(want, got))
            | None when List.isEmpty rows -> Ok expected
            | None ->
                dir.Faults.Compared()

                match
                    (try
                        Ok(FileForm.render (dir.Settings.Genesis |> Option.map (fun g -> g name)) expected rows)
                     with ex ->
                         Error ex.Message)
                with
                | Error why -> Error(AppendRefusal.Unavailable(sprintf "the rows could not be laid out: %s" why))
                | Ok bytes ->
                    // Forgotten until the write is known to have landed, so a failed write leaves nothing known.
                    held.Known <- None

                    write dir name k bytes
                    |> Result.map (fun () ->
                        let head = Head.ofRow (List.last rows)
                        let length = k.Whole + bytes.LongLength

                        held.Known <-
                            Some {
                                Head = head
                                Whole = length
                                Length = length
                            }

                        head)

    // -------------------------------------------------------------------------------------------------------------
    //  The acts.
    // -------------------------------------------------------------------------------------------------------------

    let private append (dir: FileDirectory) (name: string) (expected: Head) (rows: Row list) =
        match unkept (("the stream's name", name) :: rowTexts rows) with
        | Some why -> Error(AppendRefusal.Unkeepable why)
        | None ->
            match holding dir name (appendHeld dir name expected rows) with
            | Ok result -> result
            | Error refusal -> Error(refusalOf refusal)

    let private read (dir: FileDirectory) (name: string) (from: int) (upTo: int) =
        if not (keeps name) then
            Ok []
        else
            holding dir name (fun held ->
                held.Known <- None

                parsed dir name
                |> Result.map (fun (p, length) ->
                    held.Known <-
                        Some {
                            Head =
                                p.Rows
                                |> List.tryLast
                                |> Option.map Head.ofRow
                                |> Option.defaultValue Head.empty
                            Whole = p.Whole
                            Length = length
                        }

                    p.Rows |> List.filter (fun r -> r.Seq >= from && r.Seq <= upTo)))
            |> Result.mapError errorOf
            |> Result.bind id

    let private head (dir: FileDirectory) (name: string) =
        if not (keeps name) then
            Ok Head.empty
        else
            holding dir name (fun held -> known dir name held |> Result.map _.Head)
            |> Result.mapError errorOf
            |> Result.bind id

    /// The first row of a stream's file, read no further than it: `None` when the file holds no whole row.
    let private firstRow (path: string) : Result<Row option, string> =
        let reading (stream: FileStream) =
            let rec more (size: int64) =
                let bytes = Array.zeroCreate<byte> (int (min size stream.Length))
                stream.Seek(0L, SeekOrigin.Begin) |> ignore
                stream.ReadExactly(bytes, 0, bytes.Length)

                match FileForm.parse path (fun () -> Ok "") true bytes bytes.Length with
                | Error why -> Error why
                | Ok p when not p.Rows.IsEmpty -> Ok(Some p.Rows.Head)
                | Ok _ when bytes.LongLength >= stream.Length -> Ok None
                | Ok _ -> more (size * 4L)

            more 65536L

        match
            (try
                Some(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete))
             with :? FileNotFoundException ->
                 None)
        with
        | None -> Ok None // retired between the listing and this read
        | Some stream ->
            use stream = stream
            reading stream

    /// The name of the stream whose file is `path`, with stem `stem`, from its name file or from its first row.
    let private nameOfFile (dir: FileDirectory) (path: string) (stem: string) (first: Row) : Result<string, string> =
        let nameFile = Path.Combine(dir.Directory, stem + NameExtension)

        let found =
            if File.Exists nameFile then
                try
                    Ok(Some(FileForm.utf8.GetString(File.ReadAllBytes nameFile)))
                with ex ->
                    Error(sprintf "the name file %s could not be read as UTF-8: %s" nameFile ex.Message)
            else
                match dir.Settings.NameOf with
                | Some nameOf -> Ok(nameOf first.Body)
                | None -> Ok None

        match found with
        | Error why -> Error why
        | Ok None ->
            Error(
                sprintf
                    "the stream file %s has no name file beside it, and the store's settings name no stream from its first row"
                    path
            )
        | Ok(Some name) when stemOf name <> stem ->
            Error(sprintf "the stream file %s is not the file of the name '%s', which its name says it is" path name)
        | Ok(Some name) -> Ok name

    let private names (dir: FileDirectory) () : Result<string list, string> =
        try
            if not (Directory.Exists dir.Directory) then
                Ok []
            else
                Directory.GetFiles(dir.Directory, "*" + DataExtension)
                |> Array.filter (fun path -> Path.GetExtension path = DataExtension)
                |> Array.sort
                |> Array.fold
                    (fun (acc: Result<string list, string>) path ->
                        acc
                        |> Result.bind (fun found ->
                            let stem = Path.GetFileNameWithoutExtension path

                            if not (FileForm.isHex64 stem) then
                                Error(sprintf "the file %s is not named by the digest of a stream's name" path)
                            else
                                match firstRow path with
                                | Error why -> Error why
                                | Ok None -> Ok found
                                | Ok(Some first) -> nameOfFile dir path stem first |> Result.map (fun n -> n :: found)))
                    (Ok [])
                |> Result.map (List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
        with ex ->
            Error(sprintf "the directory %s could not be read: %s" dir.Directory ex.Message)

    let private release (dir: FileDirectory) (name: string) =
        if keeps name then
            match dir.Holds.Find(Path.GetFullPath(pathOf dir LockExtension name)) with
            | Some held -> lock held (fun () -> dir.Holds.GiveUp held)
            | None -> ()

        Ok()

    let private retire (dir: FileDirectory) (name: string) =
        let lockPath = Path.GetFullPath(pathOf dir LockExtension name)

        if not (keeps name) then
            Ok()
        elif not (Directory.Exists dir.Directory) then
            // Nothing to retire, and no hold to take: taking one would make the directory again. A hold this process
            // had on the stream guards nothing now, and is given up.
            match dir.Holds.Find lockPath with
            | Some held -> lock held (fun () -> dir.Holds.GiveUp held)
            | None -> ()

            Ok()
        else
            holding dir name (fun held ->
                let data = pathOf dir DataExtension name

                let removed =
                    try
                        File.Delete data
                        Ok()
                    with ex ->
                        Error(
                            sprintf "the stream file %s could not be removed: %s; nothing was removed" data ex.Message
                        )

                // The rows first and the name last: a name left without rows is no stream.
                if Result.isOk removed then
                    try
                        File.Delete(pathOf dir NameExtension name)
                    with _ ->
                        ()

                dir.Holds.GiveUp held
                removed)
            |> Result.mapError errorOf
            |> Result.bind id

    /// A reply that does `work` when it is asked for and answers after it, outside every lock.
    let private answering (work: unit -> 'a) : Reply<'a> =
        fun answer ->
            let result = work ()
            answer result

    let private storeOf (dir: FileDirectory) : StreamStore =
        StreamStore.create {
            Append = fun stream expected rows -> answering (fun () -> append dir stream expected rows)
            Read = fun stream from upTo -> answering (fun () -> read dir stream from upTo)
            Head = fun stream -> answering (fun () -> head dir stream)
            Names = fun () -> answering (names dir)
            Durability = Durability.SurvivesRestart
        }
        |> StreamStore.withHold {
            Release = fun stream -> answering (fun () -> release dir stream)
        }
        |> StreamStore.withRetire {
            Retire = fun stream -> answering (fun () -> retire dir stream)
        }

    /// `createWith`, with the process its holds are taken for and the faults its writes meet: the process's own table
    /// and `FileFaults.none` but in the suite.
    let internal openWith
        (holds: HoldTable)
        (faults: FileFaults)
        (serialise: bool)
        (settings: FileSettings)
        (directory: string)
        : StreamStore =
        storeOf {
            Directory = Path.GetFullPath directory
            Settings = settings
            Holds = holds
            Faults = faults
            Serialise = serialise
        }

    /// The streams of `directory`, a file each, with `settings`. Nothing is read or written until an act asks: the
    /// first act on a stream makes the directory if it is absent and takes this process's hold on the stream.
    let createWith (settings: FileSettings) (directory: string) : StreamStore =
        openWith HoldTable.Process FileFaults.none true settings directory

    /// The streams of `directory`, with `FileSettings.standard`.
    let create (directory: string) : StreamStore =
        createWith FileSettings.standard directory
