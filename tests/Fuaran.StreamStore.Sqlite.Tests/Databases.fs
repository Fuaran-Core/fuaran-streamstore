// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Database files for the suite, rows to append, and the store opened as the law kit's subject.
module Fuaran.StreamStore.Sqlite.Tests.Databases

open System
open System.Collections.Generic
open System.IO
open System.Threading
open Microsoft.Data.Sqlite
open Fuaran.StreamStore
open Fuaran.StreamStore.Testing

let rec private findRoot (dir: DirectoryInfo) : DirectoryInfo =
    if File.Exists(Path.Combine(dir.FullName, "Fuaran.StreamStore.slnx")) then
        dir
    else
        match dir.Parent with
        | null -> failwith "no Fuaran.StreamStore.slnx above the test's directory"
        | parent -> findRoot parent

/// This run's directory of database files, under the repository's ignored `artifacts/`, emptied at the end of the run.
let root =
    lazy
        (let dir =
            Path.Combine(
                (findRoot (DirectoryInfo AppContext.BaseDirectory)).FullName,
                "artifacts",
                "sqlite-tests",
                Guid.NewGuid().ToString("N")
            )

         Directory.CreateDirectory dir |> ignore
         dir)

let private counter = ref 0

/// A path no database is at yet.
let fresh () : string =
    Path.Combine(root.Value, sprintf "db-%d.sqlite" (Interlocked.Increment &counter.contents))

/// The connection string for a database file.
let at (path: string) : string =
    SqliteConnectionStringBuilder(DataSource = path).ToString()

/// Close every pooled connection, as a process ending would: the next act opens the file again.
let closeAll () = SqliteConnection.ClearAllPools()

/// Remove this run's database files.
let cleanUp () =
    closeAll ()

    if root.IsValueCreated && Directory.Exists root.Value then
        try
            Directory.Delete(root.Value, true)
        with _ ->
            ()

/// The store over the database at `path`, which must open.
let openWith (settings: SqliteSettings) (path: string) : StreamStore =
    match SqliteStore.createWith settings (at path) with
    | Ok store -> store
    | Error refusal -> failwithf "the store at %s was refused: %A" path refusal

let opening (path: string) : StreamStore = openWith SqliteSettings.standard path

/// `n` rows after `head`, each linked to the one before, their hashes named by `tag` and their place.
let rows (head: Head) (tag: string) (n: int) : Row list =
    List.init n (fun i -> head.Seq + 1 + i)
    |> List.fold
        (fun (prev, acc) seq ->
            let hash = sprintf "%s-%d" tag seq

            hash,
            {
                Seq = seq
                Prev = prev
                Hash = hash
                Body = sprintf "{\"%s\":%d}" tag seq
            }
            :: acc)
        (head.Hash, [])
    |> snd
    |> List.rev

/// The head a stream stands at after `rows`, appended at `head`.
let headAfter (head: Head) (rows: Row list) : Head =
    rows |> List.tryLast |> Option.map Head.ofRow |> Option.defaultValue head

/// A store whose acts alternate between two stores opened over one database: each act goes to the other handle from
/// the last, and, as every act of the store does, on a connection of its own.
let alternating (a: StreamStore) (b: StreamStore) : StreamStore =
    let turn = ref 0

    let next () =
        if Interlocked.Increment &turn.contents % 2 = 0 then
            a
        else
            b

    let s () = StreamStore.streams (next ())

    StreamStore.create {
        Append = fun stream expected rows -> (s ()).Append stream expected rows
        Read = fun stream from upTo -> (s ()).Read stream from upTo
        Head = fun stream -> (s ()).Head stream
        Names = fun () -> (s ()).Names()
        Durability = (StreamStore.streams a).Durability
    }
    |> StreamStore.withKeyed {
        Append = fun stream key expected rows -> (StreamStore.keyed (next ())).Value.Append stream key expected rows
    }
    |> StreamStore.withCheckpoints {
        Save = fun stream checkpoint -> (StreamStore.checkpoints (next ())).Value.Save stream checkpoint
        Latest = fun stream upTo -> (StreamStore.checkpoints (next ())).Value.Latest stream upTo
        List = fun stream -> (StreamStore.checkpoints (next ())).Value.List stream
        Compact = fun stream through -> (StreamStore.checkpoints (next ())).Value.Compact stream through
    }
    |> StreamStore.withFeed {
        Read = fun after count -> (StreamStore.feed (next ())).Value.Read after count
    }
    |> StreamStore.withRetire {
        Retire = fun stream -> (StreamStore.retire (next ())).Value.Retire stream
    }

/// The store as the law kit's subject: a fresh store is a new database file, and a reopen closes every pooled
/// connection and opens the same file again. `handles` is 1 for one store over each file, 2 for `alternating` stores.
let subject (name: string) (handles: int) : Subject =
    let paths = Dictionary<StreamStore, string>(HashIdentity.Reference)

    let openAt (path: string) =
        let store =
            if handles = 1 then
                opening path
            else
                alternating (opening path) (opening path)

        lock paths (fun () -> paths[store] <- path)
        store

    {
        Name = name
        Fresh = fun () -> openAt (fresh ())
        Reopen =
            Some(fun store ->
                closeAll ()
                openAt (lock paths (fun () -> paths[store])))
        Rival = None
        Abandon = None
    }
