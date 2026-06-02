# LOD storage architecture

Where every byte of LOD-related data lives, and what survives what kind of
restart. Useful when reasoning about backups, multi-player setups,
migration between machines, or "why is the client suddenly slow on
join" debugging.

Short version: **storage is almost entirely server-side; the client is a
thin renderer with zero LOD persistence.**

## Where everything lives

| What | Location | Persistence |
|---|---|---|
| Detail-0 column grids | Server: `<world>/topo-horizon/<saveGUID>/columns/r.X.Z.lodcol` | Disk ✓ |
| Coarse pyramid (detail 1-4) | Server: `<world>/topo-horizon/<saveGUID>/coarse/r.X.Z.coarse.lodcol` | Disk ✓ |
| Presence indices | Server: `present.idx` (detail-0) + `present.coarse.idx` | Disk ✓ |
| M1 heightmap summary (legacy) | Server: `<world>/topo-horizon/<saveGUID>/summary.lod` | Disk ✓ |
| Detail-0 LRU resident regions | Server RAM, capped at `MaxResidentRegions=256` (~5.6 GB ceiling) | Volatile |
| Coarse LRU resident regions | Server RAM, capped at 64 regions | Volatile |
| Per-player Pending queue + SentDetail | Server RAM, per online player | Volatile |
| Pregen queue (`lodCandidates`) | Server RAM | **Volatile — lost on restart** |
| Client column store (received grids) | Client RAM, capped at `MaxColumns=8192` | Volatile |
| Client meshes (GPU buffers) | Client GPU memory | Volatile |
| Inspect-mode caches | Client RAM (when inspect on) | Volatile |

## Server side (source of truth)

Three categories on disk under `<world>/topo-horizon/<saveGUID>/`:

```
columns/
  r.0.0.lodcol        ~22 MB each; 256 chunks × detail-0 grids (16k segs typical)
  r.0.1.lodcol
  ...
  present.idx         compact list of every stored (cx, cz) — ~3 MB for 270k chunks

coarse/
  r.0.0.coarse.lodcol ~5 MB each; same 256 chunks but pyramid (detail 1-4)
  r.0.1.coarse.lodcol
  ...
  present.coarse.idx  compact list of every stored (cx, cz, detail)

summary.lod           M1 heightmap legacy; still written, not used when DataSource=voxel
```

Approximate disk footprint at Portland scale (~270k chunks, fully pregenned):

- Detail-0 regions: **~5-6 GB**
- Coarse regions: **~1-2 GB**
- **Total per-world: ~6-8 GB**

Roughly equivalent to what Distant Horizons stores for the same area in
its SQLite. Detail-0 dominates; coarse adds about 25-33% on top. The
ratio matches the planning §2 "Pillar 2" disk-cost estimate of
"~1.33× single-level".

### What the server holds in RAM at runtime

- **256 detail-0 regions resident** in `LodColumnStore` (LRU, paged from
  disk on miss). At ~22 MB/region that's a ~5.6 GB ceiling.
- **64 coarse regions resident** in `LodCoarseStore` (LRU). At ~5 MB
  each, ~320 MB ceiling.
- **`present` HashSet** in both stores — every stored chunk key as an
  in-memory index, so `Has()` is O(1) and the rescan loop's ~260k
  `Has()` calls per scan don't page from disk. This is the only
  store-related allocation that scales linearly with the world's total
  stored chunks; for Portland it's ~10-20 MB.
- **Per-player working state** — `Pending` queue, `SentDetail` map,
  drain bookkeeping. Order of magnitude: 100 KB per active player.
- **Pregen ephemera** — `lodCandidates` HashSet (volatile, lost on
  restart), `lodInFlight` Dict with timestamps, `coarseCache` worker
  queues.

## Client side (everything is throwaway)

The client persists **zero LOD data.** Every join, the client starts with
an empty column store and waits for the server to stream chunks via
`LodColumnBatch` messages.

- **`HorizonClientStoreMod.columns`** — `Dictionary<(int,int), LodColumnGrid>`
  with LRU eviction by Chebyshev distance from the player. Bounded at
  8192 chunks. Lives in RAM only. Disposed on disconnect.
- **`VoxelLodRenderer.chunks`** — GPU mesh dict (`MeshRef` handles +
  AABB metadata). Disposed when chunks evict or the renderer shuts down.
- **Inspect-mode caches** (`inspectDetail0`, `inspectChunks`) — pure
  RAM, populated by extracting from already-loaded real chunks. Disposed
  when inspect toggles off.

There's **no LOD database file on the client.** No `.sqlite`, no region
cache, nothing. If you delete the entire client install and reinstall,
nothing related to LOD is lost — the server will re-stream from its
disk on the next join.

## The join flow

1. **Server has data on disk** (after pregen completes).
2. **Client connects.** `HorizonClientStoreMod.columns` starts empty.
   The server fires `OnPlayerNowPlaying` and queues an initial sync of
   the M1 summary store (not relevant when `DataSource=voxel`).
3. **The rescan loop** on the server walks chunks within
   `LodChunkRadius` of the player and adds anything missing to
   `lodCandidates`. For a fully-pregenned world nothing is missing,
   but the rescan also updates each player's `Pending` queue with
   chunks whose `SentDetail` doesn't match the per-distance target.
4. **`PushColumns`** drains `Pending` at up to 100 chunks/tick. For
   each chunk it consults the coarse cache first
   (`coarseCache.TryGet`); cache hit means no recompute. Miss means
   load detail-0 and downsample on the fly.
5. **Client receives `LodColumnBatch`**, stores grids in `columns`,
   fires `ColumnsUpdated` event.
6. **Renderer builds meshes** for dirty chunks (budgeted at
   `MaxChunkMeshesPerFrame=2`) and draws them with the
   distance-dependent depth-bias trick.

The critical observation: **the server does the heavy lifting per-join;
the client just renders.** On a freshly-pregenned world every chunk
read on join is either a cache hit from RAM or one ~5 ms disk page.
No recompute, no Vegetation pass, no downsample.

## Why we designed it this way

- **Single source of truth.** Server has world data; client is a
  viewer. No sync logic to write or debug.
- **Multiplayer-ready by default.** Multiple clients all consume the
  same server-side pyramid. No per-client recomputation.
- **Client install is disposable.** Reset the client, reinstall, switch
  between machines — no LOD data to migrate.
- **DH does this differently** — DH's client carries its own LOD
  database (`.sqlite`) and can render LOD for a server that doesn't
  even know DH exists. That's powerful in the Minecraft modding world
  (mostly vanilla servers) but irrelevant for a single mod-driven
  world like Portland. We chose the simpler architecture.

The flip side: **for multi-machine or multi-server use you have to
copy the server's `topo-horizon/<saveGUID>/` directory between
installs.** Not optimized for that.

## What happens on each kind of restart

| Action | LOD data preserved? |
|---|---|
| Client restart (relog) | Server data unchanged; client store re-streams from server. ✓ |
| Server restart | All disk regions + presence indices preserved. `lodCandidates` queue wiped — if you were mid-pregen, you have to re-run it (idempotent: already-stored chunks are skipped). |
| Delete `<world>/topo-horizon/<saveGUID>/columns/r.*.lodcol` | Detail-0 lost. Coarse cache still on disk but stale — should `Invalidate` everything in the affected region or just `repeek`. |
| Delete `<world>/topo-horizon/<saveGUID>/coarse/` entirely | Coarse pyramid lost. `/topohorizon buildcoarse 256` rebuilds from detail-0 in ~20 min (no peek needed). |
| Delete the entire `topo-horizon/<saveGUID>/` directory | Lose everything. Full pregen + buildcoarse cycle required (~10+ hours). |
| Move the world to another machine | Copy `<world>/` (VS standard) AND the `topo-horizon/<saveGUID>/` sibling. The two need to stay together; the saveGUID is the joining key. |

## Sizing knobs

- `LodColumnStore.MaxResidentRegions = 256` — RAM ceiling for detail-0.
- `LodCoarseStore.MaxResidentRegions = 64` — RAM ceiling for coarse.
- `HorizonClientStoreMod.MaxColumns = 8192` — client store cap.
- `HorizonConfig.LodChunkRadius = 256` — Chebyshev radius the server
  rescans / pushes / pregenerates. Controls disk size (radius² scaling).

If world disk grows uncomfortably large, the cheap savings (in
decreasing order) are: reduce `LodChunkRadius`, delete the legacy
`summary.lod`, delete `coarse/` and re-`buildcoarse` on demand.

## See also

- `doc/planning.full-lod-horizon.md` — full architecture story, especially §2 "Storage & streaming architecture".
- `doc/commands.md` — `m2store` to inspect store sizes; `pregen` /
  `buildcoarse` / `repeek` to mutate them.
- `doc/pregen-throughput.md` — why filling these files takes the time it
  does.
- `doc/lod-overlap-plan.md` — deferred fix for the disc-edge fog gap;
  doesn't change storage, just streaming policy.
- `doc/notes.client-cache-tradeoffs.md` — companion: when, if ever, the
  client should hold its own LOD cache instead of pure RAM streaming.
- `topo-horizon/src/LodColumnStore.cs` — detail-0 region store.
- `topo-horizon/src/LodCoarseStore.cs` — coarse pyramid store.
- `topo-horizon/src/HorizonClientStoreMod.cs` — client-side
  `columns` dict + LRU.
