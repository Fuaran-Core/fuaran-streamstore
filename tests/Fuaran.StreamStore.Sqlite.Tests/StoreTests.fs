// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// What the law kit cannot ask of any store, asked of the SQLite one: its layouts, its connections, contention, the
/// feed's positions under two writers and across a reopen, the text SQLite keeps, and where its callbacks run.
module Fuaran.StreamStore.Sqlite.Tests.StoreTests

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Sqlite.Tests.Databases

/// A connection of the test's own to a database, opened as the store opens its own.
let private raw (path: string) : SqliteConnection =
    SqliteConnections.openConnection
        SqliteSettings.standard
        (SqliteConnections.connectionString SqliteSettings.standard (at path))

let private run (connection: SqliteConnection) (sql: string) =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteNonQuery() |> ignore

let private scalar (connection: SqliteConnection) (sql: string) : obj =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar()

/// The bytes of a closed database file, hashed.
let private digest (path: string) : string =
    closeAll ()
    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes path))

/// A database file made by `sql` under the rollback journal, so the whole of it is the one file, and closed.
let private madeBy (sql: string) : string =
    let path = fresh ()

    do
        use connection = new SqliteConnection(at path)
        connection.Open()
        run connection sql

    closeAll ()
    path

/// The UI host's SQLite sink's three tables: layout 1.
let private layoutOne =
    """CREATE TABLE op_stream (stream_id TEXT NOT NULL, sequence INTEGER NOT NULL, previous_hash TEXT NOT NULL,
    hash TEXT NOT NULL, op_json TEXT NOT NULL, prompt_id TEXT NULL, user_id TEXT NOT NULL, timestamp INTEGER NOT NULL,
    result_envelope_json TEXT NOT NULL, PRIMARY KEY (stream_id, sequence));
CREATE TABLE op_checkpoint (stream_id TEXT NOT NULL, sequence INTEGER NOT NULL, previous_chain_head TEXT NOT NULL,
    snapshot_hash TEXT NOT NULL, snapshot_json TEXT NOT NULL, timestamp INTEGER NOT NULL,
    PRIMARY KEY (stream_id, sequence));
CREATE TABLE op_invocation (stream_id TEXT NOT NULL, invocation_key TEXT NOT NULL, sequence INTEGER NOT NULL,
    hash TEXT NOT NULL, PRIMARY KEY (stream_id, invocation_key));
INSERT INTO op_stream VALUES ('s', 0, 'g', 'h', '{}', NULL, 'u', 0, '{}');"""

let private streams (store: StreamStore) = StreamStore.streams store
let private feedOf (store: StreamStore) = (StreamStore.feed store).Value
let private checkpointsOf (store: StreamStore) = (StreamStore.checkpoints store).Value
let private keyedOf (store: StreamStore) = (StreamStore.keyed store).Value

let private unpairedHigh = String [| 'k'; char 0xD800 |]
let private unpairedOther = String [| 'k'; char 0xDBFF |]

let cases: Case list = [
    // ---------------------------------------------------------------------------------------------------------------
    //  Layouts and opening.
    // ---------------------------------------------------------------------------------------------------------------

    case "a new database gains the tables and names layout 2 in its meta table"
    <| fun expect ->
        let path = fresh ()
        let _ = opening path
        use connection = raw path
        equal expect "the layout" (box "2") (scalar connection "SELECT value FROM stream_meta WHERE name = 'layout';")
        equal expect "the layout value" 2 SqliteStore.layout

        for table in [ "stream_heads"; "stream_rows"; "stream_keys"; "stream_checkpoints" ] do
            equal
                expect
                (sprintf "the table %s" table)
                (box 1L)
                (scalar
                    connection
                    (sprintf "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '%s';" table))

    case "a database holding layout 1, the UI host's sink's tables, is refused by name and left unwritten"
    <| fun expect ->
        let path = madeBy layoutOne
        let before = digest path
        let result = SqliteStore.create (at path)

        expect
            (sprintf "the open answered %A" result)
            (match result with
             | Error SqliteRefusal.LayoutOne -> true
             | _ -> false)

        equal expect "the file's bytes" before (digest path)

    case "a database whose meta table names a later layout is refused by name and left unwritten"
    <| fun expect ->
        let path =
            madeBy
                "CREATE TABLE stream_meta (name TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL); INSERT INTO stream_meta VALUES ('layout', '3');"

        let before = digest path
        let result = SqliteStore.create (at path)

        expect
            (sprintf "the open answered %A" result)
            (match result with
             | Error(SqliteRefusal.Layout "3") -> true
             | _ -> false)

        equal expect "the file's bytes" before (digest path)

    case "a database other tables share is opened, and the other tables are left alone"
    <| fun expect ->
        let path =
            madeBy "CREATE TABLE host_own (x TEXT); INSERT INTO host_own VALUES ('kept');"

        let store = opening path

        let h =
            ok "an append" (now ((streams store).Append "a" Head.empty (rows Head.empty "a" 1)))

        equal expect "the head" { Seq = 1; Hash = "a-1" } h
        use connection = raw path
        equal expect "the host's row" (box "kept") (scalar connection "SELECT x FROM host_own;")

    case "a database that is not a file is refused as transient, however the connection string spells it"
    <| fun expect ->
        for connectionString in
            [
                "Data Source=:memory:"
                "Data Source=file::memory:"
                "Data Source=file::memory:?cache=shared"
                "Data Source=file:x?mode=memory&cache=shared"
                "Data Source=file:x?mode=memory;Pooling=False"
                "Data Source=named;Mode=Memory;Cache=Shared"
                "Data Source="
            ] do
            let result = SqliteStore.create connectionString

            expect
                (sprintf "%s answered %A" connectionString result)
                (match result with
                 | Error SqliteRefusal.Transient -> true
                 | _ -> false)

        closeAll ()

    case "a file named by a URI is a file: it opens, and outlives every connection"
    <| fun expect ->
        let path = fresh ()
        let uri = sprintf "Data Source=file:%s" (path.Replace('\\', '/'))
        let store = ok "the open" (SqliteStore.create uri)

        let h =
            ok "an append" (now ((streams store).Append "a" Head.empty (rows Head.empty "a" 2)))

        closeAll ()
        let again = ok "the open again" (SqliteStore.create uri)
        equal expect "the head after every connection closed" (Ok h) (now ((streams again).Head "a"))
        equal expect "the head read through the path" (Ok h) (now ((streams (opening path)).Head "a"))

    case "a database that cannot take the write-ahead log is refused as unavailable, and left as it was"
    <| fun expect ->
        // Measured: on a read-only connection SQLite refuses the change of mode outright; the store answers that.
        let path = madeBy "CREATE TABLE host_own (x TEXT);"
        let before = digest path
        let result = SqliteStore.create (at path + ";Mode=ReadOnly")

        expect
            (sprintf "the read-only open answered %A" result)
            (match result with
             | Error(SqliteRefusal.Unavailable _) -> true
             | _ -> false)

        equal expect "the file's bytes" before (digest path)

        // A database that answers the request for the log with another mode keeps that mode: it is refused by name.
        equal expect "the log taken" None (SqliteStore.journalRefusal "wal")

        for mode in [ "delete"; "truncate"; "persist"; "memory"; "off" ] do
            expect
                (sprintf "journal mode %s" mode)
                (match SqliteStore.journalRefusal mode with
                 | Some(SqliteRefusal.Unavailable reason) -> reason.Contains(sprintf "journal mode %s" mode)
                 | _ -> false)

    case "a file that is not a database is refused as unavailable, and left as it was"
    <| fun expect ->
        let path = fresh ()
        File.WriteAllText(path, String.replicate 200 "not a database ")
        let before = digest path
        let result = SqliteStore.create (at path)

        expect
            (sprintf "the open answered %A" result)
            (match result with
             | Error(SqliteRefusal.Unavailable _) -> true
             | _ -> false)

        equal expect "the file's bytes" before (digest path)

    caseAsync "eight stores opening one new file at the same moment all open it, and the tables are made once"
    <| fun expect -> async {
        let path = fresh ()
        use barrier = new Barrier(8)

        let! results =
            List.init 8 (fun _ ->
                Task.Run(fun () ->
                    barrier.SignalAndWait()
                    SqliteStore.create (at path)))
            |> Task.WhenAll
            |> Async.AwaitTask

        for r in results do
            expect (sprintf "an open answered %A" r) (Result.isOk r)

        use connection = raw path
        equal expect "the meta rows" (box 1L) (scalar connection "SELECT count(*) FROM stream_meta;")

        match results[0], results[7] with
        | Ok first, Ok last ->
            let h =
                ok "an append" (now ((streams first).Append "a" Head.empty (rows Head.empty "a" 2)))

            equal expect "the head read through another store" (Ok h) (now ((streams last).Head "a"))
        | _ -> ()
    }

    case "every connection is in write-ahead-log mode with synchronous FULL and the busy timeout"
    <| fun expect ->
        let path = fresh ()
        let _ = opening path
        use connection = raw path
        equal expect "the journal mode" (box "wal") (scalar connection "PRAGMA journal_mode;")
        equal expect "synchronous (2 is FULL)" (box 2L) (scalar connection "PRAGMA synchronous;")
        equal expect "the busy timeout" (box 5000L) (scalar connection "PRAGMA busy_timeout;")

        let builder =
            SqliteConnectionStringBuilder(
                SqliteConnections.connectionString
                    {
                        BusyTimeout = TimeSpan.FromMilliseconds 1500.0
                    }
                    (at path)
            )

        equal expect "the provider's command timeout, whole seconds rounded up" 2 builder.DefaultTimeout

    // ---------------------------------------------------------------------------------------------------------------
    //  Contention.
    // ---------------------------------------------------------------------------------------------------------------

    case "an append that waits out the busy timeout behind another writer answers Unavailable, and writes nothing"
    <| fun expect ->
        let path = fresh ()
        let timeout = TimeSpan.FromMilliseconds 1000.0
        let store = openWith { BusyTimeout = timeout } path

        let h =
            ok "the first append" (now ((streams store).Append "a" Head.empty (rows Head.empty "a" 1)))

        use holder = raw path
        use tx = holder.BeginTransaction(deferred = false)
        let clock = Stopwatch.StartNew()
        let answer = now ((streams store).Append "a" h (rows h "a" 2))
        clock.Stop()

        expect
            (sprintf "the append answered %A" answer)
            (match answer with
             | Error(AppendRefusal.Unavailable _) -> true
             | _ -> false)

        expect
            (sprintf "it waited %O, at least the busy timeout" clock.Elapsed)
            (clock.Elapsed >= timeout - TimeSpan.FromMilliseconds 50.0)

        expect
            (sprintf "it waited %O, not much past it" clock.Elapsed)
            (clock.Elapsed < timeout + TimeSpan.FromSeconds 4.0)

        let keyed = now ((keyedOf store).Append "a" "k" h (rows h "k" 1))

        expect
            (sprintf "a keyed append answered %A" keyed)
            (match keyed with
             | Error(AppendRefusal.Unavailable _) -> true
             | _ -> false)

        let saved =
            now ((checkpointsOf store).Save "a" { Seq = 1; Hash = "a-1"; Body = "s" })

        expect (sprintf "a checkpoint answered %A" saved) (Result.isError saved)
        tx.Rollback()
        equal expect "the head once the writer let go" (Ok h) (now ((streams store).Head "a"))
        equal expect "the rows" (Ok(rows Head.empty "a" 1)) (now ((streams store).Read "a" 0 100))
        equal expect "the checkpoints" (Ok []) (now ((checkpointsOf store).List "a"))

        equal
            expect
            "the next append"
            (Ok(headAfter h (rows h "a" 2)))
            (now ((streams store).Append "a" h (rows h "a" 2)))

    caseAsync "an append behind a writer that lets go before the busy timeout waits for it and lands"
    <| fun expect -> async {
        let path = fresh ()

        let store =
            openWith
                {
                    BusyTimeout = TimeSpan.FromSeconds 10.0
                }
                path

        let holder = raw path
        let tx = holder.BeginTransaction(deferred = false)

        let release =
            Task.Run(fun () ->
                Thread.Sleep 700
                tx.Rollback()
                tx.Dispose()
                holder.Dispose())

        let clock = Stopwatch.StartNew()
        let answer = now ((streams store).Append "a" Head.empty (rows Head.empty "a" 1))
        clock.Stop()
        do! release |> Async.AwaitTask
        equal expect "the append" (Ok { Seq = 1; Hash = "a-1" }) answer
        expect (sprintf "it waited %O for the writer" clock.Elapsed) (clock.Elapsed >= TimeSpan.FromMilliseconds 500.0)
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  The feed.
    // ---------------------------------------------------------------------------------------------------------------

    case "a feed position is never given out twice: not after a compaction, a retire and a reopen"
    <| fun expect ->
        let path = fresh ()
        let store = opening path

        let ha =
            ok "a" (now ((streams store).Append "a" Head.empty (rows Head.empty "a" 3)))

        let hb =
            ok "b" (now ((streams store).Append "b" Head.empty (rows Head.empty "b" 2)))

        let served = ok "the feed" (now ((feedOf store).Read 0L 100))
        let top = served |> List.map _.Position |> List.max
        equal expect "the positions given out" [ 1L .. 5L ] (served |> List.map _.Position)
        // The last positions given out go first: b's rows, by a compaction through its head; then every row, by a retire.
        ok
            "b's checkpoint"
            (now (
                (checkpointsOf store).Save "b" {
                    Seq = hb.Seq
                    Hash = hb.Hash
                    Body = "b"
                }
            ))

        ok "b's compaction" (now ((checkpointsOf store).Compact "b" hb.Seq)) |> ignore
        ok "a's retire" (now ((StreamStore.retire store).Value.Retire "a"))
        equal expect "the feed, emptied" (Ok []) (now ((feedOf store).Read 0L 100))
        equal expect "a's head before its retire" { Seq = 3; Hash = "a-3" } ha
        // A reopen, as a restarted process: every connection closed, the file opened again.
        closeAll ()
        let reopened = opening path

        let _ =
            ok "c" (now ((streams reopened).Append "c" Head.empty (rows Head.empty "c" 1)))

        let after = ok "the feed after" (now ((feedOf reopened).Read 0L 100))
        equal expect "the rows served" [ "c" ] (after |> List.map _.Stream)

        expect
            (sprintf "the next position %A lies after every position given out (%d)" (after |> List.map _.Position) top)
            (after |> List.forall (fun f -> f.Position > top))

    caseAsync "two writers on separate connections: no reader is ever served a row behind a position it was served"
    <| fun expect -> async {
        let path = fresh ()
        let writerA, writerB, reader = opening path, opening path, opening path
        let appends = 150
        let finished = ref 0

        let writer (store: StreamStore) (stream: string) =
            Task.Run(fun () ->
                let mutable head = Head.empty

                for _ in 1..appends do
                    let next = rows head stream 1
                    head <- ok stream (now ((streams store).Append stream head next))

                Interlocked.Increment &finished.contents |> ignore)

        let a, b = writer writerA "a", writer writerB "b"
        let served = Collections.Generic.List<FeedEntry>()
        let mutable last = 0L
        let mutable behind = []
        let mutable pages = 0

        // Read from the last served position until both writers are done and a read after that serves nothing, or a
        // minute passes: a feed that serves rows again would otherwise keep the reader reading.
        let mutable draining = true
        let deadline = Stopwatch.StartNew()

        while draining && deadline.Elapsed < TimeSpan.FromMinutes 1.0 do
            let done' = Volatile.Read &finished.contents = 2
            let page = ok "a feed read" (now ((feedOf reader).Read last 7))
            pages <- pages + 1

            for entry in page do
                if entry.Position <= last then
                    behind <- entry :: behind

                last <- max last entry.Position
                served.Add entry

            if done' && List.isEmpty page then
                draining <- false

        do! Task.WhenAll(a, b) |> Async.AwaitTask
        equal expect "the first rows served behind a served position" [] (List.rev behind |> List.truncate 5)
        expect "the reader stopped once the writers were done" (not draining)
        let whole = ok "the whole feed" (now ((feedOf reader).Read 0L 10000))
        equal expect "the rows written" (2 * appends) whole.Length
        equal expect "what the reader was served, read page by page, against the whole feed" whole (List.ofSeq served)
        expect (sprintf "the reader read while the writers wrote (%d pages)" pages) (pages > 2)
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  Text.
    // ---------------------------------------------------------------------------------------------------------------

    case "measured: SQLite keeps every well-formed text exactly, and changes an unpaired surrogate"
    <| fun expect ->
        let path = fresh ()
        use connection = raw path
        run connection "CREATE TABLE texts (v TEXT NOT NULL) STRICT;"

        let roundTrip (text: string) : string =
            use insert = connection.CreateCommand()
            insert.CommandText <- "DELETE FROM texts; INSERT INTO texts (v) VALUES ($v);"
            insert.Parameters.AddWithValue("$v", text) |> ignore
            insert.ExecuteNonQuery() |> ignore
            string (scalar connection "SELECT v FROM texts;")

        for text in
            [
                "NUL \u0000 inside, and at the end \u0000"
                "\u0000"
                "line feed\n, carriage return\r, both\r\n, tab\t"
                "controls \u0001 \u001f \u007f"
                "accents éè, CJK 中文, astral \U0001F600"
                ""
            ] do
            equal expect (sprintf "%A kept" text) text (roundTrip text)

        for text in
            [
                unpairedHigh
                String [| char 0xDC00 |]
                String [| char 0xDC00; char 0xD83D |]
            ] do
            let back = roundTrip text
            expect (sprintf "%A came back as %A, changed" text back) (back <> text && back.Contains '�')

    case "text SQLite cannot keep is refused as Unkeepable, writing nothing, in a body, a link, a name and a key"
    <| fun expect ->
        let store = opening (fresh ())
        let s = streams store
        let h = ok "a" (now (s.Append "a" Head.empty (rows Head.empty "a" 1)))

        let unkeepable (what: string) (answer: Result<'a, AppendRefusal>) =
            expect
                (sprintf "%s answered %A" what answer)
                (match answer with
                 | Error(AppendRefusal.Unkeepable _) -> true
                 | _ -> false)

        let one = (rows h "a" 1).Head
        unkeepable "a body" (now (s.Append "a" h [ { one with Body = unpairedHigh } ]))
        unkeepable "a Prev" (now (s.Append "a" h [ { one with Prev = unpairedHigh } ]))
        unkeepable "a Hash" (now (s.Append "a" h [ { one with Hash = unpairedHigh } ]))
        unkeepable "a stream's name" (now (s.Append unpairedHigh Head.empty (rows Head.empty "n" 1)))
        unkeepable "a key" (now ((keyedOf store).Append "a" unpairedHigh h (rows h "a" 1)))
        equal expect "the head" (Ok h) (now (s.Head "a"))
        equal expect "the names" (Ok [ "a" ]) (now (s.Names()))
        equal expect "a stream no store could hold reads as never appended" (Ok []) (now (s.Read unpairedOther 0 9))
        equal expect "and its head" (Ok Head.empty) (now (s.Head unpairedOther))

        let saved =
            now (
                (checkpointsOf store).Save "a" {
                    Seq = 1
                    Hash = h.Hash
                    Body = unpairedHigh
                }
            )

        expect (sprintf "a checkpoint body answered %A" saved) (Result.isError saved)
        equal expect "the checkpoints" (Ok []) (now ((checkpointsOf store).List "a"))

    case "every value is bound: names, keys and bodies that read as SQL are kept as text"
    <| fun expect ->
        let store = opening (fresh ())
        let s = streams store
        let name = "x'); DROP TABLE stream_rows; --"
        let key = "k' OR '1'='1"
        let body = "$stream'; DELETE FROM stream_heads; --"

        let row = {
            (rows Head.empty "q" 1).Head with
                Body = body
        }

        let receipt = Head.ofRow row

        equal
            expect
            "the keyed append"
            (Ok(KeyedOutcome.Appended receipt))
            (now ((keyedOf store).Append name key Head.empty [ row ]))

        equal expect "the rows" (Ok [ row ]) (now (s.Read name 0 9))
        equal expect "the names" (Ok [ name ]) (now (s.Names()))

        equal
            expect
            "the key again"
            (Ok(KeyedOutcome.Duplicate receipt))
            (now ((keyedOf store).Append name key receipt []))

    // ---------------------------------------------------------------------------------------------------------------
    //  Callbacks.
    // ---------------------------------------------------------------------------------------------------------------

    case "a callback runs outside any transaction, lock or open connection: from inside it, a write lands at once"
    <| fun expect ->
        let path = fresh ()

        let store =
            openWith
                {
                    BusyTimeout = TimeSpan.FromMilliseconds 300.0
                }
                path

        let s = streams store
        let inside = Collections.Generic.List<string * bool>()

        // Inside each callback: another append through the store, and an immediate transaction of the test's own. Were
        // the callback inside the act's transaction, both would wait out the busy timeout and fail.
        let writeFrom (what: string) (stream: string) =
            let clock = Stopwatch.StartNew()

            let landed =
                Result.isOk (now (s.Append stream Head.empty (rows Head.empty stream 1)))

            let locked =
                try
                    use c = raw path
                    use tx = c.BeginTransaction(deferred = false)
                    tx.Rollback()
                    true
                with _ ->
                    false

            inside.Add(what, landed && locked && clock.Elapsed < TimeSpan.FromMilliseconds 250.0)

        s.Append "a" Head.empty (rows Head.empty "a" 1) (fun _ -> writeFrom "an append's" "from-append")

        (keyedOf store).Append "b" "k" Head.empty (rows Head.empty "b" 1) (fun _ ->
            writeFrom "a keyed append's" "from-keyed")

        (checkpointsOf store).Save "a" { Seq = 1; Hash = "a-1"; Body = "s" } (fun _ -> writeFrom "a save's" "from-save")
        (checkpointsOf store).Compact "a" 1 (fun _ -> writeFrom "a compaction's" "from-compact")
        (StreamStore.retire store).Value.Retire "b" (fun _ -> writeFrom "a retire's" "from-retire")
        s.Read "a" 0 9 (fun _ -> writeFrom "a read's" "from-read")
        (feedOf store).Read 0L 9 (fun _ -> writeFrom "a feed read's" "from-feed")
        equal expect "the callbacks" 7 inside.Count

        for (what, fine) in inside do
            expect (sprintf "inside %s callback, a write waited or failed" what) fine
]
