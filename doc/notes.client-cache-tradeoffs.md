# Will we ever need a client-side LOD cache?

**Status**: open architecture question, recorded 2026-05-31. Asked while
the first full Portland pregen was running. Answer: **probably not for
the use case we're actually building**, but the levers and trigger
points are worth writing down.

The companion piece is `doc/notes.lod-storage.md`, which documents the
current server-as-source-of-truth design. This file picks up from
there and asks: when does that design break, and what would replace it?

## What the server actually sends

| Phase | Per-player rate | Total |
|---|---|---|
| Initial sync (first ~30s after join) | up to **~7 MB/sec** (700 KB/packet × ~10 packets/sec) | ~200 MB per join |
| Steady state walking around | **~50-100 KB/sec** (re-detail across boundaries + new tile crossings) | small |
| Steady state standing still | **~0** (cache-warmed, nothing to push) | nothing |

The initial-sync burst is the only "scary" number, and it's:

- **Brief** — drains to steady state in ~30 seconds for an 8192-cap
  client store.
- **Cache-friendly** — after pregen, the server reads everything from
  the coarse cache (RAM hits or single-disk-page misses), not from
  worldgen. CPU cost per pushed chunk is microseconds.
- **Per-player additive** — 4 simultaneous joins = ~28 MB/sec total,
  which a home connection (100+ Mbps = ~12 MB/sec) couldn't fully
  sustain but a colo-grade host easily can.

## When the server-side architecture stays fine

| Scenario | Verdict |
|---|---|
| Single-player (current case) | ✓ Indefinitely. The "network" is intra-process; no bandwidth at all. |
| 1-4 player co-op | ✓ Steady state is negligible. Initial-sync bursts are absorbable. |
| Public server, 5-20 players | ⚠️ Initial-sync bursts get notable. Compressing the wire format (LZ4 on `LodColumnBatch`) would halve it — quick win. |
| Public server, 50+ players | ✗ Would need client-side caching to avoid re-syncing 200 MB per player per join. |

So: for what we're actually building (a Portland-scale single-player /
small-multiplayer world), the answer is **never need to move it.**

## When you'd actually need a client cache

Three distinct triggers, in increasing severity:

1. **Re-join UX**: even small co-op feels nicer if the second join uses
   a local disk cache instead of re-syncing 200 MB from the server.
   This is the lightest-touch optimization.
2. **Public server with many players**: the server's outbound bandwidth
   and initial-sync CPU become real constraints. Client cache
   distributes the load.
3. **Render LOD for a server that doesn't have the mod**: DH's
   whole-world client-database approach. Out of scope for a
   mod-driven world like Portland.

## What the migration would look like if needed

Roughly mirrors the server's existing `LodColumnStore` but lives in the
client:

1. **Wire-format change**: add a chunk-hash field to `LodColumnGridMsg`
   so the client can tell when its cached version is stale.
2. **`ClientLodStore`**: new class, ~400 lines, same region/LRU shape
   as `LodColumnStore` but writing to a per-user-per-world directory
   like `~/.config/vintagestory/topohorizon-cache/<saveGUID>/`.
3. **Modified join flow**: client sends a "what versions do you have?"
   digest on connect; server only pushes chunks whose hash differs or
   that the client doesn't have.
4. **Cache invalidation hook**: when a block edit changes the LOD, the
   server bumps the chunk hash + broadcasts an invalidation; clients
   drop their cached version.

Cost: ~500-800 lines of code, two-way wire-protocol changes,
edit-invalidation protocol. Doable but non-trivial. Worth it only when
there's a real problem to solve.

## Pre-emptive optimizations that punt the question further

If we wanted to delay the client-cache decision without doing the full
migration, three smaller wins:

1. **LZ4-compress the `LodColumnBatch`** — ~50-70% size reduction. ~30
   lines (proto-compatible by adding one envelope wrapper). Worth
   doing speculatively for bandwidth headroom.
2. **Distance-prioritized progressive detail** — send detail-4 (cheap)
   first for everything, then refine to detail-2/3 as the player
   approaches. Same total bytes, but the user sees the LOD horizon
   "filled" in 5 seconds instead of 30. UX win, not bandwidth win.
3. **Bump `MaxColumnBatchBytes` from 700 KB to ~950 KB** to better fill
   VS's 1 MB packet cap. Smaller per-tick overhead, fewer round trips.
   Mechanical change.

## Recommendation

**Don't build the client cache unless we actually hit a problem.** It's
a meaningful complexity addition (cache consistency between server and
client is its own bug class — block edits, version skew, what happens
if the server has a different `topohorizon.json` config). The current
"server is source of truth" model is much simpler to reason about, and
for everything short of a public multiplayer server, performance is
fine.

If we want a small win soon without committing to the bigger
migration, **LZ4 compression on `LodColumnBatch`** is the right next
step. It's a self-contained ~30-line change, no protocol versioning
fuss (just wrap the existing payload), and it cuts the join-time
bandwidth roughly in half.

## How to know when to revisit

- A test multiplayer session with 4+ simultaneous fresh joins shows
  visible stalls or server log warnings about packet queue depth.
- `vstat`'s `drawn=N` count stays below the stored count for >60
  seconds after a join (initial sync genuinely slow).
- Server outbound bandwidth becomes a measured constraint (saturated
  uplink during joins).
- Someone deploys this on a public multi-player server and re-joins
  feel painful.

Until one of those happens, the architecture in
`doc/notes.lod-storage.md` is the right one.

## See also

- `doc/notes.lod-storage.md` — current server-side storage layout that
  this question is about.
- `doc/planning.full-lod-horizon.md` §2 "Storage & streaming
  architecture" — the original rationale for server-side persistence.
- `doc/commands.md` — `m2store` shows the server-side cache state;
  `vstat` shows the client-side received state. Both surfaces will be
  what gets monitored if/when we tune push bandwidth.
- `topo-horizon/src/HorizonServerMod.cs::PushColumns` — current
  per-tick push loop; the place that would change if we add hash
  digests + skip-if-cached logic.
- `topo-horizon/src/HorizonClientStoreMod.cs` — current pure-RAM
  client store; the class that a `ClientLodStore` would wrap or
  replace.
