// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.StreamStore

open System
open Microsoft.Data.Sqlite

/// Why a database was not opened as a store (DECISIONS.md D12). A refused database is left as it was found: nothing is
/// written to it.
[<RequireQualifiedAccess>]
type SqliteRefusal =
    /// The database holds layout 1: the UI host's SQLite sink's tables (`op_stream` and no `stream_meta`). This store
    /// neither reads nor migrates them; migrate the database to layout 2 first, by the act made for it.
    | LayoutOne
    /// The database's `stream_meta` table names a layout this version does not read, as found there.
    | Layout of layout: string
    /// The database is not a file: one in memory, however the connection string spells it (`:memory:`, a `file:` URI
    /// with `:memory:` or `mode=memory`, `Mode=Memory`), or a temporary one with no name. SQLite reports no file for
    /// it, and it would not outlive its connections. `MemoryStore` is the store for a database that is not a file.
    | Transient
    /// The database could not be opened or read: `reason` says why.
    | Unavailable of reason: string

/// Where a write can be made to fail, for the suite only (DECISIONS.md D12): just before its commit is asked for, at
/// the commit, and once the commit has returned. Internal: no caller of the store reaches it.
type internal WriteFaults = {
    BeforeCommit: unit -> unit
    Commit: SqliteTransaction -> unit
    AfterCommit: unit -> unit
}

[<RequireQualifiedAccess>]
module internal WriteFaults =

    /// No fault: the commit is the transaction's own.
    let none: WriteFaults = {
        BeforeCommit = ignore
        Commit = fun tx -> tx.Commit()
        AfterCommit = ignore
    }

/// The connection string a store opens, the settings it opens it with, and the faults its writes meet.
type internal SqliteDatabase = {
    Settings: SqliteSettings
    ConnectionString: string
    Faults: WriteFaults
}

/// How a failed write is answered: `Unavailable` when nothing can have been committed, `Indeterminate` once the write
/// had been asked to commit and its outcome is unknown.
type internal WriteFailures<'e> = {
    Unavailable: string -> 'e
    Indeterminate: string -> 'e
}

/// SQLITE_BUSY from COMMIT itself, with the transaction confirmed still open and then rolled back: nothing was written.
exception internal CommitRolledBack of SqliteException

/// The SQLite store (DECISIONS.md D12): every stream in one database file, under layout 2. It claims keyed append,
/// checkpoints with compaction, the feed and retire, claims no hold, and declares `SurvivesRestart`. Each act opens a
/// connection of its own and closes it before it answers, and each write is one immediate transaction, so acts from
/// several threads or several processes on one file are each one step; the caller's callback runs after the
/// connection is closed, outside any transaction or lock.
[<RequireQualifiedAccess>]
module SqliteStore =

    /// The layout this store writes and reads, as its `stream_meta` table names it.
    let layout = 2

    let private schema =
        """CREATE TABLE stream_meta (
    name  TEXT NOT NULL PRIMARY KEY,
    value TEXT NOT NULL
) STRICT;
CREATE TABLE stream_heads (
    stream TEXT    NOT NULL PRIMARY KEY,
    seq    INTEGER NOT NULL,
    hash   TEXT    NOT NULL
) STRICT;
CREATE TABLE stream_rows (
    position INTEGER PRIMARY KEY AUTOINCREMENT,
    stream   TEXT    NOT NULL,
    seq      INTEGER NOT NULL,
    prev     TEXT    NOT NULL,
    hash     TEXT    NOT NULL,
    body     TEXT    NOT NULL,
    UNIQUE (stream, seq)
) STRICT;
CREATE TABLE stream_keys (
    stream TEXT    NOT NULL,
    key    TEXT    NOT NULL,
    seq    INTEGER NOT NULL,
    hash   TEXT    NOT NULL,
    PRIMARY KEY (stream, key)
) STRICT;
CREATE TABLE stream_checkpoints (
    stream TEXT    NOT NULL,
    seq    INTEGER NOT NULL,
    hash   TEXT    NOT NULL,
    body   TEXT    NOT NULL,
    PRIMARY KEY (stream, seq)
) STRICT;
INSERT INTO stream_meta (name, value) VALUES ('layout', $layout);"""

    // -------------------------------------------------------------------------------------------------------------
    //  Text SQLite keeps (D3, D12). SQLite keeps text as UTF-8, and an unpaired surrogate has no UTF-8 form: bound as
    //  text it comes back as U+FFFD. Such text is refused, never stored changed.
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

    /// Whether SQLite keeps `text` exactly.
    let private keeps (text: string) : bool = (unpaired text).IsNone

    /// What, of the named texts, SQLite would not keep exactly: the first, said in a sentence.
    let private unkept (texts: (string * string) list) : string option =
        texts
        |> List.tryPick (fun (what, text) ->
            unpaired text
            |> Option.map (fun i ->
                sprintf
                    "%s holds an unpaired surrogate at index %d, which SQLite's UTF-8 text cannot keep; nothing was written"
                    what
                    i))

    let private rowTexts (rows: Row list) : (string * string) list = [
        for r in rows do
            yield sprintf "row %d's body" r.Seq, r.Body
            yield sprintf "row %d's Prev" r.Seq, r.Prev
            yield sprintf "row %d's Hash" r.Seq, r.Hash
    ]

    // -------------------------------------------------------------------------------------------------------------
    //  Statements. Every value is bound as a parameter.
    // -------------------------------------------------------------------------------------------------------------

    let private command
        (connection: SqliteConnection)
        (tx: SqliteTransaction option)
        (sql: string)
        (parameters: (string * obj) list)
        : SqliteCommand =
        let command = connection.CreateCommand()
        command.CommandText <- sql
        tx |> Option.iter (fun t -> command.Transaction <- t)

        for (name, value) in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command

    let private execute connection tx sql parameters : int =
        use c = command connection tx sql parameters
        c.ExecuteNonQuery()

    /// Every record a query answers, each read by `read`.
    let private query connection tx sql parameters (read: SqliteDataReader -> 'a) : 'a list =
        use c = command connection tx sql parameters
        use reader = c.ExecuteReader()

        [
            while reader.Read() do
                yield read reader
        ]

    let private headOn (connection: SqliteConnection) (tx: SqliteTransaction option) (stream: string) : Head =
        query
            connection
            tx
            "SELECT seq, hash FROM stream_heads WHERE stream = $stream;"
            [ "$stream", box stream ]
            (fun r -> {
                Seq = r.GetInt32 0
                Hash = r.GetString 1
            })
        |> List.tryHead
        |> Option.defaultValue Head.empty

    let private rowOf (r: SqliteDataReader) (first: int) : Row = {
        Seq = r.GetInt32 first
        Prev = r.GetString(first + 1)
        Hash = r.GetString(first + 2)
        Body = r.GetString(first + 3)
    }

    let private checkpointOf (r: SqliteDataReader) : Checkpoint = {
        Seq = r.GetInt32 0
        Hash = r.GetString 1
        Body = r.GetString 2
    }

    /// The layout the database holds: `Some layout` under ours, `None` for a database with none of the store's tables
    /// and none of layout 1's, or the refusal another layout earns. Reads only.
    let private layoutOn
        (connection: SqliteConnection)
        (tx: SqliteTransaction option)
        : Result<int option, SqliteRefusal> =
        let tables =
            query
                connection
                tx
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('stream_meta', 'op_stream');"
                []
                (fun r -> r.GetString 0)

        if List.contains "stream_meta" tables then
            match
                query connection tx "SELECT value FROM stream_meta WHERE name = 'layout';" [] (fun r -> r.GetString 0)
            with
            | [ found ] when found = string layout -> Ok(Some layout)
            | [ found ] -> Error(SqliteRefusal.Layout found)
            | _ -> Error(SqliteRefusal.Layout "none: stream_meta names no layout")
        elif List.contains "op_stream" tables then
            Error SqliteRefusal.LayoutOne
        else
            Ok None

    // -------------------------------------------------------------------------------------------------------------
    //  Acts. A write is one immediate transaction on a connection of its own; a read is one statement, which SQLite
    //  answers from one snapshot. Both close their connection before they return, and the act's reply calls the
    //  caller's callback after that.
    // -------------------------------------------------------------------------------------------------------------

    let private connect (db: SqliteDatabase) : SqliteConnection =
        SqliteConnections.openConnection db.Settings db.ConnectionString

    let private busy (db: SqliteDatabase) : string =
        sprintf
            "the database was busy: another connection held its write lock past the busy timeout of %g ms"
            db.Settings.BusyTimeout.TotalMilliseconds

    /// The failures of an append, as `AppendRefusal`s.
    let private refusals: WriteFailures<AppendRefusal> = {
        Unavailable = AppendRefusal.Unavailable
        Indeterminate = AppendRefusal.Indeterminate
    }

    /// The failures of a save, compaction or retire, as the error text they answer, which says which kind it is.
    let private errors: WriteFailures<string> = { Unavailable = id; Indeterminate = id }

    /// Whether the connection has a transaction open: SQLite leaves autocommit off for as long as one is.
    let private inTransaction (connection: SqliteConnection) : bool =
        SQLitePCL.raw.sqlite3_get_autocommit connection.Handle = 0

    /// Ask for the commit. SQLite answers SQLITE_BUSY from COMMIT itself when it cannot take the lock a commit needs,
    /// and leaves the transaction open, nothing written (measured in the suite): that one case is confirmed on the
    /// connection, rolled back, and answered as nothing written. Any other failure leaves the outcome unknown.
    let private commit (db: SqliteDatabase) (connection: SqliteConnection) (tx: SqliteTransaction) =
        try
            db.Faults.Commit tx
        with :? SqliteException as ex when ex.SqliteErrorCode = 5 && inTransaction connection ->
            tx.Rollback()
            raise (CommitRolledBack ex)

    /// One write: an immediate transaction, committed when `act` answers `Ok` and rolled back otherwise. `BEGIN
    /// IMMEDIATE` takes the write lock before the first read, so what `act` compares is what it writes over: one
    /// writer at a time, waiting up to the busy timeout for the lock. A failure before the commit is asked for, the
    /// wait for the lock running out included, answers `Unavailable` of a reason, with nothing written. A failure once
    /// the commit has been asked for answers `Indeterminate`: the transaction may be durable or lost (D4, D12), unless
    /// it is SQLITE_BUSY from COMMIT on a transaction confirmed still open, which is rolled back and is `Unavailable`.
    /// Once the commit has returned, the write landed: a failure closing the connection after it changes nothing.
    let private write
        (db: SqliteDatabase)
        (failures: WriteFailures<'e>)
        (act: SqliteConnection -> SqliteTransaction -> Result<'a, 'e>)
        : Result<'a, 'e> =
        let mutable answer: Result<'a, 'e> option = None
        let mutable committing = false

        let failure =
            try
                use connection = connect db
                use tx = connection.BeginTransaction(deferred = false)

                match act connection tx with
                | Error e ->
                    answer <- Some(Error e)
                    tx.Rollback()
                | Ok value ->
                    db.Faults.BeforeCommit()
                    committing <- true
                    commit db connection tx
                    answer <- Some(Ok value)
                    db.Faults.AfterCommit()

                None
            with ex ->
                Some ex

        match answer, failure with
        // The act refused, and nothing was committed; or the commit returned, and the write landed. What failed after
        // either (a rollback, closing the connection) changes neither.
        | Some answered, _ -> answered
        | None, Some(CommitRolledBack ex) ->
            Error(
                failures.Unavailable(
                    sprintf
                        "the database was busy at the commit (%s); the transaction was rolled back, and nothing was written"
                        ex.Message
                )
            )
        | None, Some ex when committing ->
            Error(
                failures.Indeterminate(
                    sprintf
                        "the commit failed (%s); the store cannot say whether the write landed: read the stream to find out"
                        ex.Message
                )
            )
        | None, Some(:? SqliteException as ex) when SqliteConnections.isContention ex ->
            Error(failures.Unavailable(busy db + "; nothing was written"))
        | None, Some ex ->
            Error(failures.Unavailable(sprintf "the database could not be written: %s; nothing was written" ex.Message))
        | None, None -> Error(failures.Indeterminate "the write answered nothing; read the stream to find out")

    /// One read, on a connection of its own.
    let private reading (db: SqliteDatabase) (act: SqliteConnection -> 'a) : Result<'a, string> =
        try
            use connection = connect db
            Ok(act connection)
        with
        | :? SqliteException as ex when SqliteConnections.isContention ex -> Error(busy db)
        | ex -> Error(sprintf "the database could not be read: %s" ex.Message)

    /// A reply that does `work` when it is asked for and answers after it: `work` has closed its connection by then.
    let private answering (work: unit -> 'a) : Reply<'a> =
        fun answer ->
            let result = work ()
            answer result

    /// The first row not at the next place from `expected`, as the place it should have and the place it names.
    let private misplaced (expected: Head) (rows: Row list) : (int * int) option =
        rows
        |> List.mapi (fun i (r: Row) -> expected.Seq + 1 + i, r.Seq)
        |> List.tryFind (fun (want, got) -> want <> got)

    /// The append, on the write transaction: the head compared, the places checked, every row inserted and the head
    /// moved, or nothing.
    let private appendOn
        (connection: SqliteConnection)
        (tx: SqliteTransaction)
        (stream: string)
        (expected: Head)
        (rows: Row list)
        : Result<Head, AppendRefusal> =
        let head = headOn connection (Some tx) stream

        if head <> expected then
            Error(AppendRefusal.Stale(expected, head))
        else
            match misplaced expected rows with
            | Some(want, got) -> Error(AppendRefusal.Misplaced(want, got))
            | None when List.isEmpty rows -> Ok expected
            | None ->
                use insert =
                    command
                        connection
                        (Some tx)
                        "INSERT INTO stream_rows (stream, seq, prev, hash, body) VALUES ($stream, $seq, $prev, $hash, $body);"
                        []

                let p (name: string) (kind: SqliteType) = insert.Parameters.Add(name, kind)
                (p "$stream" SqliteType.Text).Value <- stream

                let seq, prev, hash, body =
                    p "$seq" SqliteType.Integer,
                    p "$prev" SqliteType.Text,
                    p "$hash" SqliteType.Text,
                    p "$body" SqliteType.Text

                for r in rows do
                    seq.Value <- r.Seq
                    prev.Value <- r.Prev
                    hash.Value <- r.Hash
                    body.Value <- r.Body
                    insert.ExecuteNonQuery() |> ignore

                let next = Head.ofRow (List.last rows)

                execute
                    connection
                    (Some tx)
                    "INSERT INTO stream_heads (stream, seq, hash) VALUES ($stream, $seq, $hash) ON CONFLICT (stream) DO UPDATE SET seq = excluded.seq, hash = excluded.hash;"
                    [ "$stream", box stream; "$seq", box next.Seq; "$hash", box next.Hash ]
                |> ignore

                Ok next

    let private append (db: SqliteDatabase) (stream: string) (expected: Head) (rows: Row list) =
        match unkept (("the stream's name", stream) :: rowTexts rows) with
        | Some why -> Error(AppendRefusal.Unkeepable why)
        | None -> write db refusals (fun c tx -> appendOn c tx stream expected rows)

    let private appendKeyed (db: SqliteDatabase) (stream: string) (key: string) (expected: Head) (rows: Row list) =
        match unkept (("the stream's name", stream) :: ("the key", key) :: rowTexts rows) with
        | Some why -> Error(AppendRefusal.Unkeepable why)
        | None ->
            write db refusals (fun c tx ->
                let first =
                    query
                        c
                        (Some tx)
                        "SELECT seq, hash FROM stream_keys WHERE stream = $stream AND key = $key;"
                        [ "$stream", box stream; "$key", box key ]
                        (fun r -> {
                            Seq = r.GetInt32 0
                            Hash = r.GetString 1
                        })

                match first with
                | receipt :: _ -> Ok(KeyedOutcome.Duplicate receipt)
                | [] ->
                    appendOn c tx stream expected rows
                    |> Result.map (fun receipt ->
                        // No rows landed, so there is nothing for the key to name: it stays fresh (D10).
                        if not (List.isEmpty rows) then
                            execute
                                c
                                (Some tx)
                                "INSERT INTO stream_keys (stream, key, seq, hash) VALUES ($stream, $key, $seq, $hash);"
                                [
                                    "$stream", box stream
                                    "$key", box key
                                    "$seq", box receipt.Seq
                                    "$hash", box receipt.Hash
                                ]
                            |> ignore

                        KeyedOutcome.Appended receipt))

    let private read (db: SqliteDatabase) (stream: string) (from: int) (upTo: int) =
        if not (keeps stream) then
            Ok []
        else
            reading db (fun c ->
                query
                    c
                    None
                    "SELECT seq, prev, hash, body FROM stream_rows WHERE stream = $stream AND seq BETWEEN $from AND $to ORDER BY seq;"
                    [ "$stream", box stream; "$from", box from; "$to", box upTo ]
                    (fun r -> rowOf r 0))

    let private head (db: SqliteDatabase) (stream: string) =
        if not (keeps stream) then
            Ok Head.empty
        else
            reading db (fun c -> headOn c None stream)

    let private names (db: SqliteDatabase) () =
        reading db (fun c ->
            query c None "SELECT stream FROM stream_heads;" [] (fun r -> r.GetString 0)
            |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))

    let private save (db: SqliteDatabase) (stream: string) (checkpoint: Checkpoint) =
        match
            unkept [
                "the stream's name", stream
                "the checkpoint's hash", checkpoint.Hash
                "the checkpoint's body", checkpoint.Body
            ]
        with
        | Some why -> Error why
        | None ->
            write db errors (fun c tx ->
                let head = headOn c (Some tx) stream

                let taken () =
                    query
                        c
                        (Some tx)
                        "SELECT 1 FROM stream_checkpoints WHERE stream = $stream AND seq = $seq;"
                        [ "$stream", box stream; "$seq", box checkpoint.Seq ]
                        ignore
                    |> List.isEmpty
                    |> not

                if head = Head.empty then
                    Error "the stream has never been appended: there is nothing for a checkpoint to stand for"
                elif checkpoint.Seq < 0 || checkpoint.Seq > head.Seq then
                    Error(
                        sprintf
                            "a checkpoint at %d lies outside the stream, whose head is at %d"
                            checkpoint.Seq
                            head.Seq
                    )
                elif taken () then
                    Error(sprintf "the stream already holds a checkpoint at %d" checkpoint.Seq)
                else
                    execute
                        c
                        (Some tx)
                        "INSERT INTO stream_checkpoints (stream, seq, hash, body) VALUES ($stream, $seq, $hash, $body);"
                        [
                            "$stream", box stream
                            "$seq", box checkpoint.Seq
                            "$hash", box checkpoint.Hash
                            "$body", box checkpoint.Body
                        ]
                    |> ignore

                    Ok())

    let private latest (db: SqliteDatabase) (stream: string) (upTo: int) =
        if not (keeps stream) then
            Ok None
        else
            reading db (fun c ->
                query
                    c
                    None
                    "SELECT seq, hash, body FROM stream_checkpoints WHERE stream = $stream AND seq <= $upTo ORDER BY seq DESC LIMIT 1;"
                    [ "$stream", box stream; "$upTo", box upTo ]
                    checkpointOf
                |> List.tryHead)

    let private checkpoints (db: SqliteDatabase) (stream: string) =
        if not (keeps stream) then
            Ok []
        else
            reading db (fun c ->
                query
                    c
                    None
                    "SELECT seq, hash, body FROM stream_checkpoints WHERE stream = $stream ORDER BY seq;"
                    [ "$stream", box stream ]
                    checkpointOf)

    let private compact (db: SqliteDatabase) (stream: string) (through: int) =
        let none = sprintf "the stream holds no checkpoint at %d to compact through" through

        if not (keeps stream) then
            Error none
        else
            write db errors (fun c tx ->
                let parameters = [ "$stream", box stream; "$through", box through ]

                let held =
                    query
                        c
                        (Some tx)
                        "SELECT 1 FROM stream_checkpoints WHERE stream = $stream AND seq = $through;"
                        parameters
                        ignore

                if List.isEmpty held then
                    Error none
                else
                    let rows =
                        execute
                            c
                            (Some tx)
                            "DELETE FROM stream_rows WHERE stream = $stream AND seq <= $through;"
                            parameters

                    let checkpoints =
                        execute
                            c
                            (Some tx)
                            "DELETE FROM stream_checkpoints WHERE stream = $stream AND seq < $through;"
                            parameters

                    Ok {
                        Rows = rows
                        Checkpoints = checkpoints
                    })

    let private feed (db: SqliteDatabase) (after: int64) (count: int) =
        if count <= 0 then
            Ok []
        else
            reading db (fun c ->
                query
                    c
                    None
                    "SELECT position, stream, seq, prev, hash, body FROM stream_rows WHERE position > $after ORDER BY position LIMIT $count;"
                    [ "$after", box after; "$count", box count ]
                    (fun r -> {
                        Position = r.GetInt64 0
                        Stream = r.GetString 1
                        Row = rowOf r 2
                    }))

    let private retire (db: SqliteDatabase) (stream: string) =
        if not (keeps stream) then
            Ok()
        else
            write db errors (fun c tx ->
                execute c (Some tx) """DELETE FROM stream_rows WHERE stream = $stream;
DELETE FROM stream_keys WHERE stream = $stream;
DELETE FROM stream_checkpoints WHERE stream = $stream;
DELETE FROM stream_heads WHERE stream = $stream;""" [ "$stream", box stream ]
                |> ignore

                Ok())

    let private storeOf (db: SqliteDatabase) : StreamStore =
        StreamStore.create {
            Append = fun stream expected rows -> answering (fun () -> append db stream expected rows)
            Read = fun stream from upTo -> answering (fun () -> read db stream from upTo)
            Head = fun stream -> answering (fun () -> head db stream)
            Names = fun () -> answering (names db)
            Durability = Durability.SurvivesRestart
        }
        |> StreamStore.withKeyed {
            Append = fun stream key expected rows -> answering (fun () -> appendKeyed db stream key expected rows)
        }
        |> StreamStore.withCheckpoints {
            Save = fun stream checkpoint -> answering (fun () -> save db stream checkpoint)
            Latest = fun stream upTo -> answering (fun () -> latest db stream upTo)
            List = fun stream -> answering (fun () -> checkpoints db stream)
            Compact = fun stream through -> answering (fun () -> compact db stream through)
        }
        |> StreamStore.withFeed {
            Read = fun after count -> answering (fun () -> feed db after count)
        }
        |> StreamStore.withRetire {
            Retire = fun stream -> answering (fun () -> retire db stream)
        }

    /// The file of the connection's main database, as SQLite reports it: empty for one in memory and for a temporary
    /// one, however the connection string spells it (a path, a URI, `:memory:`, a mode or none).
    let private mainFile (connection: SqliteConnection) : string =
        query connection None "PRAGMA database_list;" [] (fun r ->
            r.GetString 1, (if r.IsDBNull 2 then "" else r.GetString 2))
        |> List.tryFind (fun (name, _) -> name = "main")
        |> Option.map snd
        |> Option.defaultValue ""

    /// The refusal of a database whose journal mode, once the write-ahead log was asked for, is not the log: the store
    /// does not open it (D12). Nothing was written: SQLite keeps the mode it had when it cannot change it.
    let internal journalRefusal (mode: string) : SqliteRefusal option =
        if String.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase) then
            None
        else
            Some(
                SqliteRefusal.Unavailable(
                    sprintf
                        "the database did not take the write-ahead log: SQLite kept journal mode %s, and the store opens only a database in the log"
                        mode
                )
            )

    /// `createWith`, with the faults its writes meet: `WriteFaults.none` but in the suite.
    let internal openWith
        (faults: WriteFaults)
        (settings: SqliteSettings)
        (connectionString: string)
        : Result<StreamStore, SqliteRefusal> =
        try
            let db = {
                Settings = settings
                ConnectionString = SqliteConnections.connectionString settings connectionString
                Faults = faults
            }

            use connection = connect db

            // Read first, so a database the store will not open is refused before anything, the journal mode
            // included, is written to it. The connection says whether its database is a file: the string is not
            // parsed, because SQLite reads several spellings of a database in memory.
            if mainFile connection = "" then
                Error SqliteRefusal.Transient
            else
                match layoutOn connection None with
                | Error refusal -> Error refusal
                | Ok _ ->
                    match journalRefusal (SqliteConnections.useWriteAheadLog connection) with
                    | Some refusal -> Error refusal
                    | None ->
                        use tx = connection.BeginTransaction(deferred = false)

                        // Again, under the write lock: another store may have made the tables since the first look.
                        match layoutOn connection (Some tx) with
                        | Error refusal ->
                            tx.Rollback()
                            Error refusal
                        | Ok(Some _) ->
                            tx.Rollback()
                            Ok(storeOf db)
                        | Ok None ->
                            execute connection (Some tx) schema [ "$layout", box (string layout) ] |> ignore
                            tx.Commit()
                            Ok(storeOf db)
        with
        | :? SqliteException as ex when SqliteConnections.isContention ex ->
            Error(SqliteRefusal.Unavailable "the database was busy past the busy timeout while it was opened")
        | ex -> Error(SqliteRefusal.Unavailable ex.Message)

    /// Open the database `connectionString` names as a store, with `settings`. A database with none of the store's
    /// tables gains them, and the layout, in one transaction; one that holds them is opened as it is; one that holds
    /// another layout is refused by name, unwritten (`SqliteRefusal`). A database that is not a file, whatever the
    /// connection string calls it, is refused as `Transient`, and one that cannot take the write-ahead log as
    /// `Unavailable`, both unwritten. Several stores may open one database at once, a new one included, in one process
    /// or several: the tables are made once. The database is put in write-ahead-log mode.
    let createWith (settings: SqliteSettings) (connectionString: string) : Result<StreamStore, SqliteRefusal> =
        openWith WriteFaults.none settings connectionString

    /// Open the database `connectionString` names as a store, with `SqliteSettings.standard`.
    let create (connectionString: string) : Result<StreamStore, SqliteRefusal> =
        createWith SqliteSettings.standard connectionString
