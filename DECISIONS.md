# Decisions

The design decisions of `Fuaran.StreamStore`, each with what it rules out. Numbered in the order they were taken; a
later decision that changes an earlier one says so, and the earlier one is marked as amended. The source cites these
by number.

## D1 — Three packages, and the name

`Fuaran.StreamStore` is the port: FSharp.Core and nothing else, so a store of any kind (memory, file, database,
browser storage, a remote service) can be written against it without taking a dependency on the chain it stores.
`Fuaran.StreamStore.Bound` is the binding, the one package that knows a chained record kind, and the only one that
references `Fuaran.Core.OpStream`. `Fuaran.StreamStore.Testing` is the law kit, depending on the port alone, so a store
in another repository runs it from its own test project without the binding.

The name says what the port holds: named streams, appended to. It is not an event store (a row is not an event to the
store, and the store reads no body), not a journal (the binding's records may be one, the rows are not), and not a log
(a log appends without a guard).

All three run on .NET and under Fable. Each ships its sources and project file under `fable/`; no source compiles
conditionally, so no host answers differently. The package cases hold the dependency sets exactly and the sources
shipped.

**Amended by fuaran-core#870: a fourth package, `Fuaran.StreamStore.Sqlite`** (D12), the SQLite store. It references
the port and `Microsoft.Data.Sqlite` and nothing else; it runs on .NET only, because the provider loads a native
engine, so it sets `FuaranDotNetOnly`, ships no `fable/` sources, and the Fable stage never reaches it. The other three
are unchanged and stay Fable-clean. The package cases hold its dependency set and that it ships no `fable/` entry, and
the pack list, the publish workflow and `gate-reads.json` name four packages.

**Amended by fuaran-core#871: a fifth package, `Fuaran.StreamStore.Files`** (D13), the file store. It references the
port and nothing else; it runs on .NET only, because its hold is the operating system's file locks, so it sets
`FuaranDotNetOnly` and ships no `fable/` sources. The package cases hold its dependency set and that it ships no
`fable/` entry, and the pack list, the publish workflow and `gate-reads.json` name five packages.

## D2 — The store is opaque; a capability is data attached to it

`StreamStore` is a sealed type with no public constructor, field or member. `StreamStore.create` makes one from a
`Streams`, the record of the five base acts; `StreamStore.withKeyed`, `.withCheckpoints`, `.withFeed`, `.withHold` and
`.withRetire` attach a capability, each a record of functions; `StreamStore.keyed` and the rest answer it as an option.

A capability is data, not an interface a store implements, for three reasons. A store that claims nothing more is the
base record alone, with no stubs to write. A capability added later is additive: a new internal slot, a new `with…`
function and a new accessor, and no existing store or caller changes; an interface gaining a member, or a record of
capabilities gaining a field, would break every store. And it holds under Fable, where an interface cannot be
type-tested, so "does this store also implement X" cannot be asked of an object.

`Streams` itself is frozen at 1.0: a store grows by capabilities, never by a field there. A package case holds its five
fields by name and the store's type showing nothing.

## D3 — A row is a place, two links and a text body

`Row = { Seq; Prev; Hash; Body }`. `Seq` is the row's place, numbered from 1; `Prev` and `Hash` are the two links a
chained record carries; `Body` is the record's text. The store reads none of them but `Seq`, which it checks is the
next place, and keeps all four as given.

The body is text, not bytes: every record kind the port was cut for is text (a JSONL line, a JSON payload), and a text
body keeps the port portable to Fable and to browser storage without a byte encoding at every call. It is **any** text,
byte for byte: line feeds, carriage returns, tabs, NUL and non-ASCII characters included. A store whose medium reserves
a character (a line-delimited file reserves the line feed) escapes it on the way in and out; no caller does. A law holds
a body full of them.

**Amended by fuaran-core#870: text a store cannot keep is refused by type, never changed.** A .NET or JavaScript
string may hold an unpaired surrogate, which is not Unicode text and has no UTF-8 form. A store whose medium keeps UTF-8
(the SQLite store; a file store) would have it replaced on the way in by U+FFFD: a body would come back other than it
went in, and two stream names or two keys differing only there would become one. So the port has a fifth refusal,
`AppendRefusal.Unkeepable`, which an append or a keyed append answers, writing nothing, when a body, the stream's name
or a key holds what the store cannot keep exactly; a checkpoint whose text the store cannot keep is refused through
`Save`'s error. A store that can keep such text (the memory store) keeps it. A stream whose name could never be stored
reads as one never appended. A law holds both answers and refuses a third: kept exactly, or refused as `Unkeepable`
with nothing written, and never changed. Escaping was the other way open, and was not taken: it would make the
store's column something other than the record's text, which every reader of the database (a migration, a host's
own query, another language's reader of the same file) would then have to unescape.

## D4 — The head is the guard, and an append lands every row or none

`Head = { Seq; Hash }`: the stream's last row's place and hash. `Head.empty` (`{ Seq = 0; Hash = "" }`) is the head of
a stream never appended. An append names the head it expects; a store whose stream is at another head refuses with
`Stale(expected, actual)`, writing nothing, and names the head it holds, so a caller can rebuild its rows without a
second read. Both fields are compared: a head at the right place with another hash is stale.

**`Misplaced` departs from the plan the port was cut from**, which named three refusals. A guard on the head alone
says nothing of the rows offered; a store that took rows numbered from anywhere would hold a stream whose places do not
follow, and a later read could not tell. So the rows of an append are numbered from `expected.Seq + 1`, one after
another, and a row that is not at its place refuses the whole append with `Misplaced(expected, actual)`. Every refusal
leaves the stream exactly as it was: every row lands, or none.

Places are numbered from 1 so that `Head.empty` is place 0 and a stream's head sequence is its row count before any
compaction. A Core op record's place is zero-based: the binding stores the record at place `n` as the row at `n + 1`,
and a non-empty head's `Seq` is then exactly Core's anchor sequence for the next record. The store holds no genesis:
`Head.empty` is not a hash anyone computed, and the binding maps it to its own anchor (D6).

An empty append at the head writes nothing and answers the head. `Held` is a hold's refusal (D10); `Unkeepable` is
text the store cannot keep exactly (D3); `Unavailable` is a store that could not act.

**Amended by fuaran-core#870: `Indeterminate`, and what `Unavailable` promises.** A store over durable storage meets a
failure it cannot classify: one that comes after the write was asked to commit (a failed flush, a commit whose answer
was lost). The write may prove durable, or may be lost, and a store that answered `Unavailable` there would promise
"nothing was written" without knowing it. So `Unavailable` is answered only when nothing can have been committed (no
write was asked of the storage, or the one asked was undone before it could land), and such a failure is
`Indeterminate of reason`: the one refusal that may leave the stream changed. The caller finds out rather than guesses:
it reads the head; or it retries under the same key (`Duplicate` with the receipt if the append landed); or it retries
at the same expected head (`Stale` naming the head the append left if it landed, and it lands if it did not). Once a
commit has returned, the append landed, and a later failure (closing a connection) does not turn the answer into a
refusal. A save, compaction or retire, whose errors are text, says the same in its text: that nothing was written, or
that the store cannot say whether it was. The memory store and the binding need no change: the memory store has no
commit to fail, and the binding passes the store's refusal through. The SQLite store answers it (D12); the file store
meets the same case at its flush.

## D5 — An act answers through a callback

Every act returns a `Reply<'a>`, `('a -> unit) -> unit`: a function given the callback that takes its answer. It is
neither `Async` nor a task, because a store under Fable over browser storage answers in a later turn of the event loop,
a memory store answers at once, and a port that returned `Async` would make every synchronous caller of a synchronous
store pay for a scheduler, while a port that returned values could not be implemented over storage that answers later.

An act's reply does its work when it is given its callback, not when the act is called: a reply that is never asked
for writes nothing, and a reply asked for twice acts twice. Two adapters sit beside it, named so no caller's module is
shadowed: `Reply.tryNow`, the synchronous one, answers `Some` when the store answered before the act returned and
`None` when it will answer later, never waiting; `Reply.toAsync` and `Reply.ofAsync` go to and from `Async`. Neither
waits by blocking, so both behave the same on the two hosts.

## D6 — The chain is the binding's to check, not the store's

The store checks no hash and no link: a law holds that it keeps the links it is given, even ones that do not link.
Checking a chain needs its hash function, its genesis and its record shape, which belong to the record kind, and a
store that checked would either know every record kind or check one and refuse the rest.

`Fuaran.StreamStore.Bound` checks it, with `Fuaran.Core.OpStream`'s own walker, `ChainShape.walk`, so the rule is
written once. A `Binding<'R>` is the record kind's `ChainShape`, its hash, its `Anchor` (the genesis an empty stream
hangs from, by the stream's name), its `Encode` and `Decode`, and how hard to check: `Admission` on append (`Full`, or
`Off` for a caller writing what the walk would refuse) and `LoadVerification` on read (`Full`, `Tail n`, or `Off`).
`Bound.append` walks the run from the expected head before the store sees it, then makes one store append.
`Bound.read` decodes the window, refuses a record whose place or links are not its row's, and walks it from the
binding's anchor when the window starts at place 1, otherwise from the first row's own link, so a window above a
compaction is still walked.

**`Decode` takes the whole row, which departs from the plan's `string -> 'R`.** A record kind whose stored text leaves
its place and its previous link implicit (a journal line that is a digest and a payload, chained from a genesis bound
to its run, whose place is its line number) cannot rebuild its record from the body alone. Given the row, it takes them
from the row; the binding then checks the record it decoded agrees with the row, so a kind that does carry its own
place and links cannot be stored out of step with them. A shared case binds such a kind and reads the same rows under
another name as a broken link from another genesis.

## D7 — An op stream binds by its own record lines

`Bound.ofStream` binds a `Fuaran.Core.OpStream` stream: the shape is `ChainShape.records`, the hash the stream's own,
the anchor `Anchor.genesis` of its configuration, and a record's body its own JSONL line, written by `Jsonl.tryWrite`
and read by `Jsonl.read`. A stream's row bodies, joined by line feeds, are therefore the stream's file, and
`Jsonl.readVerified` reads them as one: a shared case holds it.

## D8 — The memory store is a pure model in one cell

`MemoryStore.create` keeps one immutable model in one reference cell, and every act is a pure function of the model
and its arguments, answering at once. It is the same code on both hosts. It claims `Keyed`, `Checkpoints`, `Feed` and
`Retire`, declares itself `Volatile`, and claims no `Hold`: one process holds a memory store, so a hold would have
nothing to refuse. Two memory stores share nothing. It passes every law it claims, on both hosts.

**A store's acts may be called from several threads at once**, and the port says so on `Streams`. Every store owes
it, not only this one: of several appends racing one head exactly one lands, a keyed append under one key writes
once, and a read sees one state. The memory store takes each step from one state to the next under one lock, the cell
itself, and each read takes its state under it and reads it outside. Under Fable, with one thread, `lock` runs its
body, so the source is the same on both hosts. The caller's callback is called after the lock is released, never
under it: a callback that acts on the store again, or waits on another thread's act, must not deadlock or hold others
up. A shared case acts again from inside a callback; a .NET case waits inside one for another thread's append.

**The cost of a read is bounded by what it asks.** A stream holds every place from the lowest a compaction left up to
its head, so `Read` finds its rows place by place, at a cost of the range asked. The feed finds its entries position by
position, starting at the first position it still holds. A page therefore costs the entries it answers plus the
positions a compaction or a retire removed between them, each of which a pass through the feed crosses once. It never
costs the length of the feed.

## D9 — The law kit is plain functions, and a law can fail

`Fuaran.StreamStore.Testing` is a list of laws, `Laws.all`, each a name, the capabilities it needs, and a check from a
`Subject` (a store's name, how to make a fresh one, and optionally how to reopen it, open a rival process's handle on
it, and end a process without releasing) to an `Async<Verdict>`. A store runs it with one call, `Laws.run subject`,
from any test framework on either host; the kit references no test framework. A law needing a capability the store does
not claim is `Skipped`, named in the report, and never counted as a pass; `Report.ran`, `.skipped` and `.failed` say
which. A law that raises is `Failed`, with what it had found before it stopped.

Two laws race acts (D8): several appends on one head, and several keyed appends under one key, 64 rounds of four.
They release the acts together through one helper, the same code on both hosts. On .NET `Async.Parallel` starts each
act on a thread-pool thread. Each act waits until all have arrived, or until a moment two milliseconds after the first
arrived, so the acts that are running leave together even on a machine with fewer threads than acts. Under Fable each
act waits out the moment alone, and the acts interleave wherever a store's reply waits. A memory store with no lock
fails both laws in most rounds of every run on .NET, and a .NET case holds that. A store that checks its guard before
a wait and writes after it fails them on both hosts, and those are their broken stores. A store without `Keyed` skips
the second law.

The laws are `Async` because a store may answer later (D5): a kit that read answers at once could not hold such a
store.

Every law is shown able to fail: the suite holds a broken store for each law, a memory store with one act made wrong,
and each fails the law named against it; a case fails when a law has no broken store named against it.

## D10 — Checkpoints, compaction, the feed, the hold and retire

- **Checkpoints** carry the place, the hash of the row they stand at, and a body (the state as of that row). One may be
  saved at any place from 0 to the head of a stream that has been appended, once; `Latest` answers the highest at
  or below a place. On a stream never appended a checkpoint is refused, at 0 as anywhere: there is nothing for it to
  stand for, and the stream is in no list of names. A law holds it.
- **Compaction** needs a checkpoint at its place, and removes the rows at or below it and the checkpoints below it, in
  one step, keeping the head and the stream's name. Compaction with no checkpoint there is refused, because rows
  removed without one could not be rebuilt.
- **Keys** outlive compaction (a retried keyed append must still answer its receipt), and leave with a retired stream.
  They are each stream's own. **A keyed append of no rows** under a fresh key is decided by the head alone, as an empty
  append is: at the head it answers `Appended` with the head, writes nothing and records no key; anywhere else it is
  `Stale`. Nothing landed for the key to name, so a later call under it with rows is still its first. This follows
  Core's keyed batch (fuaran-core#867, its D317 item 5), so a binding over Core and a store answer the same; the first
  cut recorded the key, and fuaran-core#870 corrected it with a law and its broken store. A key already recorded
  answers `Duplicate` whatever the rows.
- **The feed** serves every row of every stream, once, in the order the appends landed, numbered by an `int64`
  position that is never given out twice and never served behind a served position. Rows a compaction or a retire
  removed leave the feed.
- **A hold** is on one stream, refusing another process's appends with `Held` and its reads with an error, until it is
  released or its process ends.
- **Retire** removes a stream whole: rows, checkpoints, keys and its name. A retired stream reads as one never
  appended; retiring a stream never appended answers `Ok`.

## D11 — Durability is declared, and a declaration is held

`Durability` is `Volatile` or `SurvivesRestart`. A store that declares `SurvivesRestart` must give the kit a `Reopen`,
and the durability law reopens it and reads back every stream, checkpoint, key and feed position as it was left. A
store that declares it and gives no `Reopen` fails the law rather than skipping it, so a declaration cannot go
unexamined.

## D12 — The SQLite store

`Fuaran.StreamStore.Sqlite` is the port's first durable store, taken from the UI host's SQLite sink
(`Fuaran.UI.OpStream.Sqlite`: its `SqliteSink` and its connection module) with the UI's record taken out of it. What
the sink did for storage (refusing a duplicate place, comparing a head inside an immediate transaction, the key table,
a batch in one transaction, compaction in one step, telling contention from failure) reads four things of a record,
and those are a row. The sink's own admission and load checks are not taken: they are the binding's (D6). Its copy
stays in the UI host until fuaran#3142 moves the sinks onto this store.

**Layout 2.** One database file holds every stream, in five tables: `stream_rows` (the position, the stream, the
place, the two links and one `body` column, unique by stream and place), `stream_heads` (each appended stream's head),
`stream_keys`, `stream_checkpoints`, and `stream_meta`, which names the layout as `2`. The head is stored, not derived
from the rows: once a compaction removes every row a stream holds, the head must still be the head (D4, D10), and a
checkpoint's hash is kept as given, so it cannot stand in. The tables are `STRICT`, so a value of the wrong type is an
error rather than a quiet conversion. `SqliteStore.createWith` makes them, and the meta row, in one immediate
transaction, after looking again under the write lock: several stores, in one process or several, may open one new
file at the same moment, and the tables are made once. A database holding layout 1 (the UI sink's `op_stream`, with no
`stream_meta`) is refused as `SqliteRefusal.LayoutOne`, and one whose meta table names any other layout as
`SqliteRefusal.Layout`, both before anything is written, the journal mode included: migrating layout 1 is an act of
its own (fuaran#3142), never a side effect of opening. A database other tables share is opened beside them. A database
that is not a file is refused as `Transient`: it would not outlive its connections, and `MemoryStore` is the store for
that. The store asks the open connection, never the connection string, because SQLite reads several spellings of a
database in memory (`:memory:`, `file::memory:`, a `file:` URI with `mode=memory`, with or without a shared cache, the
provider's `Mode=Memory`) and an empty name opens a temporary one. Measured, `PRAGMA database_list` reports an empty
file for `main` under every one of those spellings and the full path for a file, however it was named, so an empty
file is `Transient`, read before anything is written. A test opens every spelling.

**The database must take the write-ahead log.** Once the layout is read, the store asks for the log, and SQLite answers
the mode it adopted. A database that keeps another mode (SQLite answers the old mode when it cannot change it, as for
a database in memory or a file system without the shared memory the log needs) is refused as
`SqliteRefusal.Unavailable`, naming the mode it kept, with the tables unwritten: under the rollback journal a reader
blocks a commit, so the concurrency this record states would not hold, and a commit could meet SQLITE_BUSY, so the
store opens only a database in the log rather than run two regimes. A connection that cannot write at all (a read-only
one) is refused the same way, by the error SQLite raises for the request; a test opens one, and the file is left as it
was.

**One connection per act, one transaction per write.** Every act opens a connection of its own (from the provider's
pool) and closes it before it answers. A write is one `BEGIN IMMEDIATE` transaction: the write lock is taken before the
head is read, so the comparison and the insert are one step, and of several writers on one head, on one handle, on two
handles or in several processes, exactly one lands and every other is refused `Stale` with the head the winner left.
A read is one statement, which SQLite answers from one snapshot. The caller's callback is called after the connection
is closed, outside any transaction or lock, so a callback may write to the store, or open a transaction of its own,
at once. Every value is bound as a parameter; the one formatted value is the busy timeout in a pragma, an int.

**Contention is a typed answer.** Each connection sets `busy_timeout` (five seconds by default, `SqliteSettings`), and
the provider's own retry of a busy statement is bounded by the same figure (its command timeout, in whole seconds). A
writer that finds another's write lock waits for it; when the other commits, it reads the new head and is refused
`Stale`, so a racing loser never sees `Unavailable` while its timeout has time left. A wait that runs out answers
`AppendRefusal.Unavailable` naming the timeout (a checkpoint, compaction or retire answers its error), and nothing was
written: the transaction never began. This departs from the UI sink, which answered a timed-out append `StaleHead`
with the head read again: when the other writer rolled back, that head is the one the caller expected, and a `Stale`
naming the expected head as the actual one is false.

**A failure once the commit is asked for is `Indeterminate`** (D4). Every failure before `COMMIT` (the wait for the
lock, a statement, anything the act raised) is `Unavailable`: the transaction is rolled back, or dies with its
connection, and nothing was written. A failure from `COMMIT` is `Indeterminate`, for an I/O error at the flush may leave
a commit record in the log that a later open recovers. One case is confirmed instead: SQLite answers SQLITE_BUSY from
`COMMIT` when it cannot take the lock a commit needs, and leaves the transaction open with nothing written. The store
answers `Unavailable` there only when the connection confirms a transaction is still open (autocommit off) and its
rollback succeeds; SQLITE_BUSY reported once the transaction has ended is `Indeterminate`. A measured case shows SQLite
leaving the transaction open after SQLITE_BUSY from `COMMIT`, on a rollback-journal database where a reader holds its
lock; under the log, which the store requires, a commit does not wait for readers, so the case is a guard. Once the
commit has returned, the write landed, and a failure closing the connection leaves the answer `Ok`. A save, compaction
or retire says which in its error: "nothing was written", or that the store "cannot say whether the write landed".
An internal seam (`WriteFaults`, visible to the suite and to no caller) fails a write before its commit is asked for,
at the commit (failing without landing, landing and then failing, SQLITE_BUSY on an open transaction and on an ended
one), and once the commit has returned; a test holds each answer, and what the database holds after it.

**The feed's position is assigned inside the write transaction**, by `stream_rows`' `INTEGER PRIMARY KEY
AUTOINCREMENT`. SQLite admits one writer at a time, so positions are assigned in the order the writes commit: a reader
served position `p` has seen every write that committed before the one holding `p`, and any write committing later
takes a position above every position given out so far. No row is ever served behind a served position. A test holds it
with two writers on separate connections and a reader paging the feed while they write. `AUTOINCREMENT`, unlike a
plain rowid or `max(position) + 1`, never gives a position out twice, after a compaction or a retire removes the
highest rows, and after a reopen: SQLite keeps the highest position ever given in its own `sqlite_sequence` table, in
the same transaction. A test removes the highest rows, retires the rest, reopens and appends.

**What a commit promises.** The database is in write-ahead-log mode (readers and the writer do not block each other)
and every connection sets `synchronous = FULL`: the log is flushed to the disk before a commit returns. An answered
append therefore survives the process being killed (a test kills a process between a write and its answer: the keyed
retry answers `Duplicate` with the first receipt, the unkeyed one `Stale`; and one holding an uncommitted write, which
leaves nothing and frees the lock), and survives a power loss, provided the disk and file system honour a flush. It does
not promise that against a disk or controller that acknowledges a flush it has not made, on a network file system
(where the log's shared memory does not work at all), or against damage to the medium. A copy of the database must take
the `-wal` file with it, or be taken after the log is checkpointed. The store declares `SurvivesRestart`, and the
durability law reopens it.

**Text.** Bodies, links, names and keys are SQLite `TEXT`, which it keeps as UTF-8. Measured, through the provider: NUL
anywhere, line feeds, carriage returns, tabs, other control characters, non-ASCII and astral characters all come back
exactly; an unpaired surrogate comes back as U+FFFD. So such text is refused as `Unkeepable` (D3), before any
transaction, and a stream whose name holds one reads as never appended. A test pins the measurement: if SQLite or the
provider ever keeps such text, it goes red and the refusal can be reconsidered.

**Capabilities.** It claims keyed append (the key, checked first under any head, and the rows in one transaction),
checkpoints with compaction (rows at or below and checkpoints below in one transaction, the head and the keys kept),
the feed and retire (every table's rows of the stream in one transaction). It claims no hold: SQLite's locks serve a
transaction, not a stream, and nothing asked for one here. The law kit passes over one handle on each database and over
two handles on one database, every capability it claims, and the hold laws are skipped and named as skipped.

**`SqliteConnections` is public**: the connection string with the command timeout set, opening a connection with the
two pragmas, the write-ahead log, and telling contention from failure. A host that keeps tables of its own beside a
store's (the UI host's DAG sinks, after fuaran#3142) opens them the same way rather than keeping a copy of the code.

## D13 — The file store

`Fuaran.StreamStore.Files` is the port's second durable store, taken from the file journal store of the released
`Fuaran.Program.Server` 0.20.0 (`JournalStore.file`) with the journal's own record taken out of it. What that store
did for storage (one file per run named by a digest, a line of a digest, a tab and a body, written through with one
write and one flush, a torn tail trimmed before the next append and ignored on read, one live process per run by an
exclusive lock file that proves itself) reads nothing of a journal entry, and is kept. Its digest check on read is not
taken: it is the binding's (D6). Its copy stays in that package until fuaran#3144 moves it onto this store.

The journal's line alone cannot meet the port, and what follows is each place it falls short and what the store does
instead. `STABILITY.md` states the resulting form well enough to write a reader from it; the suite's fixtures were
written from that text by a script, not by this store, and read as it says.

**Two row lines in one file.** The plain line is the journal's: 64 lowercase hexadecimal digits, a tab and the body,
with the row's place and previous link implied by where the line stands (the previous link is the hash of the row
before, or the stream's genesis for the first). A row is written as a plain line exactly when that line carries it: its
hash is 64 lowercase hexadecimal digits, its `Prev` is the hash before it, and its body holds no line feed. Any other
row is a full line, `+` and its `Prev`, `Hash` and `Body` split by tabs, each with the backslash, line feed, carriage
return and tab escaped; `+` begins no plain line. So every journal file is a stream, and the laws that any text is kept
and that links are not checked (D3, D6) hold unchanged. A body may be any text the file can keep, NUL and every control
character included.

**Every row or none, across a kill.** A journal accepts the first lines of a batch a kill cut short; the port does not
(D4). A batch of two rows or more is framed: an opening line, `#` and the count, then the rows, then a closing line,
`#`. A reader ignores a frame the file ends inside, whole, and the next append cuts it off. A single row needs no
frame, and a journal file holds none, so each of its lines stands alone. The count in the opening line would be enough
to find a frame's end; the closing line is written as well, for this reason: with the count alone, the end is inferred, and an opening
line whose count was damaged upward turns the whole rows after it into what looks like a frame the file ends inside,
which the next append would then cut off, destroying rows that were answered. With the end written, an unclosed frame
at the end of the file is only what a write cut short leaves, and a count that disagrees with its closing line is
damage. It costs two bytes a batch. A test cuts a file at every byte of its last append (a framed batch, a single plain
row and a single full row): every cut reads as the stream before the append or with all of it, and the next append
lands after the whole rows. A journal reader that knows only plain lines does not read a file holding a frame or a full
line; `STABILITY.md` says so.

**Names.** Files are named by the SHA-256 of the stream's name, so `Names` cannot be read from them. The name is kept
in a name file beside the rows, written and flushed before the stream's first append; retire removes the rows first and
the name last, so a retire cut short leaves a name with no rows, which is no stream, as is a name with an empty rows
file or one holding only a torn tail. A rows file with no name file (a directory a journal store wrote) is named by
`FileSettings.NameOf`, from its first row's body; where that is not given or answers nothing, `Names` is an error naming
the file, so a stream is never left out silently. A name file whose content is not the name of its rows' file is an
error too. Two names that differ only in an unpaired surrogate would share a UTF-8 form, U+FFFD, and so a file: such a
name, like such a body or link, is refused as `Unkeepable` before any file is touched (D3), and a read of it answers as
a stream never appended, touching nothing.

**The genesis** is `FileSettings.Genesis`, from a stream's name to a string, used only as the `Prev` of a plain first
line, written or read. The store checks no digest: tampering with a body is found by the binding, which walks the
chain (a test reads a tampered journal through one and is refused at the changed row), and structural damage by the
store. A plain first line read with no genesis given is damage.

**Damage is an error, never a repair.** Every line that is not the torn tail and is not a line of the form, or stands
where the form puts no such line, is an error naming the file and the line, on read, on a head and on an append, which
answers `Unavailable` with that reason and writes nothing. The suite holds a line of NUL bytes, an empty line, a short
line ended by a line feed, a frame whose count runs past its end followed by more lines, frames opened inside frames,
closed where none is open and of one row, unknown escapes and field counts, uppercase digits, and bytes that are not
UTF-8; the file is unchanged after each.

**The head** needs the row count, which only reading the file gives. It is cached on the hold, with the length of the
file it was read from: it is used only while this process holds the stream and the file's length is that length, it is
forgotten before every write and set again only once the write has been flushed, and it goes with the hold. After any
failed write or flush the next act reads the file again.

**A failed write or flush is cut back.** The store cuts the file back to its length before the append and flushes the
cut: if that succeeds the answer is `Unavailable` and nothing was written; if not, the answer is `Indeterminate` (D4),
and the next read finds what the file holds, the batch whole or not at all, since a cut-short batch is a torn tail. A cut
of a torn tail that fails before the write refuses the append `Unavailable`. An internal seam (`FileFaults`, visible to
the suite and to no caller) fails the open, the write (after half its bytes), the flush (after the bytes reached the
file) and the cut; a test holds each answer, and what the file holds after it. The same seam counts one open, one write
and one flush of the rows file for a batch, and one cut more after a torn tail.

**No released-run mark.** The journal store keeps a mark of a run released by this process and refuses an append to it
until it is read again, because its appends carried no expected head. Here every append carries one, and the head
guard does that work: after a release, another process may take the stream and append, and the first process's append
is refused `Held` while the other holds it and `Stale` once it has let go. A test runs exactly that across two real
processes.

**The hold.** A process holds a stream by opening `<stem>.lock` exclusively and proves the hold by a second exclusive
open of its own, which must be refused, so a file system or runtime that gives no exclusive lock is refused
`Unavailable` rather than trusted (a test sets the runtime's switch that turns its advisory locks off, in a child
process, on Linux). The hold is shared by every handle in a process, through one table keyed by the lock file's full
path, and every act on a stream runs under it, one at a time in the process: the comparison of the head and the write
are one step, so of several appends racing one head on one handle, on two handles or in two processes, exactly one
lands. Another process's appends are refused `Held` and its reads and heads with an error naming the stream, before
anything is read or written. The measured platform facts are kept from the journal store: on Windows the lock file is
opened sharing only deletion, the system removes it when the handle closes, a kill included, and an open that meets a
file being removed is retried a bounded number of times; on Linux and macOS the runtime takes
`flock(LOCK_EX | LOCK_NB)`, a refusal is the `IOException` carrying `EWOULDBLOCK` (11 on Linux, 35 on macOS), and on
Linux the holder reads its own descriptor table (`/proc/self/fd`) to see where the lock file is named now, removes it
when it gives the hold up, and leaves a killed holder's file for the next holder to take. Before each act the hold is
checked to still guard its stream (the lock file still where it was taken, and on Linux the descriptor still naming
it): a directory removed or moved under a live hold leaves one that guards nothing, and the act is refused
`Unavailable` and the hold given up, so nothing is ever written under it; a release or a retire after it makes no
directory, and a later act takes a hold afresh. Windows refuses the move; a test holds both. A process holds at most 4,096 streams at once
and refuses another `Unavailable` until it releases one. macOS runs the Linux mechanism and is not measured: no runner
covers it, and nothing is claimed for it.

The kit's `Rival` and `Abandon` need another holder. An internal seam gives a second hold table, which stands for a
second process (an abandon closes its lock files without removing them, as a kill does), and the suite also runs the
hold laws and the durability law with every handle in a child process of its own (a rival a second child, an abandon a
kill), besides the cases the journal store's process tests held: a second live process refused with nothing written,
a killed holder blocking no one, a release another process takes up, a retire in another process, and two processes
racing for one stream, where one lands and the other is `Held`, round after round. The negative race case forces its
collision through a seam between the comparison and the write, never relying on the number of cores: with the hold's
order switched off both racers answer `Ok` and an answered row is lost; with it, one lands and one is `Stale`.

**What a read leaves.** `Names` takes no hold and reads only the first whole row of each rows file. Every other act
takes the hold, so a read or head of a stream that does not exist makes the directory if it is absent and leaves the
lock file while this process holds the stream, and nothing else: no rows file and no name file, so it names no stream.
A release removes the lock file (on Windows and Linux). A retire of a stream in a directory that is not there answers
`Ok` and makes nothing. Callbacks run after every lock is released, so a callback may act on the stream at once.

**What an answered append survives, and a known limit.** The rows file is flushed to the disk before an append
answers, and the name file before a stream's first rows are written; the directory that names them is not synced. An
answered append therefore survives the process being killed at any point, on every system, since a kill leaves what
the store wrote with the operating system. It survives a power loss for a stream whose files' directory entries are
already on the disk, provided the disk and file system honour a flush. It is not promised to survive a power loss soon
after a stream's first append: on Linux a file's contents can reach the disk while its new directory entry does not, so
the whole stream, rows and name, can be lost. A retire is not promised either: a power loss soon after it can bring the
stream back as it was. Neither can follow a kill. Windows is not measured. The store does no directory sync after it
makes or removes a file; this is recorded as a known limit, not done here.

**Capabilities.** It claims the hold and retire (the rows, then the name, then the hold given up), and declares
`SurvivesRestart`: an answered append has been flushed to the disk, with the limit above. It claims no keyed append, checkpoints or feed: the
journal store had none, and nothing asked for them here. The law kit passes over one handle on each directory, over two
handles on one directory in one process, and, for the hold and durability laws, with every handle in a child process;
the keyed, checkpoint and feed laws are skipped and named as skipped.

## D14 — The memory store is the reference, proved against a model

fuaran-core#872. The memory store is the reference store, and its behaviour is held to an F\* model,
`proofs/StreamStoreModel.fst`, written from `MemoryModel` clause for clause: the same state, the same acts in the same
order of tests, the same answers. Every other store answers to the law kit, and the model, wrapped as a store, passes
the kit; so a law the model could not meet would be a defect of the law or of the model, never something to skip.

**What is proved, and what is not.** The claims ladder, `proofs.json`, says it row by row. The model proves the six
clauses of the reference (an append at the head lands every row in order; one at another head writes nothing and names
the head held; a stored row never changes until a compaction or a retire removes it, over any sequence of acts; a key
stores once and answers its first receipt again; a compaction keeps the head and the keys; the feed never serves an
entry behind one it has served, every entry a later read serves at or behind that position being the same entry, the
same stream and the same whole row, already in the feed), and beside them that a read loses nothing (an entry the feed
holds after a position is served by a long enough read, and a reader paging on from the last position it was served
misses no row still held), that an act touches no other stream, that a refusal leaves the whole state equal, that a
keyed append of no rows leaves its key fresh, that a key outlives a compaction and leaves with a retire, and that no
feed position is given to a second slot. The feed's theorems rest on one invariant of every reachable state, which ties
the feed to the streams both ways: a slot is in the feed exactly when its stream records that position for that place
and holds a row there, and every held row has exactly one slot. That the shipped memory store is the model is tested,
by a differential over generated sequences of acts on .NET and under Fable, never proved.

**What the model leaves out.** Text is opaque: a stream's name, a key, a hash and a body are one type with equality and
nothing else, and the order names are answered in is a parameter of one read. Places and positions are unbounded
integers. Each map is a list. A hold and a restart are not modelled (the memory store claims neither), and concurrency
is not modelled beyond each act being whole, which the store's lock gives and the kit's racing laws exercise.

**How the leg is held.** The leg is the proof kit's custard leg, pinned by one release asset and its sha256
(`proofs/proofs-kit.json`); the prover writes `proofs/oracle/`, which is held byte for byte and built as generated, so
`Directory.Build.props` exempts that one project (`Custard`) from central package management and from packing, and
holds its FSharp.Core to the repository's. No kit file is copied: `copies.json` declares none, by the kit's rule. The
leg runs as `run.ps1`'s `proofs` stage and as its own CI job on Linux; a run without it names it as skipped.
