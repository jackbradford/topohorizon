# Out-of-band base distribution (clipmap multiplayer) — admin ops

**Task 4b from `readiness-and-blockers.md`.** In clipmap mode the far horizon is a
multi-level LOD **pyramid** that is too large to stream on connect (tens to
hundreds of GB for a big real-world world). So multiplayer distributes it in two
parts: the **base** is downloaded once, out of band; thereafter the server ships
only **changed grids** as players edit (M4 delta sync — see
`../../doc/planning.lod-distribution-sync.md`). This doc is the admin's how-to for
the base half.

## What the base is

Everything under the world's server-side pyramid dir:

```
<serverDataPath>/topo-horizon/<saveId>/
├── columns/               # level-0 per-block columns (the largest part)
├── nodes/                 # levels >= 1 (the coarser pyramid)
└── clipmap-manifest.bin   # base epoch + edit watermark (REQUIRED — ships with the base)
```

`<saveId>` is the savegame identifier (a UUID-ish string). The client resolves the
**same relative path** under its own data dir:
`<VintagestoryDataPath>/topo-horizon/<saveId>/`. On join, if the base is missing or
its epoch doesn't match the server's, the client logs the exact folder it wants and
renders an empty far horizon until you drop the base in.

**`clipmap-manifest.bin` must be included.** It carries the build's *base epoch*
and an empty edit map, so the client starts at the right epoch with watermark 0.
Ship it or the client will treat its base as stale.

## Build it (server, once per world)

```
/topohorizon fillbase <radius>       # pull pregenerated terrain into the level-0 base
/topohorizon buildpyramid <radius>   # fold levels 1..N; bumps the base epoch
```

`<radius>` is in chunks around the caller — cover the whole world. Both run in the
background and log progress every few seconds. Run them with the server otherwise
idle. `buildpyramid` **bumps the base epoch**, which is the signal to clients that
a previously-downloaded base is stale and must be re-fetched.

Gotcha (from project memory): `/buildpyramid` is centered on the **caller's
position**. Stand at (or teleport to) the world center before running it, and
verify coverage afterward (e.g. by node-file modification times) so you didn't
build a disc that misses the far corners.

## Package + host

```
cd <serverDataPath>/topo-horizon/
zip -r -0 <saveId>-base.zip <saveId>/     # -0: already-compressed region files; store, don't re-deflate
```

Host the zip anywhere (web/FTP/object storage) and publish the URL + the target
path. Sizes are large — for reference, the portland2 world's base is ~66 GB
(`columns/` ~41 GB + `nodes/` ~25 GB). Consider a torrent or a resumable host for
worlds that size.

## Player drop-in

1. Download + unzip so the tree lands at
   `<VintagestoryDataPath>/topo-horizon/<saveId>/` (contains `columns/`, `nodes/`,
   `clipmap-manifest.bin`).
2. Join. The client matches the base epoch, connect-syncs any edits made since the
   build, and renders the horizon from the local copy. Live edits then arrive as
   deltas — no re-download.

## When to re-distribute

Only when you **rebuild** the pyramid (`/topohorizon buildpyramid`): that bumps the
base epoch, connected clients get an epoch-mismatch warning, and everyone must grab
the new base. Ordinary player terraforming does **not** need a re-download — those
changes flow as deltas.

## v1 limitations (documented, not blockers)

- The base fetch is **manual** (download + unzip). An in-game fetcher keyed off a
  handshake-advertised URL is a natural follow-up (`planning.lod-distribution-sync.md`
  §9).
- Deltas are not radius-gated — v1 ships every edit since the client's watermark.
  Fine for a bounded world; a >world-size map would want proximity gating (§9).
