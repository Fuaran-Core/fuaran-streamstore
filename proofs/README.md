# The proof leg

The stream store's reference behaviour is held to an F\* model, `StreamStoreModel.fst`: the memory store's state (a
lane per stream with its head, rows, keys, checkpoints and each row's feed position; the feed by position; the last
position given out) and its acts, append, keyed append, checkpoint save and compaction, retire, and the reads beside
them, clause for clause as `src/Fuaran.StreamStore/Memory.fs` takes them. What it proves, what is only tested, what is
assumed and what is policy is the claims ladder, [`../proofs.json`](../proofs.json), one row per claim, held to this
tree by the `Proofs.Ladder` test family.

## How the leg runs

`pwsh ./proofs/check.ps1` is the leg; `pwsh ./run.ps1` runs it as its `proofs` stage. The leg is the Fuaran.Core proof
kit, on its **custard** leg: `proofs-kit.json` pins ONE release asset of that kit by sha256, `check.ps1` (copied once
from the kit's template and edited at its three declarations) downloads it into the gitignored `.kit/`, refuses any
other bytes, unpacks it fresh and runs the kit's engine from it. The engine installs the pinned prover (F\*
`v2026.10.11`, Z3 4.13.3, hash-pinned per operating system) under the gitignored `.fstar/v2026.10.11/`, then:

1. **Checks** the model from a cold cache, under `--z3rlimit 40 --quake 3 --report_assumes error`, and measures it
   against its declared budget in `modules.json`. `-Runs 3` (`run.ps1 -ProofRuns 3`) repeats it; `-Strict` makes an
   incomplete budget declaration red.
2. **Extracts** the model in one Custard run (`--codegen FSharp --custard_split`), and holds `oracle/` byte for byte to
   what the prover writes: `StreamStoreModel.fs`, the support library `FStarCustard.fs` and `Custard.fsproj`, and
   nothing else. `oracle/` is never edited and never formatted; a model edit without `-Extract` is a red leg. The
   oracle project is built as generated and checked for independence: it reaches FSharp.Core, `Prims` and its own
   modules, and no production code, so a differential can never compare production with itself.
3. **The Fable side** (`../tests/Fuaran.StreamStore.Tests/Fable/`): the leg cuts the stand-in for the support library
   from the generated file, holds it byte for byte, transpiles the project with the repository's `fable` tool and runs
   its runner under Node, which checks a few of the model's answers outright.
4. **The host step**: `dotnet run --project tests/Fuaran.StreamStore.Tests -- --filter <family>` for `Proofs.Oracle`
   (the differential: the extracted model beside the shipped memory store over generated sequences of acts, the tally
   of answers met, and a model broken on purpose that it must refuse), `Proofs.Laws` (the law kit over the extracted
   model wrapped as a store) and `Proofs.Ladder` (the ladder held to the tree).

The differential and the laws also run under Fable, with the rest of the shared suite, from
`../tests/Fuaran.StreamStore.Tests/Node/` (`run.ps1`'s `fable` stage). That is a test host, which may reach
production; the Fable oracle directory above may not.

## What is in the model

Text of every kind, a stream's name, a key, a hash, a body, is one type with equality and nothing else, so no theorem
can depend on what a text says; the order the names are answered in is a parameter of `names` alone. Places and feed
positions are unbounded integers. Each map of the memory store is a list in the model, kept in the order the store
would walk it. An invariant of reachable states, `inv`, holds of the empty state and is kept by every act, and carries
what the reads rely on: the feed's positions strictly ascend, each within the counter (`wf`, its feed half); a
stream's rows sit at strictly ascending places, none above its head, with one recorded position per row; and the feed
and the lanes agree both ways, a slot (position, stream, place) being in the feed exactly when that stream records that
position for that place, so every slot stands on a row its stream holds and every held row has exactly one slot. An
act's next state is the model's answer on success and the same state on a refusal, as the memory store's single lock
takes it, and `run` takes a sequence of acts one at a time, so the theorems that speak of any sequence of acts (a
stored row never changes, a key keeps its first receipt, no position is reused, the feed never serves behind itself)
are stated over that.

The feed's two theorems are about the entries a read serves, the position, the stream and the whole row, not only
about the feed's slots. `feed_never_behind`: once a read has served an entry at a position, every entry a later read
serves at or behind it, after any acts, was in the feed already as that same entry; a row appended later, at a place a
compaction or a retire emptied included, is served only after it. `feed_read_complete`, `feed_read_prefix`,
`feed_read_no_gap` and `held_row_served`: a read loses nothing, so a reader that pages on from the last position it was
served misses no row the store still holds. Slot-level facts alone would not say this: a retire or a compaction that
left its slots in the feed still satisfies `positions_never_reused`, and is refused by `inv_retire` and
`inv_compact`.

What the model does NOT model is in the ladder's `assumed` rows: a hold and a restart, which the memory store does not
claim; concurrency, beyond each act being whole; and integer width.

## Budgets

`modules.json` declares the model's cold-run budget, seeded at two times the slowest cold run observed and floored at
twenty seconds. The leg prints the measurement beside the budget on its green line; an overshoot is a recorded cost
finding, never a red leg. A check that finishes in under a second is refused as a probable read of a warm cache.

## Without the prover

`pwsh ./run.ps1 -SkipProofs` runs every other stage and prints the proof stage as SKIPPED by name; a run that skips it
is not a proof-leg green. The leg fetches the pinned prover itself when `.fstar/` does not hold it, and `FSTAR_HOME`
names a prover installed elsewhere.

## Changing the model

Edit `StreamStoreModel.fst`, then `pwsh ./proofs/check.ps1 -Extract` to rewrite `oracle/` and the Fable stand-in, and
commit them with the model. A new lemma needs a row in `../proofs.json`, or `Proofs.Ladder` is red. Moving to a newer
kit is moving the pin in `proofs-kit.json`.
