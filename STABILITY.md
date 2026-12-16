# Stability

The version record of `Fuaran.StreamStore`, `Fuaran.StreamStore.Bound`, `Fuaran.StreamStore.Files`,
`Fuaran.StreamStore.Sqlite` and `Fuaran.StreamStore.Testing`. The five packages ship together, at the one `<Version>` in
`Directory.Build.props`. Newest first.

## How a change moves the version

The public surface is every public type and module of the five packages.

- **A new case of a closed union** (`AppendRefusal`, `Durability`, `KeyedOutcome`, `BoundRefusal`, `BoundFault`,
  `Capability`, `Verdict`, `SqliteRefusal`) breaks every exhaustive match over it, and **a new field of a record**
  breaks every construction of it. Both are breaking, though both are additions, and move the minor version while these
  packages are on 0.x. `SqliteSettings` and `FileSettings` are records a caller builds. `Streams` and the capability records are records a
  store builds, so a field added to any of them is breaking for every store.
- **A change to the SQLite store's layout** changes every database it has written: a new layout number in
  `stream_meta`, a refusal by name of the old one, and the act that migrates it, in one release (D12).
- **A change to the file store's form** (below) changes every directory it has written, and every reader written to
  this text: breaking, recorded in `DECISIONS.md`, with the form's new reading of every file the old form wrote.
- **A new capability** is additive: the store is opaque, its capability slots are internal, and a new slot is a new
  `with…` function and a new accessor beside the existing ones (DECISIONS D2).
- **A new law in the kit** is additive to the kit's surface, and may fail a store that passed before: it is recorded
  here and in `DECISIONS.md` with what it asks.
- **A change to what an act answers for an input it already accepted** changes every caller: breaking, and recorded in
  `DECISIONS.md`.
- **A correction** brings the implementation to what its documentation already said, with the public surface unchanged
  name for name: a fix, which moves the patch version.
- **A new function beside the existing ones** is additive.

A draft slot (untagged, unpublished) carries an additive change without moving its number; a change of a higher class
than the slot already holds advances it.

## 0.1.0

A draft: not yet tagged or published. The first cut, by fuaran-core#869. It holds:

- **The port** (`Fuaran.StreamStore`): `Row`, `Head`, `AppendRefusal` (its `Unkeepable` and `Indeterminate` cases
  by fuaran-core#870, and `Unavailable` now answered only when nothing can have been committed: DECISIONS D4),
  `Durability`, the five base acts in `Streams`,
  the capabilities `Keyed`, `Checkpoints`, `Feed`, `Hold` and `Retire`, the opaque `StreamStore` with its `with…`
  functions and accessors, `Reply` with its synchronous (`tryNow`) and `Async` (`toAsync`, `ofAsync`) adapters, and
  `MemoryStore`.
- **The binding** (`Fuaran.StreamStore.Bound`): `Binding`, `Admission`, `LoadVerification`, `BoundRefusal`,
  `BoundFault`, and `Bound.append`, `.read`, `.anchorOf` and `.ofStream`.
- **The SQLite store** (`Fuaran.StreamStore.Sqlite`, .NET only), by fuaran-core#870: `SqliteStore.create`,
  `.createWith` and `.layout`, `SqliteRefusal`, `SqliteSettings`, and the `SqliteConnections` module (D12). Layout 2.
- **The file store** (`Fuaran.StreamStore.Files`, .NET only), by fuaran-core#871: `FileStore.create`, `.createWith`
  and `.stemOf`, the file extensions `DataExtension`, `NameExtension` and `LockExtension`, and `FileSettings` (D13). It
  claims the hold and retire and declares `SurvivesRestart`. Its form is below. Its hold is measured on Windows and on
  Linux; macOS runs the Linux mechanism and is **not measured**: nothing is claimed for it.
- **The law kit** (`Fuaran.StreamStore.Testing`): `Subject`, `Capability`, `Law`, `Verdict`, `Report`, and the
  36 laws in `Laws.all`, run by `Laws.run`, two of them racing acts on real threads on .NET (D9). fuaran-core#870 added
  two: a keyed append of no rows leaves its key fresh (D10), and text a store cannot keep is refused, never changed
  (D3).

Dependencies: FSharp.Core 10.1.300; the binding adds Fuaran.Core.OpStream 0.48.0; the SQLite store adds
Microsoft.Data.Sqlite 10.0.11; the file store adds nothing but the port.

The memory store's behaviour is proved against a model by fuaran-core#872 (`proofs/`, `proofs.json`, DECISIONS D14).
That adds no package and changes no public surface: the model, its extraction and the differential are test code, and
the generated oracle project is never packed.

## The file store's form

The form every `Fuaran.StreamStore.Files` 0.1.0 directory is in, stated so that a reader or writer can be written from
this text alone (D13). The committed fixtures under `tests/Fuaran.StreamStore.Files.Tests/fixtures/` were written by a
script from it, and read as it says.

**The directory.** A stream named `N` has up to three files, all named by its stem: the SHA-256 of `N`'s UTF-8 bytes,
in 64 lowercase hexadecimal digits.

- `<stem>.journal`: the stream's rows, in the lines below.
- `<stem>.name`: `N`'s UTF-8 bytes, nothing else (no line feed). Written and flushed before the stream's first rows.
  A name file whose content's SHA-256 is not the stem is an error.
- `<stem>.lock`: the hold. A process holds the stream while it has this file open exclusively (below); its content is
  nothing and means nothing.

No other file is the store's. A name is never written that holds an unpaired surrogate (it has no UTF-8 form): such a
name is refused before any file is touched.

**The rows file.** UTF-8 text, a sequence of lines, each ended by a line feed (0x0A). A line is one of four kinds,
told apart by its first character:

| First character | Kind | Text |
|---|---|---|
| `0`-`9`, `a`-`f` | **plain row** | 64 lowercase hexadecimal digits (the row's `Hash`), a tab (0x09), then the `Body` to the end of the line |
| `+` | **full row** | `+`, then three fields split by tabs: `Prev`, `Hash`, `Body`, each escaped |
| `#` and digits | **opening** | `#`, then a count of rows in decimal, at least 2, with no leading zero |
| `#` alone | **closing** | `#` and nothing more |

A full row's fields are escaped: a backslash is `\\`, a line feed `\n`, a carriage return `\r`, a tab `\t`; no other
escape exists, and a backslash followed by anything else, or ending a field, is damage. Any other character stands for
itself.

A row's `Seq` is its place among the rows of the file, counting from 1; it is never written. A plain row's `Prev` is
not written either: it is the `Hash` of the row before it, or, for the first row, the stream's **genesis**, a string the
reader is given for the stream's name (the store's `FileSettings.Genesis`). A plain first row read with no genesis given
is damage.

A writer writes a row as a plain row when, and only when, a genesis or a row is before it whose hash is the row's
`Prev`, the row's `Hash` is 64 lowercase hexadecimal digits, and its `Body` holds no line feed; otherwise as a full row.
A reader accepts either wherever it stands.

**Batches.** One append is one batch. A batch of one row is that row's line. A batch of two rows or more is an opening
line naming the count, the rows' lines, and a closing line. A frame holds only row lines, exactly as many as it names.

**The torn tail.** The bytes after the last line feed, and a frame whose opening line has been read but whose closing
line has not, when every line in it is a row line and the file ends before the frame is closed or overfills, are the
torn tail: what a write cut short by a kill or a power loss leaves. A reader ignores it: the stream is the rows before
it. The next writer cuts the file back to the end of the last whole line or frame, flushes the cut, and writes after it.

**Damage.** Every other departure from this form is damage: an empty line, a line that begins with any other
character, a plain row whose first 64 characters are not lowercase hexadecimal or are not followed by a tab, a full row
without exactly three fields, an unknown escape, bytes that are not UTF-8, an opening inside a frame, a closing with no
frame open, a closing before the frame holds its count, a row after it holds its count. A reader refuses damage, naming
the file and the line (counting from 1), and repairs nothing; a writer writes nothing to a damaged file.

**Writing.** The rows file is opened written through and unbuffered, the batch is written in one write and flushed to
the disk once. A write or flush that fails is cut back to the length before it and the cut flushed. The name file is
flushed before a stream's first rows are written. The directory is never synced: an answered append survives a killed
process, and a power loss only for a stream whose files' directory entries are already on the disk (on a disk that
honours a flush). On Linux a power loss soon after a stream's first append can lose the whole stream, and one soon after
a retire can bring the stream back. Windows is not measured. This is a known limit of 0.1.0 (DECISIONS.md D13).

**The hold.** A process holds a stream by opening its lock file exclusively, and proves it by a second exclusive open of
its own, which must be refused. On Windows the open shares only deletion and removes the file when it closes (a kill
included). On Linux and macOS the runtime takes `flock(LOCK_EX | LOCK_NB)`; on Linux the holder's own descriptor table
(`/proc/self/fd`) says where the file is named now, a holder that gives the hold up removes the file it names, and a
killed holder's file stays for the next holder to take. macOS is not measured.

**What other readers make of it.** A journal whose lines are a digest, a tab and the body, chained from a genesis bound
to its run, is a directory in this form with no name files and only plain rows: this store reads it, given the genesis
and a way to name a run from its first entry. The converse does not hold: a reader that knows only plain lines (the
journal stores of `Fuaran.Program.Server` up to 0.20.0, among them) does not read a file holding a framed batch or a full
row.
