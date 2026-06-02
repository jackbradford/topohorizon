# How does our pregen compare to Distant Horizons'?

**Status**: written 2026-06-01, in answer to: "does DH have the same
issue with very long pre-gen times?"

Short version: **yes, both mods have long pregens at large scales, but
DH is ~3-4× faster at full quality and 20-30× faster at reduced
quality** because of three structural advantages MC has that VS
doesn't. Same order of magnitude at the high end; same overnight-job
class of problem. Numbers here are estimates from community reports,
not measured benchmarks.

## What DH does differently

| Lever | DH | Us |
|---|---|---|
| Worldgen parallelism | MC's worldgen is refactored for multi-thread chunk gen; DH exposes a "Number of Worldgen Threads" slider that actually scales near-linearly up to 8+ threads | VS holds internal locks across worldgen (rock strata, deposits, tree placement). More peeks ≠ more throughput; sweet spot at 64 in flight, higher made it *slower* in our 520-peek experiment. |
| Staged generation | UI dropdown: "Surface", "Surface Features", "Biome Only", "Full". Each stage drops more work for more speed. Lossy but tunable. | Hard-coded `UntilPass=Vegetation`. We have `TerrainFeatures` available as a one-line code change (see lever 2 in `doc/pregen-throughput.md`) but haven't tried it. |
| Cheap partial reads | DH can ask MC "just give me the heightmap and biome" without running structures/features. Several stages bypassed entirely. | `PeekChunkColumn` runs the full pipeline up to the requested pass. No "just give me X" partial. |
| External pre-gen | DH community typically uses **Chunky** (a separate MC pregen mod) to pre-load chunks; DH ingests them passively. The hard pregen happens outside DH. | No equivalent in the VS ecosystem (that we know of). `/topohorizon pregen` IS the external pre-gen tool. |

## Rough scale comparison

Community reports for DH; measured numbers for us:

| Scale | DH full quality | DH reduced quality | Our `pregen` |
|---|---|---|---|
| Small (8k chunks, ~512 block radius) | minutes | seconds | ~45 min |
| Medium (32k chunks, ~1k block radius) | ~1 hour | ~5 min | ~3 hours |
| Portland-class (270k chunks, ~8k block radius) | ~6–10 hours | ~30–60 min | **~24 hours** (3.1 c/s measured) |
| Continental (>1M chunks) | overnight or external Chunky | hours | unrealistic without TerrainFeatures fallback |

So at Portland scale we're **~3-4× slower than DH full quality**, and
**~20-30× slower than DH reduced quality**. Same order of magnitude at
the high end; they have a much cheaper escape hatch via the staged-gen
dropdown.

## Why the gap exists

**Two reasons, only one of which we can close.**

1. **MC's worldgen parallelizes.** Mojang refactored it to. VS's doesn't,
   and that's not our project. This is structural — no mod can fix it.
2. **DH chose lossy speed levers as first-class options.** We could
   expose a similar config (`LodPregenUntilPass` flag) with a ~one-line
   change. We'd lose trees in distant LOD but go from ~3 c/s to ~15-20
   c/s. That'd cut our 24-hour Portland pregen to ~4 hours.

## The honest community pattern

For both mods, the **practical answer to "I want to pregen a huge area"**
is the same:

- **DH**: run Chunky (or BlueMap pregen, or a server console command)
  overnight to pre-load chunks; let DH consume them. Don't lean on DH's
  own pre-gen for very large radii.
- **Us**: run `/topohorizon pregen` overnight. There is no equivalent
  external tool, but the command itself is the "external" pre-gen step
  you do once per world.

So **the very-long-pregen problem isn't unique to us** — it's the
universal LOD-mod problem. DH solved it by (a) MC having better
parallelism and (b) shipping aggressive lossy fast-paths. We have (b)
available as an unused lever.

## What this suggests

If overnight pregen starts feeling actually inconvenient, the
right move is probably:

1. **Add a `LodPregenUntilPass` config**, defaulting to `Vegetation`
   for quality but allowing `TerrainFeatures` for speed. Run the fast
   pregen first to get coverage, then optionally a follow-up Vegetation
   pass on chunks within the inner ring where trees actually matter.
2. **Document the tradeoff** in `doc/pregen-throughput.md` with
   measured before/after rates.

That would put us in the same league as DH's reduced-quality mode. The
full-quality gap is fundamental VS-worldgen-architecture and not
fixable from our side.

## See also

- `doc/pregen-throughput.md` — why we run at 3.1 c/s and the four
  levers to push it higher (lever 2 is the TerrainFeatures switch).
- `doc/notes.lod-storage.md` — disk footprint comparison vs. DH's
  SQLite, also similar at scale.
- `doc/notes.client-cache-tradeoffs.md` — the *other* axis where DH
  and we differ (client-side persistence, which is independent of
  pregen speed).
