# The file store's fixtures

Each directory is a directory of the file store holding one stream, and `<fixture>.expected.json` beside it says what
it reads as: the stream's name, the settings it is read with (`standard`, or `journal`: the genesis and naming of a
journal chained from its run) and its rows. The suite reads each one through the store and compares (`FormTests`).

Five of them (`whole`, `framed`, `full`, `torn`, `tampered`) were written by a short script from the form as
`STABILITY.md` states it, not by this repository's writer, so they check the reader against the text:

- `whole`: four single rows, the first a full line (it has no genesis to hang from) and the rest plain lines.
- `framed`: a single row, then a batch of three rows, then a batch of two, each batch framed.
- `full`: rows no plain line can carry (links that are not digests, a broken link, bodies holding line feeds,
  carriage returns, tabs and backslashes, an empty link), escaped into full lines; its last row is a plain line after
  an empty hash.
- `torn`: two single rows, then a batch of three cut off after its second row, as a kill leaves it. It reads as the
  two rows; the cut batch is the torn tail.
- `tampered`: three entries of a journal chained from its run (`tampered-run`), one entry's body changed after it was
  written. The store reads it as it is (it checks no digest); a binding that walks the journal's chain refuses it at
  row 2.

`program` was not written by this repository. It is the file the released `Fuaran.Program.Server` 0.20.0 package
writes, made once on 2026-12-16 by a short program outside this repository that restored that version from nuget.org
and, with `JournalStore.file` over an empty directory and the run id `fixture-run-0001`, appended a batch of two
entries, then three single entries, read the run back and released it (the release appends the sixth entry). The file
is committed as the package wrote it, 1028 bytes, with no name file beside it: that store keeps no names, so the store
here names the run from its first entry's `invocation` field. Its rows are checked against the journal's own chain
(each digest the SHA-256 of the digest before it, a line feed and the body, from a genesis that is the SHA-256 of
`fuaran-journal-v1`, a line feed and the run id), and the store's writer, given the same rows one at a time, writes
the same bytes.
