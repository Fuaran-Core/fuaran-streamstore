// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// A write failing before its commit is asked for, at the commit, and once the commit has returned, through the store's
/// internal write seam (`WriteFaults`): what each answers, and what it left in the database (DECISIONS.md D4, D12).
module Fuaran.StreamStore.Sqlite.Tests.CommitTests

open Microsoft.Data.Sqlite
open Fuaran.StreamStore
open Fuaran.StreamStore.Tests.Check
open Fuaran.StreamStore.Sqlite.Tests.Databases

/// SQLite's result codes the faults raise: SQLITE_BUSY and SQLITE_IOERR.
let private busyCode, ioCode = 5, 10

/// A store over a new database whose next write to reach its commit, once `arm` is called, meets `fault` at every stage;
/// every other write meets `WriteFaults.none`. The write that is faulted is chosen as it reaches the first stage, so
/// a fault that throws early leaves no flag armed for the next write.
let private faulted (fault: WriteFaults) : StreamStore * (unit -> unit) * string =
    let path = fresh ()
    let armed = ref false
    let current = ref false

    let faults: WriteFaults = {
        BeforeCommit =
            fun () ->
                current.Value <- armed.Value
                armed.Value <- false

                if current.Value then
                    fault.BeforeCommit()
        Commit = fun tx -> if current.Value then fault.Commit tx else tx.Commit()
        AfterCommit =
            fun () ->
                if current.Value then
                    fault.AfterCommit()
    }

    let store =
        match SqliteStore.openWith faults SqliteSettings.standard (at path) with
        | Ok store -> store
        | Error refusal -> failwithf "the database did not open: %A" refusal

    store, (fun () -> armed.Value <- true), path

let private beforeCommit = {
    WriteFaults.none with
        BeforeCommit = fun () -> failwith "injected: the write failed before its commit was asked for"
}

let private atCommit (code: int) = {
    WriteFaults.none with
        Commit = fun _ -> raise (SqliteException("injected: the commit failed, and nothing was committed", code))
}

let private afterCommitting (code: int) = {
    WriteFaults.none with
        Commit =
            fun tx ->
                tx.Commit()
                raise (SqliteException("injected: the commit landed, and its answer failed", code))
}

let private afterCommit = {
    WriteFaults.none with
        AfterCommit = fun () -> failwith "injected: closing the connection failed after the commit"
}

let private isUnavailable (answer: Result<'a, AppendRefusal>) =
    match answer with
    | Error(AppendRefusal.Unavailable _) -> true
    | _ -> false

let private isIndeterminate (answer: Result<'a, AppendRefusal>) =
    match answer with
    | Error(AppendRefusal.Indeterminate _) -> true
    | _ -> false

let cases: Case list = [
    case "a write that fails before its commit is asked for answers Unavailable, and wrote nothing"
    <| fun expect ->
        let store, arm, _ = faulted beforeCommit
        let s = StreamStore.streams store
        let h = ok "a" (now (s.Append "a" Head.empty (rows Head.empty "a" 1)))
        arm ()
        let answer = now (s.Append "a" h (rows h "a" 2))
        expect (sprintf "the append answered %A" answer) (isUnavailable answer)
        equal expect "the head" (Ok h) (now (s.Head "a"))
        equal expect "the next append" (Ok(headAfter h (rows h "a" 2))) (now (s.Append "a" h (rows h "a" 2)))

    case "a commit that fails without landing answers Indeterminate; a retry at the same head then lands"
    <| fun expect ->
        let store, arm, _ = faulted (atCommit ioCode)
        let s = StreamStore.streams store
        arm ()
        let answer = now (s.Append "a" Head.empty (rows Head.empty "a" 2))
        expect (sprintf "the append answered %A" answer) (isIndeterminate answer)
        equal expect "the head read to find out" (Ok Head.empty) (now (s.Head "a"))

        equal
            expect
            "the retry at the same head"
            (Ok(headAfter Head.empty (rows Head.empty "a" 2)))
            (now (s.Append "a" Head.empty (rows Head.empty "a" 2)))

    case "a commit that lands and then fails answers Indeterminate; a retry at the same head answers Stale naming it"
    <| fun expect ->
        let store, arm, _ = faulted (afterCommitting ioCode)
        let s = StreamStore.streams store
        let landed = headAfter Head.empty (rows Head.empty "a" 2)
        arm ()
        let answer = now (s.Append "a" Head.empty (rows Head.empty "a" 2))
        expect (sprintf "the append answered %A" answer) (isIndeterminate answer)
        equal expect "the head read to find out" (Ok landed) (now (s.Head "a"))

        equal
            expect
            "the retry at the same head"
            (Error(AppendRefusal.Stale(Head.empty, landed)))
            (now (s.Append "a" Head.empty (rows Head.empty "a" 2)))

        equal expect "the rows" (Ok(rows Head.empty "a" 2)) (now (s.Read "a" 0 99))

    case "a keyed append whose commit lands and then fails answers Indeterminate; the retry under its key is Duplicate"
    <| fun expect ->
        let store, arm, _ = faulted (afterCommitting ioCode)
        let keyed = (StreamStore.keyed store).Value
        let landed = headAfter Head.empty (rows Head.empty "a" 2)
        arm ()
        let answer = now (keyed.Append "a" "k" Head.empty (rows Head.empty "a" 2))
        expect (sprintf "the keyed append answered %A" answer) (isIndeterminate answer)

        equal
            expect
            "the retry under the same key"
            (Ok(KeyedOutcome.Duplicate landed))
            (now (keyed.Append "a" "k" Head.empty (rows Head.empty "a" 2)))

    case "SQLITE_BUSY from the commit on a transaction still open is rolled back, and answers Unavailable"
    <| fun expect ->
        let store, arm, _ = faulted (atCommit busyCode)
        let s = StreamStore.streams store
        arm ()
        let answer = now (s.Append "a" Head.empty (rows Head.empty "a" 2))
        expect (sprintf "the append answered %A" answer) (isUnavailable answer)
        equal expect "the head" (Ok Head.empty) (now (s.Head "a"))
        equal expect "the feed" (Ok []) (now ((StreamStore.feed store).Value.Read 0L 99))

    case "SQLITE_BUSY reported once the transaction has ended is not taken for a rollback: it answers Indeterminate"
    <| fun expect ->
        let store, arm, _ = faulted (afterCommitting busyCode)
        let s = StreamStore.streams store
        arm ()
        let answer = now (s.Append "a" Head.empty (rows Head.empty "a" 2))
        expect (sprintf "the append answered %A" answer) (isIndeterminate answer)
        equal expect "the head" (Ok(headAfter Head.empty (rows Head.empty "a" 2))) (now (s.Head "a"))

    case "once the commit has returned, a failure closing the connection leaves the append answered Ok"
    <| fun expect ->
        let store, arm, _ = faulted afterCommit
        let s = StreamStore.streams store
        let landed = headAfter Head.empty (rows Head.empty "a" 2)
        arm ()
        equal expect "the append" (Ok landed) (now (s.Append "a" Head.empty (rows Head.empty "a" 2)))
        equal expect "the head" (Ok landed) (now (s.Head "a"))

    case "a save, a compaction and a retire say in their error which it is: nothing written, or unknown"
    <| fun expect ->
        let says (what: string) (phrase: string) (answer: Result<'a, string>) =
            expect
                (sprintf "%s answered %A, saying %s" what answer phrase)
                (match answer with
                 | Error text -> text.Contains phrase
                 | Ok _ -> false)

        let nothing, unknown = "nothing was written", "cannot say whether the write landed"
        let checkpoint = { Seq = 2; Hash = "a-2"; Body = "s" }

        let store, arm, _ = faulted beforeCommit
        let c = (StreamStore.checkpoints store).Value

        ok "a" (now ((StreamStore.streams store).Append "a" Head.empty (rows Head.empty "a" 2)))
        |> ignore

        arm ()
        says "a save failing before its commit" nothing (now (c.Save "a" checkpoint))
        equal expect "the checkpoints" (Ok []) (now (c.List "a"))

        let store, arm, _ = faulted (afterCommitting ioCode)
        let c = (StreamStore.checkpoints store).Value

        ok "a" (now ((StreamStore.streams store).Append "a" Head.empty (rows Head.empty "a" 2)))
        |> ignore

        arm ()
        says "a save whose commit landed and failed" unknown (now (c.Save "a" checkpoint))
        equal expect "the checkpoints read to find out" (Ok [ checkpoint ]) (now (c.List "a"))
        arm ()
        says "a compaction whose commit landed and failed" unknown (now (c.Compact "a" 2))
        equal expect "the rows read to find out" (Ok []) (now ((StreamStore.streams store).Read "a" 0 99))
        arm ()
        says "a retire whose commit landed and failed" unknown (now ((StreamStore.retire store).Value.Retire "a"))
        equal expect "the names read to find out" (Ok []) (now ((StreamStore.streams store).Names()))

    case "measured: SQLITE_BUSY from COMMIT leaves the transaction open, and a rollback then leaves nothing written"
    <| fun expect ->
        // A rollback-journal database, where a commit needs every reader gone: a reader holds its shared lock, so the
        // writer's COMMIT is answered SQLITE_BUSY once the wait runs out.
        let path = fresh ()
        let quick = SqliteConnectionStringBuilder(at path, DefaultTimeout = 1).ToString()

        let connect () =
            let c = new SqliteConnection(quick)
            c.Open()
            use p = c.CreateCommand()
            p.CommandText <- "PRAGMA busy_timeout = 100;"
            p.ExecuteNonQuery() |> ignore
            c

        use writer = connect ()

        do
            use make = writer.CreateCommand()
            make.CommandText <- "PRAGMA journal_mode = DELETE; CREATE TABLE t (x TEXT NOT NULL);"
            make.ExecuteNonQuery() |> ignore

        use reader = connect ()
        use readTx = reader.BeginTransaction(deferred = true)

        do
            use look = reader.CreateCommand()
            look.Transaction <- readTx
            look.CommandText <- "SELECT count(*) FROM t;"
            look.ExecuteScalar() |> ignore

        use tx = writer.BeginTransaction(deferred = false)

        do
            use insert = writer.CreateCommand()
            insert.Transaction <- tx
            insert.CommandText <- "INSERT INTO t (x) VALUES ('never');"
            insert.ExecuteNonQuery() |> ignore

        let code =
            try
                tx.Commit()
                None
            with :? SqliteException as ex ->
                Some ex.SqliteErrorCode

        equal expect "the commit's answer" (Some busyCode) code
        equal expect "the transaction still open" 0 (SQLitePCL.raw.sqlite3_get_autocommit writer.Handle)
        tx.Rollback()
        readTx.Rollback()

        use count = writer.CreateCommand()
        count.CommandText <- "SELECT count(*) FROM t;"
        equal expect "the rows written" (box 0L) (count.ExecuteScalar())
]
