# Incident 01 — GPU lockup during LOD-ring fill (2026-05-27)

**Status:** Resolved. Mitigation `501e501`, fix `2200f48`. Soak test
2026-05-28 stable past 56k chunks with no recurrence.

## Summary

While idling and waiting for the Phase 5 on-demand LOD ring to fill, the
whole machine hard-locked: all monitors went black, case/GPU fans ramped
to 100%, and the system was unresponsive to input — required a hard
power-cycle to recover. Not an out-of-memory event (no OOM-killer, no
swap thrash, came back clean only after power-cycle).

The LOD store had grown from ~6.8k to ~15.6k chunk summaries over the
preceding ~20 minutes when it locked.

## Root cause

Two layers: a driver-level trigger in our renderer, and a kernel/firmware
fault it tripped.

### Trigger (ours)

`ChunkLodRenderer` (pre-fix) kept a **single** `MeshRef` covering every
loaded summary and rebuilt it wholesale whenever a batch of new summaries
arrived: allocate fresh `xyz`/`Rgba`/`Indices` arrays + a per-rebuild
`Dictionary` of every vertex, then `DeleteMesh(old)` immediately followed
by `UploadMesh(new)`. During the Phase 5 ring fill the server pushes
batches several times per second, so the client was tearing down and
re-uploading a ~250k-vertex VBO at multi-Hz, continuously, for the entire
session.

The fatal detail: `RenderMesh(meshRef)` runs every frame and `DeleteMesh`
ran the next frame on the buffer a previous frame's draw could still
reference. That is a use-after-free from the GPU command processor's point
of view.

### Fault (driver/firmware)

Kernel log from the crashed boot (`journalctl -k -b -1`) shows the
progression unambiguously:

1. **The day before**, repeated GPU page faults already appearing under
   normal play:
   ```
   amdgpu: [gfxhub] page fault (... process Vintagestory ...)
           Faulty UTCL2 client ID: TCP (0x8)
           PERMISSION_FAULTS: 0x3   MORE_FAULTS: 0x1
   ```
   `TCP` = Texture Cache Pipe (the shader-side memory client) walking
   sequential 4K pages of a buffer that no longer maps — the classic
   signature of a VBO/IBO freed while a draw still referenced it.

2. **At crash time**, the GPU's System Management Unit stopped
   responding:
   ```
   amdgpu: SMU: response:0xFFFFFFFF ... TransferTableSmu2Dram?
   amdgpu: Failed to export SMU metrics table!   (×many)
   [drm:amdgpu_job_timedout] ring gfx_0.0.0 timeout, signaled seq=...330, emitted seq=...332
   amdgpu: GPU reset begin!
   ```
   Graphics ring stalled (two jobs emitted, none signaling), watchdog
   fired.

3. **Recovery failed**:
   ```
   amdgpu: GPU mode1 reset failed
   amdgpu: ASIC reset failed with error, -121
   [drm] VRAM is lost due to GPU reset!
   amdgpu: PSP create ring failed!  /  PSP resume failed
   ```
   With the SMU dead, fan control reverts to BIOS fail-safe (100%) and the
   display pipe is gone — hence black screens + pinned fans until
   power-cycle.

Hardware: Radeon RDNA3 (PCI `2d:00.0`; `dcn32`/`mes_v11_0`/`optc32`
references). No thermal-trip lines appeared — this was an SMU/MES firmware
lockup, not overheating. The underlying amdgpu MES bug is a kernel/firmware
issue we provoke, not cause; we fix it by not provoking it. A kernel +
`linux-firmware` bump is a recommended separate follow-up.

## Mitigation — `501e501` (throttle)

Coalesced rebuilds to at most one per second (the first batch still
rebuilt immediately). Fast, ~20 lines, took the delete/upload cadence out
of the multi-Hz danger zone. Kept only until the real fix landed; removed
in `2200f48`.

## Fix — `2200f48` (per-tile MeshRefs)

Partition the summary store into **TileSize×TileSize-chunk tiles**
(`TileSize = 16` → 256 chunks/tile), each owning its own small `MeshRef`
(~4k verts, ~50 KB VBO). A chunk update now rebuilds at most a handful of
tiny tiles instead of the entire world, and the per-frame rebuild budget
(`MaxTileRebuildsPerFrame = 4`) bounds spike work during the initial
flood. At full Phase 5 LOD radius that's ~1024 tiny VBOs rather than one
huge one — a scale the driver fences-and-frees without trouble.

### Preserving global-grid stitching (from b50db01)

Naïve per-chunk meshing would reintroduce the inter-chunk seams that
`b50db01` fixed. Instead each tile pulls in a **1-chunk N/E/NE skirt** and
emits a triangle for every cell whose **SW corner is in its body**:

- Tile body chunks: `[TX·16, (TX+1)·16) × [TZ·16, (TZ+1)·16)`.
- Skirt: the `+1` chunk row/column to the N, E, and NE, included only to
  supply NE-corner samples for boundary cells.
- A cell straddling a tile boundary is therefore owned by **exactly one**
  tile (the SW one), so no overlap and no gap. The shared edge uses
  identical sample values on both sides → seamless.

### Dirty propagation

When chunk `(cx, cz)` updates, mark dirty:
- its own tile, always;
- the W neighbor if `cx % 16 == 0` (the chunk is in that tile's E skirt);
- the S neighbor if `cz % 16 == 0` (in its N skirt);
- the SW neighbor if both (in its NE skirt).

So at most 4 tiles dirty per chunk update.

### Other notes

- Mesh-wide origin unchanged: vertices stored `(worldX−originX, Y,
  worldZ−originZ)` so fp32 GPU math stays well-behaved; set once on first
  data, stays put.
- Empty-after-rebuild tiles (e.g. a neighbor whose only contribution was
  skirt samples that don't form body cells) free their `MeshRef` and keep
  no VBO.
- Render loop: rebuild up-to-budget dirty tiles, then draw all tiles with
  one shader bind. Render protocol (camera-relative MV, depth bias,
  far-plane clamp, near fade) otherwise unchanged from v2.

## Verification

- Build clean, no warnings.
- 2026-05-28 soak: stable past 56,101 chunks at ~8 chunks/sec sustained,
  no page faults in `dmesg`, no lockup.
- Outstanding: visual correctness of the per-tile mesh (seam check at
  16-chunk grid lines) — see incident follow-up on the near-field gap,
  tracked separately.

## Follow-ups

- [ ] Kernel + `linux-firmware` update (RDNA3 MES lockup fixes landed
      across 2024–2026).
- [ ] Phase 6 frustum culling + eviction now operate naturally on the
      per-tile `MeshRef`s introduced here.
- [x] Near-field LOD/real-chunk transition gap (observed 2026-05-28).
      **Actual root cause (data gap, not render gap):** Phase 5 ring-gen
      excluded `cheb <= MaxChunkRadius` (server config = 48), assuming
      real chunks fill chunk-radius 48. But the client only renders real
      chunks out to its *own* view distance (`CurrentChunkSentRadius`,
      well below 48 here). The annulus between the client's sent radius
      and 48 had **neither real chunks nor LOD summaries generated** — an
      ungenerated band, which is why no client-side cutoff change could
      fill it. Fix: gate ring-gen per-player on `CurrentChunkSentRadius`
      (overlap inward one ring), not the config max. Requires server
      restart + regenerating the now-included annulus (~minutes).
      Secondary/complementary render-side change (already shipped): drive
      `nearCutoff` from `LastApprovedViewDistance` with a 48-block fade so
      the LOD turns opaque at the real-chunk edge. Proper shape-matched
      boundary still scoped into Phase 6.
- [x] Residual NW/NE triangular voids after the annulus fix (2026-05-28).
      Store inspection (parse `summary.lod`): 588 chunks genuinely
      missing (no summary; not nodata/flat), forming a **contiguous
      triangular wedge directly north of the player at cheb 18–31** —
      i.e. *inside* the sent-radius region that both Phase 5 ring-gen and
      the rescan deliberately skip (`cheb <= maxR`). Confirmed inner by
      the rescan logging zero `+N candidates` despite the holes existing.
      Root cause: these chunks were generated in a **prior session and
      reloaded from disk**, which fires `ChunkColumnLoaded` but **not**
      `ChunkDirty` — and the capture path only hooked `ChunkDirty`. So
      disk-loaded inner columns never got a summary. Fix: also hook
      `api.Event.ChunkColumnLoaded` and capture any loaded column not
      already in the store (DrainDirty reads it via BlockAccessor). This
      heals the *interior* part of the wedge (Euclidean ≤ view distance),
      which is hidden under real chunks anyway — necessary for when the
      player later moves away, but NOT the visible-void fix (see next).
- [x] **The actual visible-void fix: circular (Euclidean) inner skip.**
      View distance was 1024 blocks = 32 chunks, matching
      `CurrentChunkSentRadius=32`. VS culls/renders real chunks by
      *squared distance* (`FrustumCulling.ViewDistanceSq = vd*vd + 400`),
      so real coverage is a **disc** of radius = view distance. But the
      ring-skip used a Chebyshev **square** (`cheb <= maxR`). The square's
      corners — `cheb <= maxR` yet Euclidean > maxR — were covered by
      neither the circular real chunks nor Phase 5, producing the two
      diagonal NW/NE triangular voids (due-north, Euclidean < radius, was
      covered → the voids are split). Fix: skip the disc
      (`dx*dx + dz*dz <= maxR*maxR`) instead of the square, so Phase 5
      generates the corner chunks. Corollary: the client's circular
      `nearCutoff` was correct all along — VS is circular, not square.
- [x] (Same investigation) `lodInFlight` had no timeout — a genuinely
      stuck ring peek (`PeekChunkColumn` not firing `OnGenerated`) would
      leak forever. Not a cause of these voids, but a real latent bug:
      added a 60 s in-flight sweep (`InFlightTimeoutMs`). Defensive.
