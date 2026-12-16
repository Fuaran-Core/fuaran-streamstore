# Fuaran.StreamStore

One storage port for a named, append-only stream: rows of a sequence, two hash links and a text body, appended under a
guard on the stream's head, with the further things a store can do attached to it as capabilities.

Apache-2.0. See `LICENSE` and `NOTICE`. Version 0.1.0 is a draft: see `STABILITY.md`.

## The packages

| Package | What it holds | Depends on |
|---|---|---|
| `Fuaran.StreamStore` | The port: `Row`, `Head`, `Streams`, the capabilities, the opaque `StreamStore`, `Reply`, and `MemoryStore` | FSharp.Core |
| `Fuaran.StreamStore.Bound` | The binding: a chained record kind over a store, with the chain checked on append and on read | FSharp.Core, Fuaran.StreamStore, Fuaran.Core.OpStream |
| `Fuaran.StreamStore.Sqlite` | The SQLite store: every stream in one database file, durable across a restart, safe across processes. .NET only | FSharp.Core, Fuaran.StreamStore, Microsoft.Data.Sqlite |
| `Fuaran.StreamStore.Testing` | The law kit: every promise of the port, as plain functions any store's own test project can run | FSharp.Core, Fuaran.StreamStore |

The port, the binding and the law kit run on .NET and under Fable: each ships its sources under `fable/`, and no source
answers differently on the two hosts. The SQLite store runs on .NET only and ships none.

## The port

A store appends rows to a named stream only at the head the caller names, and lands every row or none:

```fsharp
open Fuaran.StreamStore

let store = MemoryStore.create ()
let streams = StreamStore.streams store

let rows = [ { Seq = 1; Prev = ""; Hash = "h1"; Body = "first" }; { Seq = 2; Prev = "h1"; Hash = "h2"; Body = "second" } ]

streams.Append "orders" Head.empty rows (fun answer ->
    match answer with
    | Ok head -> printfn "head is now %d" head.Seq
    | Error(AppendRefusal.Stale(expected, actual)) -> printfn "the head moved from %A to %A" expected actual
    | Error refusal -> printfn "refused: %A" refusal)
```

Every act answers through a `Reply<'a>`, a function given the callback that takes its answer. A store that answers at
once (the memory store) and a store that answers later (one behind a network) look the same to a caller.
`Reply.tryNow` reads an answer given at once; `Reply.toAsync` waits for one given later.

The store checks no hash. The links are carried, not verified: checking them is the binding's job.

A store's acts may be called from several threads at once. Each act is one step, and a store calls a callback
without holding a lock of its own, so a callback may act on the store again.

## Capabilities

What a store can do beyond the base acts is attached to it, and a caller asks for it:

| Capability | What it adds |
|---|---|
| `Keyed` | An append under a key: the first call writes, every later call with the key answers the first one's receipt |
| `Checkpoints` | Saved checkpoints, the latest at or below a sequence, and compaction through a checkpoint |
| `Feed` | Every row of every stream, once, in the order the appends landed, by position |
| `Hold` | One process's hold on a stream, refusing another process's acts until released |
| `Retire` | A stream removed whole, reading afterwards as one never appended |

```fsharp
match StreamStore.checkpoints store with
| Some checkpoints -> checkpoints.Latest "orders" 100 (printfn "%A")
| None -> printfn "this store keeps no checkpoints"
```

The memory store claims `Keyed`, `Checkpoints`, `Feed` and `Retire`, and declares itself `Volatile`.

## The SQLite store

```fsharp
open Fuaran.StreamStore

match SqliteStore.create "Data Source=streams.db" with
| Ok store -> (StreamStore.streams store).Head "orders" (printfn "%A")
| Error SqliteRefusal.LayoutOne -> printfn "this database holds layout 1: migrate it first"
| Error refusal -> printfn "not opened: %A" refusal
```

One database file holds every stream, under layout 2, which its `stream_meta` table names; a database holding another
layout is refused by name and left unwritten. Each append compares the head and writes its rows in one immediate
transaction, so of several writers on one head, in one process or many, exactly one lands and the others are told the
head it left. A writer that waits out the busy timeout (`SqliteSettings`, five seconds by default) is refused
`Unavailable`, with nothing written; a failure once the commit has been asked for is `Indeterminate`, since the
append may have landed: read the head, or retry under the same key or at the same expected head, to find out. A
database that is not a file, however the connection string spells it, is refused as `Transient`, and one that cannot
take the write-ahead log is refused. The feed's positions are assigned in commit order and never reused. The database
is in write-ahead-log mode with `synchronous = FULL`: an answered append survives the process ending and, on a disk that
honours a flush, a power loss. Text SQLite cannot keep exactly (an unpaired surrogate) is refused as `Unkeepable`. It
claims keyed append, checkpoints, the feed and retire, and declares `SurvivesRestart`. `SqliteConnections` opens a
connection the way the store does, for a host's own tables beside it.

## The binding

`Fuaran.StreamStore.Bound` puts a chained record kind on a store. `Bound.ofStream` binds an op stream of
`Fuaran.Core.OpStream`: each record's row body is its JSONL line, so a stream's bodies, joined, are its file.
`Bound.append` walks the run from the head before the store sees it; `Bound.read` decodes the rows and walks them from
the first row's own link. A record kind whose rows leave their place and links implicit builds its own `Binding`, with
`Decode` given the whole row.

## The law kit

A store in another repository proves itself with one call from its own test project:

```fsharp
open Fuaran.StreamStore.Testing

let report = Laws.run (Subject.ofFresh "my store" MyStore.create) |> Async.RunSynchronously

for line in Report.lines report do printfn "%s" line
if not (Report.passed report) then exit 1
```

A law needing a capability the store does not claim is skipped and named as skipped, never passed. The hold laws need
a `Rival` (a second process's handle on the same store) and an `Abandon`; the durability law needs a `Reopen` when the
store declares it survives a restart.

## Building

`pwsh ./run.ps1` runs the whole gate: tool restore, the publication-boundary sweep, Fantomas, the build, the packages
and the suites on .NET, and the shared suite under Fable. It needs PowerShell 7, the .NET SDK `global.json` pins, and Node 22
or later. Restores come from nuget.org.
