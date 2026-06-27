#!/usr/bin/env python3
"""
Translate real-world WGS84 coordinates <-> Vintage Story world block coordinates
for any heightmap built by build_heightmap.py.

The mapping is fully deterministic and world-agnostic: every world-specific
number (UTM zone, the UTM anchor of heightmap pixel (0,0), block size, sea
level) is read from that world's `<name>.meta.json` sidecar. Point `--meta` at
it.

    lat/lon --(EPSG:4326 -> UTM)--> easting/northing
            --(/ block_size, anchor at utm west/north)--> pixel (px, py)
            --(+ world origin)--> VS block (X, Z)
    vs_y = sea_level_block + round(elevation_m / meters_per_block)

CAUTION -- the world-origin override gotcha:
    meta.json records world_origin as the value passed to build_heightmap.py's
    --anchor-world-x/-z (often 0,0). A *deployed* world usually shifts pixel
    (0,0) elsewhere via worldOriginXOverride / worldOriginZOverride in its
    server topo.json (and the client topohorizon.json). Those MUST match, and
    they override the meta. If meta says (0,0), pass the deployed origin with
    --origin X Z or every result is off by that shift. (portland2: --origin
    488384 487670.)

Examples:
    # lat/lon -> game (X, Z, and Y read from the .bin if present)
    .venv/bin/python geo_coords.py --meta /path/portland2.meta.json \\
        --origin 488384 487670  45.5189 -122.6793

    # game -> lat/lon (any number of "X Z" pairs)
    .venv/bin/python geo_coords.py --meta /path/portland2.meta.json \\
        --origin 488384 487670 --inverse  507763 523851

    # in-game HUD coords (spawn-relative) -> lat/lon: pass the server's
    # DefaultSpawn x z via --hud (the HUD Y is already absolute, so it's
    # ignored here -- give only X/Z pairs).
    .venv/bin/python geo_coords.py --meta /path/portland2.meta.json \\
        --origin 488384 487670 --inverse --hud 507777 523852  14618 -9611

    # machine-readable
    .venv/bin/python geo_coords.py --meta ... --origin ... --json  45.51 -122.68

Depends only on rasterio (already required by build_heightmap.py) for the
projection -- no pyproj needed.
"""

import argparse
import json
import struct
import sys
from pathlib import Path

from rasterio.warp import transform as _rio_transform

# Water cells in a v3 .bin store their surface as -(surface_m + OFFSET), always
# <= -OFFSET so they can't collide with land (>= 0). Mirrors build_heightmap.py.
WATER_LEVEL_OFFSET = 1000


class WorldGeo:
    """Derived, world-specific transform parameters from a meta.json (+ origin)."""

    def __init__(self, meta: dict, meta_path: Path, origin=None):
        src = meta["source"]
        self.epsg = int(src.get("utm_epsg", 32600 + int(src["utm_zone"])))
        utm = src["bbox_utm"]
        self.utm_west = float(utm["west"])
        self.utm_north = float(utm["north"])
        self.block_size = float(meta["block_size_meters"])
        vert = meta["vertical"]
        self.sea_level = int(vert["sea_level_block"])
        self.v_mpb = float(vert["meters_per_block"])
        self.width = int(meta["width_pixels"])
        self.height = int(meta["height_pixels"])

        mo = meta.get("world_origin", {})
        self.meta_origin = (int(mo.get("x", 0)), int(mo.get("z", 0)))
        self.origin_x, self.origin_z = origin if origin else self.meta_origin
        self.origin_overridden = bool(origin)

        # The raw heightmap, if it sits next to the meta, enables a Y lookup.
        # Derive the basename from the meta FILENAME (robust to a stale
        # meta["name"]); fall back to the internal name.
        fname = meta_path.name
        stem = fname[:-len(".meta.json")] if fname.endswith(".meta.json") \
            else meta_path.stem
        cands = [meta_path.with_name(f"{stem}.bin"),
                 meta_path.with_name(f"{meta['name']}.bin")]
        self.bin_path = next((c for c in cands if c.exists()), None)
        self._bin_hdr = None  # (version, w, h) cached after first read

    # --- horizontal -------------------------------------------------------
    def latlon_to_world(self, lat, lon):
        xs, ys = _rio_transform("EPSG:4326", f"EPSG:{self.epsg}", [lon], [lat])
        e, n = xs[0], ys[0]
        px = (e - self.utm_west) / self.block_size
        py = (self.utm_north - n) / self.block_size
        return self.origin_x + px, self.origin_z + py

    def world_to_latlon(self, x, z):
        px = x - self.origin_x
        py = z - self.origin_z
        e = self.utm_west + px * self.block_size
        n = self.utm_north - py * self.block_size
        lons, lats = _rio_transform(f"EPSG:{self.epsg}", "EPSG:4326", [e], [n])
        return lats[0], lons[0]

    def pixel_of_world(self, x, z):
        """Nearest heightmap pixel (col, row) for a world (X, Z), or None if OOB."""
        px = round(x - self.origin_x)
        py = round(z - self.origin_z)
        if 0 <= px < self.width and 0 <= py < self.height:
            return px, py
        return None

    # --- vertical (best-effort, needs the .bin) ---------------------------
    def _bin_header(self):
        if self._bin_hdr is None:
            with open(self.bin_path, "rb") as f:
                head = f.read(16)
            if head[:4] != b"VTOP":
                raise ValueError(f"{self.bin_path}: bad magic {head[:4]!r}")
            ver, w, h = struct.unpack("<III", head[4:16])
            self._bin_hdr = (ver, w, h)
        return self._bin_hdr

    def elevation_at(self, px, py):
        """
        Return (raw_int16, kind, meters, game_y) for pixel (px, py), reading a
        single value out of the .bin. kind is 'land' | 'water' | 'bed'.
        Returns None if there is no heightmap beside the meta.
        """
        if self.bin_path is None:
            return None
        ver, w, h = self._bin_header()
        with open(self.bin_path, "rb") as f:
            f.seek(16 + (py * w + px) * 2)
            v = struct.unpack("<h", f.read(2))[0]
        if ver >= 3 and v <= -WATER_LEVEL_OFFSET:
            surf = -v - WATER_LEVEL_OFFSET
            kind, meters = "water", surf
        elif v < 0:
            kind, meters = "bed", v          # bed below sea level (raw metres)
        else:
            kind, meters = "land", v
        game_y = self.sea_level + round(meters / self.v_mpb)
        return v, kind, meters, game_y


def load_meta(meta_arg: Path):
    """Resolve --meta to a meta.json file (accepts the file or a directory)."""
    p = Path(meta_arg)
    if p.is_dir():
        hits = sorted(p.glob("*.meta.json"))
        if not hits:
            sys.exit(f"no *.meta.json found in {p}")
        if len(hits) > 1:
            sys.exit(f"multiple *.meta.json in {p}; point --meta at one:\n  " +
                     "\n  ".join(str(h) for h in hits))
        p = hits[0]
    if not p.exists():
        sys.exit(f"meta not found: {p}")
    with open(p) as f:
        return json.load(f), p


def _pairs(nums, what_a, what_b):
    if len(nums) == 0 or len(nums) % 2 != 0:
        sys.exit(f"expected one or more '{what_a} {what_b}' pairs, "
                 f"got {len(nums)} value(s)")
    return list(zip(nums[0::2], nums[1::2]))


def main(argv=None):
    p = argparse.ArgumentParser(
        description="Translate real-world lat/lon <-> Vintage Story block coords "
                    "for a build_heightmap.py world.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="Forward (default): args are 'LAT LON' pairs.  "
               "--inverse: args are 'X Z' pairs.")
    p.add_argument("--meta", required=True,
                   help="path to <name>.meta.json (or a dir containing one)")
    p.add_argument("--origin", nargs=2, type=int, metavar=("X", "Z"),
                   help="deployed world origin override (worldOriginX/ZOverride); "
                        "defaults to meta.world_origin")
    p.add_argument("--inverse", action="store_true",
                   help="treat args as game 'X Z' pairs -> lat/lon")
    p.add_argument("--hud", nargs=2, type=int, metavar=("SPAWN_X", "SPAWN_Z"),
                   help="game coords are spawn-relative in-game HUD coords: add "
                        "this spawn offset (the server's DefaultSpawn x z) to get "
                        "absolute X/Z. Forward mode also reports HUD coords. The "
                        "HUD Y is already absolute, so it is left untouched.")
    p.add_argument("--no-elev", action="store_true",
                   help="skip the elevation/Y lookup from the .bin")
    g = p.add_mutually_exclusive_group()
    g.add_argument("--tsv", action="store_true", help="tab-separated output")
    g.add_argument("--json", action="store_true", help="JSON output")
    p.add_argument("coords", nargs="+", type=float,
                   help="LAT LON pairs (or X Z pairs with --inverse)")
    args = p.parse_args(argv)

    meta, meta_path = load_meta(args.meta)
    geo = WorldGeo(meta, meta_path, origin=tuple(args.origin) if args.origin else None)

    # The override gotcha: meta says (0,0) but no --origin was given.
    if not geo.origin_overridden and geo.meta_origin == (0, 0):
        print("warning: meta.world_origin is (0,0) and no --origin given; if this "
              "world was deployed with a worldOrigin*Override the results are "
              "shifted. Pass --origin X Z to match.", file=sys.stderr)

    spawn = tuple(args.hud) if args.hud else None

    records = []
    if args.inverse:
        for ix, iz in _pairs(args.coords, "X", "Z"):
            rec = {}
            if spawn:
                rec["hud_x"], rec["hud_z"] = ix, iz
                x, z = spawn[0] + ix, spawn[1] + iz
            else:
                x, z = ix, iz
            lat, lon = geo.world_to_latlon(x, z)
            rec["x"], rec["z"] = x, z
            rec["lat"], rec["lon"] = round(lat, 6), round(lon, 6)
            px = geo.pixel_of_world(x, z)
            rec["in_region"] = px is not None
            records.append(rec)
    else:
        for lat, lon in _pairs(args.coords, "LAT", "LON"):
            xf, zf = geo.latlon_to_world(lat, lon)
            x, z = round(xf), round(zf)
            rec = {"lat": lat, "lon": lon, "x": x, "z": z}
            if spawn:
                rec["hud_x"], rec["hud_z"] = x - spawn[0], z - spawn[1]
            px = geo.pixel_of_world(x, z)
            rec["in_region"] = px is not None
            if not args.no_elev and px is not None:
                ev = geo.elevation_at(*px)
                if ev is not None:
                    _, kind, meters, game_y = ev
                    rec["kind"], rec["elev_m"], rec["y"] = kind, meters, game_y
            records.append(rec)

    if args.json:
        print(json.dumps(records, indent=2))
        return
    if args.tsv:
        for r in records:
            print("\t".join(str(v) for v in r.values()))
        return

    # Human-readable.
    for r in records:
        if args.inverse:
            tag = "" if r["in_region"] else "  [outside region]"
            if "hud_x" in r:
                src = (f"HUD {r['hud_x']:.0f}/{r['hud_z']:.0f} "
                       f"(X={r['x']:.0f} Z={r['z']:.0f})")
            else:
                src = f"X={r['x']:.0f} Z={r['z']:.0f}"
            print(f"{src}  ->  lat={r['lat']} lon={r['lon']}{tag}")
        else:
            line = f"lat={r['lat']} lon={r['lon']}  ->  X={r['x']} Z={r['z']}"
            if "hud_x" in r:
                line += f" (HUD {r['hud_x']}/{r['hud_z']})"
            if "y" in r:
                line += f" Y={r['y']} ({r['kind']} {r['elev_m']}m)"
            elif not r["in_region"]:
                line += "  [outside region]"
            print(line)


if __name__ == "__main__":
    main()
