# Stability

The version record of `Fuaran.StreamStore`, `Fuaran.StreamStore.Bound` and `Fuaran.StreamStore.Testing`. The three
packages ship together, at the one `<Version>` in `Directory.Build.props`. Newest first.

## How a change moves the version

The public surface is every public type and module of the three packages.

- **A new case of a closed union** (`AppendRefusal`, `Durability`, `KeyedOutcome`, `BoundRefusal`, `BoundFault`,
  `Capability`, `Verdict`) breaks every exhaustive match over it, and **a new field of a record** breaks every
  construction of it. Both are breaking, though both are additions, and move the minor version while these packages
  are on 0.x. `Streams` and the capability records are records a store builds, so a field added to any of them is
  breaking for every store.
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

- **The port** (`Fuaran.StreamStore`): `Row`, `Head`, `AppendRefusal`, `Durability`, the five base acts in `Streams`,
  the capabilities `Keyed`, `Checkpoints`, `Feed`, `Hold` and `Retire`, the opaque `StreamStore` with its `with…`
  functions and accessors, `Reply` with its synchronous (`tryNow`) and `Async` (`toAsync`, `ofAsync`) adapters, and
  `MemoryStore`.
- **The binding** (`Fuaran.StreamStore.Bound`): `Binding`, `Admission`, `LoadVerification`, `BoundRefusal`,
  `BoundFault`, and `Bound.append`, `.read`, `.anchorOf` and `.ofStream`.
- **The law kit** (`Fuaran.StreamStore.Testing`): `Subject`, `Capability`, `Law`, `Verdict`, `Report`, and the
  35 laws in `Laws.all`, run by `Laws.run`, two of them racing acts on real threads on .NET (D9).

Dependencies: FSharp.Core 10.1.300; the binding adds Fuaran.Core.OpStream 0.48.0.
