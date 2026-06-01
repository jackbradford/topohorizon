# Lessons — M2.5a-ii debug iteration (2026-05-31)

Six distinct bugs surfaced between the first M2.5a-ii deploy ("LOD voxels
right next to my feet") and the final clean ring ("real → empty ring →
LOD"). All six are now fixed in the code, but they're worth understanding
because each one teaches something about how VS exposes view-distance state.

Each bug is recorded as: **observation → root cause → fix**, then the
lesson it teaches.

---

**Cross-reference:** the initial M2.5a-ii commit was `53dfbce`; the six
fix commits in order are `b91c319`, `0aeddfc`, `bc77bed`, `4a87a46`,
`44cee21` → `0119d02` → `4d34725`. Diagnostic infrastructure: `0d857f3`,
`b3b9d60`, `5299b14`, `ba1c63c`, `895f9e7`. `git show <hash>` for any.

---

## 1. Server overload + GPU lockup risk (`b91c319`)

**Observation.** First post-deploy `server-main.log`: `Server overloaded. A
tick took 2193ms to complete.` Voxel boxes appeared near the player.

**Root cause.** `PushColumns` sorted all of `Pending` by distance and then
called `columnStore.TryGet` for the nearest 700 KB worth of chunks. At
detail 4 (~230 B per grid) that's ~3 k chunks per batch × 10 batches/sec.
With ~60 k chunks spread across ~234 regions and only 24 resident, every
`TryGet` evicted a dirty region (write) and loaded another (read). LRU
thrashed catastrophically.

**Fix.** Cap `MaxColumnBatchGrids = 100` per drain tick (~1 k grids/sec,
~230 KB/s drain rate). Bump `MaxResidentRegions` 24 → 64. Drain backlog in
~60 s instead of seconds, no thrashing.

**Lesson.** A "1 MB per packet" budget combined with "send the nearest
chunks first" can be deceptively expensive when each lookup might page from
disk. Two safety knobs are needed: byte cap **and** count cap.

---

## 2. Voxel boxes overlapping real chunks at the view edge (`0aeddfc`)

**Observation.** First screenshot showed LOD voxels visible inside the
player's loaded-chunk area, especially near the disc edge.

**Root cause.** The disc cull tested whether **all** corners of the chunk
AABB fit inside `viewDist - 16`. A chunk at `cheb=32` (right at the LOD
ring inner rim) has its far corner at ~1056 blocks horizontally — past the
cutoff — so the chunk was drawn. The far corner being outside means the
chunk *partially* overlaps the loaded-chunk disc, and the opaque voxel box
fights with real terrain.

**Fix.** Switch to a nearest-corner test (cull when **any** part of the
AABB sits inside the disc). Use `viewDist + 16` so even tangent chunks
clear. Result: ~1-chunk-thin invisible gap at the seam (acceptable; M2.6
seam work will close it), no overlap, no z-fight.

**Lesson.** M1's "all corners inside, then alpha-fade the boundary" works
because M1 has a fade band. M2 voxels are opaque — they need to be cleanly
outside the disc, no partial overlap. Different rendering style → different
cull semantics.

---

## 3. `LastApprovedViewDistance` is 0 on the client (`bc77bed`)

**Observation.** `.topohorizon vstat` showed `viewDist=0 (approved=0
desired=1024) nearCutoff=64`. The disc cull was effectively disabled.

**Root cause.** `ClientWorldPlayerData.UpdateFromPacket`
(decompiled, line 292):

```csharp
if (ClientId == game.player.ClientId
    && mode.ViewDistance != ClientSettings.ViewDistance)
{
    LastApprovedViewDistance = mode.ViewDistance;
    ClientSettings.ViewDistance = mode.ViewDistance;
}
```

If the server-approved view distance equals the client's local setting (the
common case), the field is never updated from its 0 default. **This is a
VS-internal short-circuit, not our bug.**

**Fix.** Resolve client-side view distance as `Math.Max(approved, desired,
256)`. `DesiredViewDistance` carries the real value, set unconditionally by
`ClientWorldPlayerData` from `ClientSettings.ViewDistance` (line 180/221).

**Lesson.** Internal VS state is sometimes only updated on *change*. Always
have a fallback signal. The decompiled source is the authoritative answer
when the API docs are silent.

---

## 4. Server sending corner chunks the renderer would cull (`4a87a46`)

**Observation.** `store-bands 16-31 = 968` — chunks at cheb 16-31 (corner
positions just past the M1 disc-skip boundary) were in the client store but
all `cull=Y`. Wasted bandwidth.

**Root cause.** The rescan's outer disc-skip uses `maxR = sentRadius - 1`
(Euclidean), which is the M1 fade-band overlap. A chunk at `(dx=22, dz=22)`
has `cheb=22` but `d² = 968 > 961` (= `(sentRadius - 1)² = 31²`), so it
passes the M1 skip. Same chunk is `d² < 1024` (= `sentRadius² = 32²`), so
the renderer's cull at `viewDist + 16` discards it. Ship → discard → waste.

**Fix.** Introduce a separate `IsInsideVoxelDisc` helper (`maxR =
sentRadius`, no overlap, matches renderer cull). Use it in:

- `PushColumns` (drop stale-in-disc from Pending).
- `EnqueueColumnForAllInRangePlayers` (skip on peek completion).
- The rescan's `columnStore.Has` branch — otherwise rescan adds, push
  drops, rescan re-adds (infinite loop of waste).

Keep the outer M1 disc-skip as-is because M1's fade-band actually needs
the overlap.

**Lesson.** When M1 and M2 paths share infrastructure (the rescan loop
here), they need separately-tuned thresholds. A single "disc" value can't
serve both blend-aware M1 and opaque M2.

---

## 5. Join-window leak: `sentRadius` is briefly small (`44cee21`, then `0119d02`, then `4d34725`)

**Observation.** Even after fix #4, `store-bands` showed
exactly-full-perimeter counts at every cheb level (12 at cheb=2, 24 at
cheb=3, 176 at 4-7, 736 at 8-15). The disc check was being trivially
bypassed.

**Root cause.** During player join, `CurrentChunkSentRadius` climbs through
small values (1, 2, 3, ...) before reaching the player's actual view
radius. `IsInsideVoxelDisc(sentRadius=1)` only skips `d² ≤ 1` — anything
past cheb=1 sails through. Peeks that race the join window leak inner-disc
chunks into the client store, and once there they persist (no LRU yet).

**Attempted fix #1 (`44cee21`)**: use `max(sentRadius, desired_chunks)`.
Reasoning: `DesiredViewDistance` is the player's stable intent. Didn't
work — same pattern persisted.

**Attempted fix #2 (`0119d02`)**: require **both** `sentRadius > 0` and
`desired > 0`. Result: nothing got sent at all. `store=0`.

**Real root cause.** On the **server side**, `DesiredViewDistance` is an
auto-property only written on explicit `ModeChange` packets. In the normal
connect flow it stays `0` indefinitely. My checks were waiting for a signal
that never arrived.

**Final fix (`4d34725`).** Use `WorldData.LastApprovedViewDistance` on the
server, whose getter returns `Viewdistance` — the same field
`ServerSystemSendChunks.cs:84` uses to drive engine chunk-sending. If chunks
are streaming, this field is the source of truth. Plus a 4-chunk
(128-block) floor on the effective radius to handle the brief window where
`sentRadius` is still spooling up and `Viewdistance` hasn't been written
yet.

**Lessons.**

1. The server-side and client-side `LastApprovedViewDistance`/`DesiredViewDistance`
   semantics are **different**. Server-side, `LastApprovedViewDistance`
   returns the live `Viewdistance` field. Client-side, it's an auto-property
   that's never written in the common case.
2. State that "should" be set isn't always set. If the engine itself uses
   field X (as `ServerSystemSendChunks` uses `Viewdistance`), prefer X over
   any "wrapper" property.
3. When fixing a join-race bug, prefer signals that are **set
   unconditionally** at connect over signals that depend on packets the
   client may or may not have sent.

---

## 6. (Tracked but not yet exhibited) — no client-side LRU

Each iteration during debugging required restarting the client to clear
~50 k–120 k stale chunks from the in-memory column store. That's not a
correctness issue today (the renderer culls them, and they cap at the LOD
ring size anyway), but it means a long-running client accumulates whatever
ever-arrived chunks.

Tracked as M2.5b work: add a client column store LRU keyed by chunk
Chebyshev distance from camera, sized to ~the visible LOD ring count.

---

## Diagnostic that made all six tractable

`.topohorizon vstat` (originally `/vstat`, then `.lodstat`, then back to
`.topohorizon vstat`). The most useful fields, by order of debugging value:

1. **`store-bands`** distance histogram — instantly told us *whether*
   in-disc chunks were arriving. Without it, bugs #4 and #5 would have
   needed server-side traces.
2. **`viewDist=N (approved=A desired=D)`** raw + resolved triple — exposed
   the `approved=0` quirk in bug #3.
3. **Nearest-8 chunks with `cull=Y/n`** — confirmed the renderer's runtime
   decisions matched the math (no stale state).
4. **`/tmp/lodstat.txt` file output** — without this we couldn't see the
   chat output reliably (chat UI flashes, `client-chat.log` doesn't capture
   command results).

If you're debugging similar issues in the future, lead with `vstat`. It's
cheap to add new fields (look at `VoxelLodRenderer.DumpStats`) and they pay
back fast.

---

## Pointers

- Code: `topo-horizon/src/HorizonServerMod.cs` (`IsInsideVoxelDisc`,
  `PushColumns`, `EnqueueColumnForAllInRangePlayers`,
  `RescanRingForAllPlayers`).
- Code: `topo-horizon/src/VoxelLodRenderer.cs` (`ResolveViewDist`,
  `TileInsideNearDisc`, `DumpStats`).
- Command reference: `doc/commands.md`.
- Roadmap: `doc/planning.full-lod-horizon.md` (M2.5a-ii section + the
  storage & streaming architecture confirmed 2026-05-29).
- Decompile path used: `/tmp/vslib/Vintagestory.Server/*.cs` and
  `/tmp/vsapi/Vintagestory.API.Common/*.cs` (regenerate with `ilspycmd
  $VINTAGE_STORY/VintagestoryLib.dll -p -o /tmp/vslib`).
