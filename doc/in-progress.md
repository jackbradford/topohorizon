# In progress — resume here

**Paused: 2026-05-29.** Working on **Milestone 2 (DH-faithful voxel LOD)**.
Phases M2.1–M2.4 are complete and validated in-game. **M2.5a-i (server
data path) is committed as `91173a1` but NOT yet validated in-game.** The
next action is deploy + validation, then **M2.5a-ii** (transport + render).

Full roadmap and architecture: `doc/planning.full-lod-horizon.md`.

## Pending: deploy + validate M2.5a-i

### Deploy (server-only — no GPU / no network changes in 5a-i)

The build is already staged at `/tmp/TopoHorizon_v0.1.0-dev.zip` (commit
`91173a1`).

```bash
cp /tmp/TopoHorizon_v0.1.0-dev.zip ~/.config/vs-worlds/portland/Mods/ \
  && rm -rf ~/.config/vs-worlds/portland/Cache/unpack/TopoHorizon*
# restart VintagestoryServer
```

### Validate in-game

Run `/topohorizon m2store` a few times after restart. Expect:

- **`column store: N chunks total`** — climbs over time as the ring
  regenerates columns (it now gates on the column store, not the M1
  summary store). **Near ring fills in minutes; full radius is a
  hours-long one-time refill** (columns are new data; M1 summaries are
  untouched).
- **`serialize round-trip OK`** on the caller's chunk — confirms the disk
  / wire format is correct (this format is reused for M2.5a-ii's wire).
- A new **`columns/` subdir** under the world save (`~/.config/vs-worlds/
  portland/topo-horizon/<saveUUID>/columns/`) with `r.<rx>.<rz>.lodcol`
  region files appearing.
- On world save, the server log shows **"column store flushed"**.

### Known costs (expected, not bugs)

- One-time ring re-peek for the column refill. Bump
  `lodGenChunksPerSec` in `topohorizon.json` if you want it faster than
  the default 10/sec.
- The `columns/` store grows to **GB-scale at full radius** — it's the
  detail-0 source of truth. Expected (per architecture §2).
- ~6 ms extraction per peeked chunk on the main thread. M2.5b moves it
  off-thread (and adds the coarse-level cache).

## Next: M2.5a-ii (transport + render)

After M2.5a-i validates clean, implement:

1. **`LodColumnBatch` network message** — `repeated LodColumnGridMsg`
   (`LodColumnGridMsg` is already defined in
   `src/LodColumnSerialization.cs`). Register a channel + client handler.
2. **Server streaming.** For each connected player, walk their LOD range,
   compute per-chunk **detail by distance** (reuse the M2.4
   `DetailForDistance` logic; move it server-side),
   `LodColumnDownsampler.DownsampleTo(detail)` the stored detail-0 grid,
   batch <1 MB + distance-prioritized push (extend the Phase 6 push).
   Per-player sent-detail tracking + re-eval on the rescan so chunks
   refine as the player approaches.
3. **Client column store.** Receive `LodColumnBatch`; `Dictionary<(int,
   int), LodColumnGrid>`; replace on update.
4. **`VoxelLodRenderer` swap.** Read from the received-grid store instead
   of client-extracting; **restore the near cutoff** so boxes render only
   past real chunks (no more depth-bias overlay); evict far; reuse the
   M2.3/M2.4 mesher + per-tile framework + frustum cull (incl. the
   degenerate-far-plane skip).

Both server and client redeploy required for M2.5a-ii. Touches the GPU
again — same safety drill as M2.3/M2.4 (`dmesg -w` open, abort on any
`amdgpu` page fault). Bound geometry by the per-distance downsampling
(coarse far).

## Open items beyond M2.5a

- **M2.5b**: coarse-level memory-LRU cache behind an `ICoarseCache` seam
  (disk-persist toggle deferred per architecture §2); off-thread
  incremental extraction (snapshot block/light on tick, process on
  worker).
- **M2.6**: seam stitching between detail-level boundaries, lighting /
  color fidelity (block + sky light, day/night, biome-tinted, fog
  parity), downsampler quality (nearest → averaging/majority).
- **M2.7**: distant-gen parity, polish (greedy meshing, buffer pooling,
  detail-0 grid cache to skip re-extract on detail change), **retire M1**
  fully (`ChunkLodRenderer`, `LodSummary`, `LodSummaryStore` / THLD, the
  client-extract proof path in `VoxelLodRenderer`), unify the duplicated
  matrix/frustum helpers across renderers.

## Key reference points

- Roadmap + architecture: `doc/planning.full-lod-horizon.md` (Milestone 2
  section + storage & streaming architecture §1–4, confirmed 2026-05-29).
- Incident-01 postmortem (the degenerate-far-plane fix still applies to
  any new frustum culling): `doc/incident-01.full-lod-horizon.md`.
- M2.5a-i sources: `src/LodColumnSerialization.cs`,
  `src/LodColumnStore.cs`, plus the touched sections of
  `src/HorizonServerMod.cs` (column store field, `OnSaveGameLoaded` /
  `OnGameWorldSave` hooks, ring gate in `RescanRingForAllPlayers`, column
  extract in `OnChunkPeeked`, and `OnM2StoreCommand`).
- Recent commits (newest first): `git log --oneline 91173a1 -10`.

## After M2.5a-i validates

If it looks right (store fills, round-trip OK, region files present):

1. **Delete this file** (`rm doc/in-progress.md`) — it's a bookmark, not
   long-lived doc.
2. Update the roadmap's M2.5a-i entry from `[DONE]` (implemented) to
   confirm validated, in the same way previous phases were marked.
3. Proceed to M2.5a-ii.

If something's wrong, the validation `/topohorizon m2store` output + the
server log are the starting points.
