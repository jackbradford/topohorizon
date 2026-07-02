# Planning — LOD Distribution & Delta Sync (Milestone 4)

Status: **DESIGN + IN PROGRESS** (2026-06-27). Supersedes the never-built "P4b
server node streaming" stub referenced in `planning.clipmap-horizon.md`. Goal:
make the clipmap far-LOD work for **both single-player and real (remote)
multiplayer**, keep clients' local LOD pyramids in sync with in-game
terraforming, and never push the tens-of-GB base pyramid over the game
connection.

---

## §1. The problem

Clipmap will be TopoHorizon's only mode. The far-LOD pyramid for a world like
portland2 is **~200 GB on disk** (see `planning.clipmap-horizon.md` §13). Two
hard constraints follow:

1. **The server cannot serve the whole pyramid.** Streaming 200 GB to every
   joining client over the game connection is a non-starter.
2. **Clients must hold their own LOD store**, but players terraform and build,
   and those edits land in the **near LOD levels (0–3)** where they're clearly
   visible. So a static, never-updated client pyramid drifts out of sync with
   the live world.

The naive "server notifies clients of every block update" idea has a gap: a
client that was **offline** (or simply out of an area) misses updates. How does
it catch up? Do we keep a persistent delta everyone replays?

We researched how Minecraft's **Distant Horizons (DH)** solves the same problem,
then checked our own code. The answer to both shaped this design.

---

## §2. Distant Horizons precedent (research, 2026-06-27)

DH has faced exactly this and converged on a model we can borrow. Key findings:

- **Two modes.** (a) *Client-only* — each client builds/stores its own LODs
  locally (SQLite), but **only for terrain it has physically loaded**; in
  multiplayer it cannot generate LODs for unvisited chunks (clients can't run
  worldgen). (b) *Server-assisted* (the later "Multiplayer Update" + a
  Bukkit/Paper server plugin) — the server holds the authoritative LOD store and
  ships it to clients **on demand, bounded to a radius, throttled, and
  render-distance-capped** (the plugin throttles to ~8 Mbit/player and caps
  render distance). It never bulk-transfers the whole world up front.

- **Updates are derived + visibility-gated.** As real chunks change, DH
  regenerates the affected LOD column, using a heuristic to skip changes that
  wouldn't alter the distant silhouette. Server config: `real_time_updates_enabled`
  (push changed-block LOD to nearby players) + `real_time_update_radius` (~128).

- **No replayable global delta log.** The store IS the source of truth.
  "Catch up" = *re-query current state*, not *replay history*:
  - `login_data_sync_enabled` / `login_data_sync_radius` — on connect, the client
    asks the server for fresher versions of LODs it previously downloaded, within
    a radius.
  - Lazy re-request on movement — anything outside the synced radius is re-fetched
    when the player approaches; the server returns whatever's current.
  - A month-offline client doesn't replay a month of edits; it re-requests the
    regions it cares about and gets today's values.

- **Out-of-band base for huge static maps.** For Wynncraft (a huge, mostly-static
  map), the community distributes **pre-generated DH LOD files as a separate
  download** (GitHub/torrent) that players drop into their DH folder. DH never
  ships that map over the game connection — only the small ongoing updates. This
  is exactly our situation.

- **Render-distance ceiling.** DH practical max ~512 chunks (~8 km radius);
  slider max 4096 chunks (~65 km) but RAM-bound and basically nobody runs it. Our
  50 km target (~3,100 chunks) is *past* DH's practical reach — feasible for us
  only because the base pyramid is pre-built + deterministic and the clipmap
  aggregates far rings. **Distribution/sync does not bound render distance**;
  that's set by the clipmap level count + GPU. Out-of-band base actually *helps*:
  the client reads per-ring detail from local disk, no network bottleneck.

Sources: DH server plugin docs (ve-mc.com, LeoTheLegion), GitLab work-item #19,
Modrinth, Wynncraft DH data repo. (Full source list in the session that produced
this doc.)

---

## §3. Co-location finding (current code state, 2026-06-27)

We traced the existing clipmap implementation. What exists vs. what's missing:

**Already built (good):**
- Regionized, Deflate-compressed pyramid store with clean spatial keys
  (`LodRegionIo` magic `THZ1`; `LodNodeStore` `r.<rx>.<rz>.L<level>.lodnode`,
  16 nodes/region edge; `LodColumnStore` `r.<rx>.<rz>.lodcol`, 16 chunks/region
  edge; level 0 = columns, ≥1 = nodes; `LodNodePyramid` routes between them).
- Node geometry is a pure formula (`LodNodePyramid.ChunkToNode` etc.): node
  `(level, nx, nz)` covers world blocks `[nx·32·2^level … ]`.
- The client renderer already reads nodes incrementally from an on-disk store
  (`ClipmapLodRenderer` → `pyramid.TryGetIfResident`/`ScheduleLoad`).
- An edit-capture path *exists* in code: `ChunkDirty` → `detailDirty` →
  `DrainDetailDirty` → re-extract detail-0 + `RefoldEditedAncestors`
  (`LodPyramidBuilder.RefoldAncestors` folds the chunk's ancestor chain).

**Missing / broken for our goal:**
1. **Co-location only.** `HorizonMod.StartClipmapRenderer` reads from a *hardcoded
   config path* `LodClipmapNodesPath` that must point at the **server's**
   `topo-horizon/<saveUUID>` dir. There is no client-side store fed from the
   client's own dataPath, and the network channel handlers are gated **off** in
   clipmap mode (`HorizonClientStoreMod` returns early). So a remote client has
   no way to obtain the pyramid. The "P4b streaming" the config comment promises
   was never implemented. Single-player only works because client+server share
   the directory.
2. **Edit capture is gated OFF in clipmap mode.** `OnDrainTick` (which calls
   `DrainDetailDirty`) and `OnPlayerNowPlaying` (which populates
   `playerColumnStates`) are registered **only in the non-clipmap branch**
   (`HorizonServerMod.cs:264–277`). And `OnChunkDirty` only records edits when
   `playerColumnStates.Count > 0`. **Net effect: in clipmap mode today, player
   edits never reach the pyramid at all.** The server's own far-LOD goes stale.
3. **No versioning.** Region files are identified purely by spatial coords; the
   `LodRegionData.Version` field is hardcoded to 1 and unused; `present.idx` is
   presence, not version. There is no way for a client to ask "what changed since
   I last synced." This is the one genuinely new primitive needed.

---

## §4. Design — unified single-player + multiplayer

One code path serves both. The client store **always** reads from
`capi.GetOrCreateDataPath("topo-horizon/<saveId>")` (override:
`LodClipmapNodesPath`, kept for dev/co-located testing).

- **Single-player:** the integrated server writes the pyramid to that same data
  dir (same machine/install) — client reads it directly, **zero network**.
- **Multiplayer:** the client's data dir lives on its own machine, populated by:
  1. **Out-of-band base download** (§7) — unzip `columns/` + `nodes/` (+ the
     manifest) into the dir.
  2. **Delta sync** (§6) — keeps it fresh: server ships only region files that
     changed since the client's watermark. Never the base.

The store dir is keyed by the server's `SavegameIdentifier`, which the client
learns on connect via the handshake. A **base epoch** lets the client detect a
server-side rebuild (new DEM data → regenerate pyramid) and know it must
re-download the base rather than delta-sync onto a stale base.

`SavegameIdentifier` and `GetOrCreateDataPath` are server-side at world-load
time, but on the client the save id isn't known until after connect — so client
store **Init is deferred** until the handshake arrives. `LodNodeStore`/
`LodColumnStore` already separate construction from `Init(dir)` and return false
from `TryGetIfResident` while uninitialized, so the renderer simply draws nothing
until the path is known. The renderer can be constructed eagerly; its pyramid's
stores are Init'd on handshake.

---

## §5. The version manifest primitive

A small, persisted **`LodVersionManifest`** lives in the world's topo-horizon dir
(server) and in the client store dir (client):

```
BaseEpoch : long        # identifies the base pyramid build
Watermark : long        # highest version assigned so far (0 = no edits)
Edited    : map (level, rx, rz) -> version    # ONLY regions changed since base
```

Key trick: **regions not listed are implicitly version 0** (baseline, shipped
with the base download). So the manifest only ever holds *edited* regions and
stays tiny — player edits are sparse relative to the world.

- **Server stamps versions on edit.** When an edit re-folds chunk `(cx,cz)`, the
  set of affected region keys is computed directly (no need to hook the async
  save machinery): level-0 region `(cx>>4, cz>>4, 0)` plus, for each level
  `L=1..maxNodeLevel`, node `(cx>>L, cz>>L)` → region `((cx>>L)>>4, (cz>>L)>>4, L)`.
  Each affected region gets `version = ++Watermark`. Persist on world save.
- **Base epoch.** Set when the manifest is first created and **bumped by a full
  `/topohorizon buildpyramid`/`fillbase` rebuild** (the operations that regenerate
  the base). The out-of-band base zip carries the manifest with that epoch and an
  empty `Edited` map. Client epoch mismatch ⇒ "re-download base."
- **Client watermark.** The base download gives the client `(BaseEpoch, Watermark=0,
  Edited={})`. On connect it tells the server `(epoch, haveWatermark)`; the server
  replies with every `Edited` region whose `version > haveWatermark` and advances
  the client to the server's current `Watermark`.

This is region-granularity (the whole region file is the transfer unit, like DH),
and it's a *collapsed current-state* store keyed by version — **not** an
append-only event log. Catch-up cost = `(regions edited since your watermark) ∩
(what you want)`, bounded by edit volume, never world size.

---

## §6. Handshake + delta channel

New message types appended to the existing `topohorizon` channel **after**
`LodSummaryBatch`/`LodColumnBatch`, in the **same order on both sides** (protobuf-net
tags are positional). Registered in both `HorizonServerMod.Start` and
`HorizonClientStoreMod.Start`.

1. `LodClipmapHandshake` (S→C, on join): `SaveId`, `BaseEpoch`, `MaxNodeLevel`,
   `ServerWatermark`, `ServerStorePath` (same-box read-through), and `WorldExtent`
   (double[4], added 2026-06-30) — the world-edge box from the SERVER config's
   `lodWorldExtent`, pushed so the client's world-edge fade needs no per-client config
   (client applies it via `ClipmapLodRenderer.SetWorldExtent`). NB: an earlier cut
   auto-derived this from populated column bounds, but the built pyramid's flat sea
   ring past the heightmap edge made the bounds overshoot the terrain (fade sat beyond
   the coastline wall) — so it's admin-set server-side instead.
2. `LodClipmapSyncRequest` (C→S): `BaseEpoch`, `HaveWatermark`.
3. `LodClipmapRegionData` (S→C): `ServerWatermark`, `Last` (batch terminator),
   and a list of region entries `{ Level, Rx, Rz, Version, byte[] Payload }`
   where `Payload` is the raw `THZ1` region-file bytes.

Flow:
- **Join:** server sends `LodClipmapHandshake`. Client resolves its store dir
  (`override ?? GetOrCreateDataPath("topo-horizon/"+SaveId)`), Inits its stores,
  loads its local manifest. If `localEpoch != BaseEpoch` → log a clear
  "base mismatch, re-download required" (still renders whatever's on disk). Then
  sends `LodClipmapSyncRequest(localEpoch, localWatermark)`.
- **Sync request:** server computes `Edited` regions with `version > HaveWatermark`,
  reads each region file's bytes, and ships them in `LodClipmapRegionData` batches
  kept **under VS's ~1 MB packet cap** (reuse the existing sync-job drain pattern:
  enqueue, drain a bounded number of bytes/regions per tick). The final batch sets
  `Last=true` and carries `ServerWatermark`.
- **Real-time edits:** when the clipmap edit-capture path (§ Step 0) refolds a
  region, it flushes that region file to disk, bumps the manifest, and sends a
  single-region `LodClipmapRegionData` to connected clients (proximity-gated by a
  configurable radius; for bounded "see-everything" worlds the radius is the whole
  world).
- **Client apply:** write each region's bytes to its store dir (atomic tmp+rename),
  refresh the store's presence + drop any resident copy so it reloads, update the
  local manifest, advance the watermark, and tell the renderer to invalidate those
  nodes so they re-mesh.

Radius gating uses the player's chunk position + a config radius; the default is
large enough to cover a bounded world (portland2). For >world-size maps, the same
mechanism naturally bounds the working set (this is where DH's `login_data_sync_radius`
behaviour matters); see §9.

---

## §7. Out-of-band base distribution

The base pyramid is built offline (`/topohorizon fillbase` → `buildpyramid`) and
distributed **outside the game**. Server admins host the world's topo-horizon dir
(`columns/`, `nodes/`, and the manifest) on a webserver/FTP and publish a URL.

- **First cut (manual):** players download + unzip into their client dataPath
  (`<VintagestoryData>/ModData/.../topo-horizon/<saveId>/`, i.e. wherever
  `GetOrCreateDataPath("topo-horizon/<saveId>")` resolves). The store reads
  whatever's there; the delta sync brings it current.
- **Later (optional):** an in-game helper that, on a base-epoch mismatch, fetches
  the URL the handshake advertises and unpacks it. Not required for v1.

The base zip MUST include the `LodVersionManifest` (with the build's `BaseEpoch`
and empty `Edited`), so the client starts with the correct epoch + watermark 0.

---

## §8. Implementation steps & status

All steps below are **IMPLEMENTED and build-verified** (`dotnet build`, 0 warn /
0 err, 2026-06-27). Network behaviour is **NOT yet live-tested** — see §10.

- **Step 0 — clipmap edit capture (was gated off). DONE.** `OnChunkDirty` now
  records edits in clipmap mode (gated on `clipmapClients.Count > 0`). A clipmap
  tick (`OnClipmapTick`, 250 ms) drains `detailDirty` → `DrainClipmapEdits` →
  re-extract live detail-0 → `RefoldEditedAncestorsClipmap` (commit + fold +
  stamp manifest + enqueue a real-time delta). `HorizonServerMod`.
- **Step 1 — client store path. DONE.** `HorizonMod.StartClipmapRenderer` builds
  the stores but defers `Init` to the handshake; `InitClipmapStores` resolves
  `override > co-located server dir (single-player) > GetOrCreateDataPath`. The
  co-located/single-player store is `ReadOnly` (never writes the server's files).
- **Step 2 — version manifest. DONE.** `LodVersionManifest` (+ `LodVersionManifestData`)
  in `LodClipmapSync.cs`. Server stamps edited grids on refold, persists on world
  save, sets a fresh base epoch on new worlds and **bumps it on
  `/topohorizon buildpyramid`**.
- **Step 3 — handshake + delta channel. DONE.** 3 message types
  (`LodClipmapHandshake`, `LodClipmapSyncRequest`, `LodClipmapDelta`) registered
  symmetrically; handshake on join, connect-time catch-up via throttled
  `ClipmapSyncJob` drain, real-time edit broadcast, client apply via
  `pyramid.Put` + `RequestMeshRefresh`. Delta unit = changed **grids** (chunk =
  level 0, node = level ≥ 1; `LodColumnGridMsg.Detail` carries the level) — no
  region-file fragmentation needed.
- **Step 4 — base distribution.** Manual drop-in (this doc §7); the base zip must
  include `clipmap-manifest.bin`. In-game fetcher deferred.

## §10. Live-test checklist (core path VALIDATED 2026-06-30)

The client is run as user `dev` via
`~/.local/share/vintagestory/Vintagestory --dataPath <clientDataPath>`.

**Validated on portland2 (single-box, dedicated server on :42420):** the true remote
data path (item 2 below) is confirmed — a separate client dataPath with NO
`LodClipmapNodesPath` override resolved its own dir (`readOnly=False`), matched the
base epoch, connect-synced, rendered the far LOD from its own copied base, and live
edits were **applied and persisted** (log "persisted") with reconnect pulling only the
watermark delta. Live terraforming reflects in the far LOD with no lag or tick stall.
The reusable test rig is documented in §14. Items 3 (base-missing warn) and 5 (rebuild
epoch) are not yet explicitly exercised.

Checklist (✅ = validated):
1. **Single-player:** load portland2 locally → far LOD renders from the
   integrated server's store (handshake resolves the path; `ReadOnly`). Edit
   terrain near a level-0..3 ring → the change appears at distance within a few
   seconds (real-time delta → `RequestMeshRefresh`).
2. **Multiplayer, base present:** point a second data dir at a copy of the base
   (with manifest) → join → connect-sync brings it current; live edits propagate.
3. **Multiplayer, base missing/stale:** join with no/old base → log warns
   "re-download the base into <dir>"; no crash; far LOD empty until base dropped in.
4. **Reconnect catch-up:** edit while a client is offline → on reconnect it pulls
   only the changed grids (watermark delta), not the whole pyramid.
5. **Rebuild epoch:** run `/topohorizon buildpyramid` → connected clients get an
   epoch-mismatch warning and must re-download.

Known v1 limitations: a refold that turns a node all-air isn't re-sent (client
keeps it until rebuild); deltas are not yet radius-gated (fine for bounded worlds,
see §9); immediate re-mesh is a full `InvalidateMeshes` (heavy but edits are rare).

## §11. Fixed regression — delta flood (2026-06-28, R35→R36)

First live run: ALL terrain (LOD *and* real chunks) flickered — disappear / brief
reappear / disappear. Root cause: edit capture was wired to `ChunkDirty`
/`MarkedDirty`, which on a live world (portland2 has climate/water/grass) fires for
**ambient** activity, not just player edits. So the server refolded + broadcast a
delta ~1–2×/sec, and each delta ran a global `InvalidateMeshes()` on the client —
tearing down and rebuilding the entire LOD mesh set every frame, starving the
render thread so even engine-drawn real terrain couldn't present. (Client log
showed `clipmap delta applied` climbing continuously: watermark 142→166 in ~35s
while idle.)

Fix (two layers): (1) **capture only real block edits** — subscribe to
`IServerEventAPI.DidPlaceBlock`/`DidBreakBlock` (chunk = `pos >> 5`) instead of
`ChunkDirty`; ambient churn no longer registers. (2) **Debounce the client
re-mesh** — `RequestMeshRefresh` records the frame; `OnRenderFrame` only runs
`InvalidateMeshes` once no new request has arrived for `MeshRefreshDebounceFrames`
(~0.75 s), so no burst (or any future flood) can re-mesh every frame. Net: idle
play = zero deltas; an edit burst = one debounced rebuild ~0.75 s after it settles
(server settle is `LodChangeSettleMs`=1500 ms).

## §12. Fixed: build-time lag from global re-mesh (R36→R37)

R36 stopped the flood but each *settled* edit still ran a global `InvalidateMeshes()`
— re-meshing the entire view-800 clipmap (thousands of nodes). Building (place →
pause → settle, repeated) triggered a multi-second rebuild on every pause →
frequent, near-unplayable hitching (and misplaced blocks). Functionally the LOD
update was correct (demo-lod showed the tower clean at every level) — purely a
perf problem.

Fix: **targeted per-node invalidation**. `ClipmapLodRenderer.RequestNodeInvalidation(level,x,z)`
queues the changed node; the render thread drops that node's `nodeCache` entry (+ 4
cardinal neighbours, whose boundary-face culling depends on it) and its covering
tile(s) (`node >> BatchBits`), so the build loop re-stitches just those tiles —
re-meshing only the changed node, reusing cache for the rest. A tower edit touches
~9 nodes across the level chain (≈9–18 small tiles) instead of the whole clipmap.
`OnClipmapDelta` now calls this per grid instead of the global `RequestMeshRefresh`.
Dropping a tile mid-stitch is safe — the `stitchDoneQueue` apply discards a result
whose tile is gone. The global debounced path stays for one-shot events (store init).

---

## §9. Open issues / future

- **Radius gating for >world-size maps.** v1 ships all edited-since-watermark
  regions (fine for bounded portland2). For 100×100 km+ worlds, gate the sync
  push by player proximity and re-request on movement (DH's
  `login_data_sync_radius` model). The manifest/watermark design already supports
  it; only the server's region-selection filter changes.
- **Per-area watermarks.** A single global watermark assumes the client received
  everything ≤ watermark. That holds when the client requests the whole world each
  connect (bounded worlds). For radius-limited sync we'd track watermark per coarse
  area (or fall back to re-sending the `Edited` list and letting the client pull by
  proximity). Defer until a >world-size map needs it.
- **Base re-download UX.** v1 = manual; epoch mismatch just logs. An in-game
  fetcher keyed off a handshake-advertised URL is the natural follow-up.
- **Visibility gating of edits.** DONE (R40) — `RefoldAncestors` compares each
  re-folded ancestor to the stored node and stops at the first unchanged level, so
  no-op coarse re-folds are skipped and only genuinely-changed levels are
  stamped/broadcast. (Was: "re-fold unconditionally.")

## §13. Server-side persistence + the autosave stall (R38–R41, all landed)

Live testing past the render/sync layer surfaced a chain of server/persistence
issues; all fixed and measured. Full detail (esp. the autosave saga) is in
`../BACKLOG.md #1`; commit refs `161b3ea` (R38), `9b53be1` (R39), `3284b12` (R40),
`e04e7c8` (R41). Summary:

- **R38 — client writable-store persist deferred.** The writable MP client
  (`ReadOnly=false`) called `SaveAll()` synchronously per settled edit (rewriting a
  ~9 MB region + the ~19 MB `present.idx` on the hot path → per-edit freeze). Now
  deferred to a `LeaveWorld` flush; evicted regions still persist off-thread via the
  store worker.
- **R39 — server save skips clipmap dead-weight.** `OnGameWorldSave` no longer runs
  the summary store / coarse cache / `DrainDirty` in clipmap mode (unused by the
  node-pyramid renderer); the ~2.3 M-summary store isn't loaded at all. Per-step save
  timing added.
- **R40 — refold change-detection + early-out** (the §9 item). Cut per-edit deltas
  9 grids → 2–4 and idle autosaves to ~0 ms.
- **R41 — off-thread, off-lock autosave flush + synchronous shutdown flush.** The
  node-pyramid write (still ~8 s for a multi-spot building session — whole-region
  write amplification) runs off the main tick via `FlushDirtyOffLock`
  (snapshot-under-lock, write-outside), so the tick never freezes: **zero
  `Server overloaded` on edit-autosaves, down from ~10 s.** `Dispose()` does a
  synchronous flush so `/stop` never loses edits.

Remaining (non-blocking, backlog #1): whole-region write amplification — a 1-node
change rewrites its ~7.6 MB node region → ~8 s of *background* disk churn per
building-session autosave. Off the tick now, so not user-visible; only worth
addressing if a busy multi-editor server shows disk saturation.

## §14. Remote-MP test rig (portland2, single-box)

Reusable harness to exercise the true remote client path on one machine (no second
game install — VS separates instances by `--dataPath`):

- **Server:** `~/.local/share/vintagestory/VintagestoryServer --dataPath /mnt/jbssd001/dev/portland2`
  on :42420, headless via a FIFO: a `sleep infinity > /tmp/p2-stdin` holds it open;
  launch with `< /tmp/p2-stdin > /tmp/p2-server.log`; console cmds via
  `printf "/stop\n" > /tmp/p2-stdin`. GOTCHA: recreate the FIFO fresh on each restart
  (`rm` + `mkfifo` + new holder) — a `/stop` written while no server is attached stays
  buffered and self-stops the next launch. Also `pgrep -f VintagestoryServer` can match
  the launcher AND its child; the shutdown marker to wait on is `Stopped the server!`.
- **Test client (the remote-path rig):** `--dataPath /mnt/jbssd001/dev/portland2-remote-client`
  (on the SSD — `/home` has only ~49 GB free). Its
  `ModConfig/topohorizon.json` (canonical location as of 2026-06-30; legacy
  `ModConfig/IWantRealisticWorlds/topohorizon.json` is still read as a fallback) copies
  the normal client's tuning but **omits `lodClipmapNodesPath`** — that omission forces the real path
  (`GetOrCreateDataPath` + `ReadOnly=false`). The base (66 GB: `columns/` 41G +
  `nodes/` 25G + `clipmap-manifest.bin`) was copied into
  `.../portland2-remote-client/topo-horizon/<saveId>/` to simulate the out-of-band
  download. Connect to `127.0.0.1:42420` (close the normal client first — same VS
  account = one connection).
- **Normal (dev) client:** `--dataPath ~/.config/vs-clients/portland2`, and it DOES set
  `lodClipmapNodesPath` to the server's dir → the co-located `ReadOnly` fast-path.

**Deploy invariant:** the mod loads from BOTH the shared install `Mods/` and each
world's `Mods/`, so deploy the built zip to ALL relevant ones (install + server world
+ client world) and clear each dataPath's `Cache/unpack/*opoHorizon*`; bump
`modinfo.json` version when the dedup must pick the new build deterministically.
