#!/usr/bin/env python3
"""
Build a 16-bit grayscale heightmap PNG from real-world DEM data for the
Vintage Story topo mod.

Pipeline:
  fetch Copernicus GLO-30 tiles -> mosaic -> reproject to UTM
    -> resample to N m/block -> encode uint16 PNG + sidecar metadata JSON

Output goes to VINTAGE_STORY_DATA/Heightmaps/ by default, ready for the
topo mod to load at world startup.

Usage:
    pipeline/.venv/bin/python pipeline/build_heightmap.py \\
        --bbox 43.6,-124.05,46.5,-120.0 \\
        --block-size 30 \\
        --name pnw_30m
"""

import argparse
import concurrent.futures as cf
import json
import math
import os
import sys
from datetime import datetime, timezone
from pathlib import Path

import numpy as np
import rasterio
import requests
from affine import Affine
from PIL import Image
from rasterio.fill import fillnodata
from rasterio.merge import merge as rio_merge
from rasterio.warp import Resampling, reproject, transform_bounds
from tqdm import tqdm


COPERNICUS_BASE = "https://copernicus-dem-30m.s3.amazonaws.com"
TNM_API = "https://tnmaccess.nationalmap.gov/api/v1/products"
TNM_DATASET_1M = "Digital Elevation Model (DEM) 1 meter"
# DOGAMI Oregon statewide bare-earth DTM (3 ft lidar; elevation in
# International FEET; native Oregon Lambert). ArcGIS ImageServer exportImage
# reprojects to any SR server-side. Used to fill OR gaps under 3DEP 1 m.
DOGAMI_DTM_URL = ("https://gis.dogami.oregon.gov/arcgis/rest/services/lidar/"
                  "DIGITAL_TERRAIN_MODEL_MOSAIC/ImageServer/exportImage")
FEET_TO_M = 0.3048


# --- Tile naming + URLs --------------------------------------------------

def tile_name(lat_sw: int, lon_sw: int) -> str:
    """Copernicus tile filename for the SW corner integer (lat, lon)."""
    lat_s = f"N{abs(lat_sw):02d}" if lat_sw >= 0 else f"S{abs(lat_sw):02d}"
    lon_s = f"E{abs(lon_sw):03d}" if lon_sw >= 0 else f"W{abs(lon_sw):03d}"
    return f"Copernicus_DSM_COG_10_{lat_s}_00_{lon_s}_00_DEM"


def tile_url(name: str) -> str:
    return f"{COPERNICUS_BASE}/{name}/{name}.tif"


def tiles_for_bbox(south: float, west: float, north: float, east: float):
    """SW-corner-named tiles covering the bbox. Tiles are 1°×1°."""
    lat_lo = math.floor(south)
    lat_hi = math.floor(north) if north != math.floor(north) else math.floor(north) - 1
    lon_lo = math.floor(west)
    lon_hi = math.floor(east) if east != math.floor(east) else math.floor(east) - 1
    return [
        tile_name(lat, lon)
        for lat in range(lat_lo, lat_hi + 1)
        for lon in range(lon_lo, lon_hi + 1)
    ]


# --- Download ------------------------------------------------------------

def download_tile(name: str, cache_dir: Path):
    """Fetch one tile, cache to disk. Returns local path or None if missing."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    out = cache_dir / f"{name}.tif"
    if out.exists() and out.stat().st_size > 0:
        return out
    url = tile_url(name)
    r = requests.get(url, stream=True, timeout=120)
    if r.status_code == 404:
        return None
    r.raise_for_status()
    tmp = out.with_suffix(".tif.part")
    with open(tmp, "wb") as f:
        for chunk in r.iter_content(chunk_size=1 << 16):
            f.write(chunk)
    tmp.rename(out)
    return out


def download_tiles(names, cache_dir: Path, workers: int = 8):
    cache_dir.mkdir(parents=True, exist_ok=True)
    paths, missing = [], []
    with cf.ThreadPoolExecutor(max_workers=workers) as ex:
        futs = {ex.submit(download_tile, n, cache_dir): n for n in names}
        for fut in tqdm(cf.as_completed(futs), total=len(futs), desc="download"):
            name = futs[fut]
            try:
                p = fut.result()
            except Exception as e:
                print(f"  ERROR {name}: {e}", file=sys.stderr)
                missing.append(name)
                continue
            if p is None:
                missing.append(name)
            else:
                paths.append(p)
    if missing:
        print(f"  (skipped {len(missing)} missing/ocean tiles: "
              f"{', '.join(missing[:5])}{'...' if len(missing) > 5 else ''})",
              file=sys.stderr)
    return sorted(paths)


# --- Mosaic + reproject --------------------------------------------------

def _tile_id_from_3dep_url(url: str) -> str:
    """Extract the 'x50y504' position id from a 3DEP filename for deduping."""
    import re
    m = re.search(r"_x(\d+)y(\d+)_", url)
    if not m:
        return url  # fall back to whole URL — won't match anything else
    return f"x{m.group(1)}y{m.group(2)}"


def fetch_3dep_tiles_for_bbox(south, west, north, east, cache_dir, workers=4):
    """
    Query USGS TNM for 1m DEM tiles overlapping the bbox, dedupe by tile
    position (keeping most recent), and download each. Returns list of local
    paths.
    """
    bbox_str = f"{west},{south},{east},{north}"
    print(f"querying USGS TNM for 1m DEM tiles in bbox {bbox_str}...", flush=True)
    r = requests.get(
        TNM_API,
        params={
            "bbox": bbox_str,
            "datasets": TNM_DATASET_1M,
            "prodFormats": "GeoTIFF",
            "max": 500,
        },
        timeout=120,
    )
    r.raise_for_status()
    items = r.json().get("items", [])
    print(f"  TNM returned {len(items)} candidates", flush=True)
    if not items:
        return []

    # Keep all tiles from all projects. We'll mosaic newest-first with
    # method="first" so the latest data wins where it exists, and older
    # acquisitions fill the gaps where the newest project's tile is partial.
    selected = []
    for it in items:
        url = it.get("downloadURL") or it.get("urls", {}).get("TIFF")
        if not url:
            continue
        selected.append({
            "url": url,
            "publicationDate": it.get("publicationDate") or "",
            "sizeInBytes": it.get("sizeInBytes") or 0,
            "title": it.get("title", ""),
        })
    # Sort newest first so mosaic picks newest values; older fills gaps.
    selected.sort(key=lambda t: t["publicationDate"], reverse=True)

    total_bytes = sum(t["sizeInBytes"] for t in selected)
    print(f"  tiles to fetch: {len(selected)}  "
          f"total download: {total_bytes / (1024**3):.2f} GB", flush=True)
    for t in selected:
        size_mb = t["sizeInBytes"] / (1024**2)
        print(f"    {t['title'][:65]:65s}  {size_mb:7.1f} MB")

    cache_dir.mkdir(parents=True, exist_ok=True)

    def _download_one(t):
        url = t["url"]
        name = url.rsplit("/", 1)[-1]
        out = cache_dir / name
        if out.exists() and out.stat().st_size > 0:
            return out
        tmp = out.with_suffix(out.suffix + ".part")
        with requests.get(url, stream=True, timeout=600) as r2:
            r2.raise_for_status()
            with open(tmp, "wb") as f:
                for chunk in r2.iter_content(chunk_size=1 << 20):
                    f.write(chunk)
        tmp.rename(out)
        return out

    paths = []
    with cf.ThreadPoolExecutor(max_workers=workers) as ex:
        futs = {ex.submit(_download_one, t): t for t in selected}
        for fut in tqdm(cf.as_completed(futs), total=len(futs), desc="3dep dl"):
            try:
                paths.append(fut.result())
            except Exception as e:
                t = futs[fut]
                print(f"  ERROR downloading {t['title']}: {e}", file=sys.stderr)
    return sorted(paths)


def mosaic_tiles(paths, dst_path: Path) -> Path:
    print(f"mosaicking {len(paths)} tiles -> {dst_path.name}", flush=True)
    srcs = [rasterio.open(p) for p in paths]
    try:
        # method="first" keeps the first source's value at each pixel; with
        # callers sorting newest-first, newest wins and older tiles fill the
        # gaps where newer tiles have nodata.
        arr, transform = rio_merge(srcs, method="first")
        meta = srcs[0].meta.copy()
        meta.update(
            height=arr.shape[1],
            width=arr.shape[2],
            transform=transform,
            compress="deflate",
            tiled=True,
        )
        with rasterio.open(dst_path, "w", **meta) as dst:
            dst.write(arr)
    finally:
        for s in srcs:
            s.close()
    return dst_path


def reproject_to_blocks(src_path: Path, bbox_latlon, block_size_m: int,
                        utm_zone: int):
    """
    Reproject + crop + resample in a single warp into a destination array
    sized to the target block grid. Returns (array_float32, utm_bounds).
    """
    south, west, north, east = bbox_latlon
    dst_crs = f"EPSG:{32600 + utm_zone}"  # northern hemisphere UTM

    # Project the latlon corners into UTM, then snap to block_size for a
    # clean integer-pixel grid.
    utm_w, utm_s, utm_e, utm_n = transform_bounds(
        "EPSG:4326", dst_crs, west, south, east, north, densify_pts=21
    )
    utm_w = math.floor(utm_w / block_size_m) * block_size_m
    utm_s = math.floor(utm_s / block_size_m) * block_size_m
    utm_e = math.ceil(utm_e / block_size_m) * block_size_m
    utm_n = math.ceil(utm_n / block_size_m) * block_size_m

    width = int((utm_e - utm_w) / block_size_m)
    height = int((utm_n - utm_s) / block_size_m)

    print(f"output: {width} × {height} blocks @ {block_size_m} m/block "
          f"(~{width * block_size_m / 1000:.0f} km × "
          f"{height * block_size_m / 1000:.0f} km)", flush=True)
    print(f"UTM bounds (m): W={utm_w:.0f} S={utm_s:.0f} "
          f"E={utm_e:.0f} N={utm_n:.0f}", flush=True)

    # Row 0 is the NORTH edge: row stride is -block_size_m.
    dst_transform = Affine(
        block_size_m, 0, utm_w,
        0, -block_size_m, utm_n,
    )

    dst = np.zeros((height, width), dtype=np.float32)

    with rasterio.open(src_path) as src:
        reproject(
            source=rasterio.band(src, 1),
            destination=dst,
            src_transform=src.transform,
            src_crs=src.crs,
            dst_transform=dst_transform,
            dst_crs=dst_crs,
            resampling=Resampling.bilinear,
            num_threads=os.cpu_count() or 4,
        )

    return dst, (utm_w, utm_s, utm_e, utm_n), dst_transform, dst_crs


# --- Encode --------------------------------------------------------------

# --- OSM water mask -----------------------------------------------------

OVERPASS_URL = "https://overpass-api.de/api/interpreter"
# Mirrors tried in round-robin on failure — the main instance 504s/429s often.
OVERPASS_MIRRORS = [
    "https://overpass-api.de/api/interpreter",
    "https://overpass.kumi.systems/api/interpreter",
    "https://overpass.osm.ch/api/interpreter",
]


def _overpass_elements(query, south, west, north, east):
    """
    Run an Overpass query, caching the raw JSON by bbox and retrying across
    mirrors — the water data is deterministic per bbox, so rebuilds should
    never re-hit the (flaky) API. Use --skip-water-mask to bypass entirely.
    """
    import time
    cache_dir = Path.home() / ".cache" / "vs-topo-tiles" / "overpass"
    cache_dir.mkdir(parents=True, exist_ok=True)
    key = f"water_{south:.5f}_{west:.5f}_{north:.5f}_{east:.5f}.json".replace("-", "m")
    cache = cache_dir / key
    if cache.exists() and cache.stat().st_size > 0:
        print(f"  (using cached overpass response {cache.name})", flush=True)
        return json.loads(cache.read_text()).get("elements", [])
    headers = {
        "Content-Type": "text/plain; charset=utf-8",
        "User-Agent": "vs-topo-pipeline/0.1 (Vintage Story mod toolchain)",
    }
    last = None
    for attempt in range(6):
        url = OVERPASS_MIRRORS[attempt % len(OVERPASS_MIRRORS)]
        try:
            r = requests.post(url, data=query.encode("utf-8"),
                              headers=headers, timeout=240)
            r.raise_for_status()
            data = r.json()
            cache.write_text(json.dumps(data))
            return data.get("elements", [])
        except Exception as ex:
            last = ex
            print(f"  overpass {url} attempt {attempt + 1}/6 failed: {ex}", flush=True)
            time.sleep(5 * (attempt + 1))
    raise RuntimeError(
        f"all overpass mirrors failed ({last}); rerun, or use --skip-water-mask")

# Bed depth (meters below sea level) by OSM tag. Negative values encode
# water-bed elevation in our int16 format. These are visual choices, not
# bathymetric truth — tune freely.
_WATER_DEPTHS = {
    "stream":    -3,
    "canal":     -5,
    "river":    -10,
    "lake":      -8,
    "reservoir":-15,
    "pond":      -3,
    "default":   -8,
}

# When OSM returns rivers as centerlines (LineString) rather than polygons,
# buffer them to this width in meters before rasterizing. Width by tag.
_RIVER_WIDTHS = {
    "stream":   8,
    "canal":   12,
    "river":   60,   # generic; the Sandy / Tualatin will look about right
    "default": 30,
}


def _depth_for_tags(tags: dict) -> int:
    """Pick a bed depth for a water feature based on OSM tags."""
    natural = tags.get("natural")
    water = tags.get("water")
    waterway = tags.get("waterway")
    if waterway in _WATER_DEPTHS:
        return _WATER_DEPTHS[waterway]
    if natural == "water":
        if water in _WATER_DEPTHS:
            return _WATER_DEPTHS[water]
    return _WATER_DEPTHS["default"]


def _width_for_tags(tags: dict) -> float:
    """Pick a buffer width (m) for a water line."""
    waterway = tags.get("waterway")
    if waterway in _RIVER_WIDTHS:
        return _RIVER_WIDTHS[waterway]
    return _RIVER_WIDTHS["default"]


def fetch_water_features(south, west, north, east):
    """
    Returns a list of (depth_meters, shapely_geom_wgs84, tags) tuples.
    Geometries are in EPSG:4326 (lon/lat). Polygons stay as polygons; lines
    are returned as LineString for later buffering.
    """
    from shapely.geometry import Polygon, LineString  # local import keeps cold-start fast
    from shapely.ops import polygonize, unary_union

    query = f"""
    [out:json][timeout:90];
    (
      way["natural"="water"]({south},{west},{north},{east});
      way["waterway"~"^(river|canal|stream)$"]({south},{west},{north},{east});
      relation["natural"="water"]({south},{west},{north},{east});
    );
    out geom;
    """
    print(f"querying overpass for water in bbox...", flush=True)
    elements = _overpass_elements(query, south, west, north, east)
    print(f"  overpass returned {len(elements)} elements", flush=True)

    features = []
    n_poly = n_line = n_skip = n_rel = 0
    for el in elements:
        tags = el.get("tags", {})

        # natural=water on big rivers (Willamette, Columbia) + many lakes is
        # mapped as a multipolygon RELATION, not a closed way. Overpass
        # `out geom` carries each member's geometry; stitch the outer member
        # ways into ring(s) (polygonize) and subtract inner rings (islands) to
        # recover the REAL water footprint. Without this we fell back to the
        # buffered river centerline — ~60 m vs the Willamette's true ~420 m.
        if el["type"] == "relation":
            outers, inners = [], []
            for mb in el.get("members", []):
                g = mb.get("geometry") or []
                if len(g) >= 2:
                    ln = LineString([(p["lon"], p["lat"]) for p in g])
                    (inners if mb.get("role") == "inner" else outers).append(ln)
            rings = list(polygonize(outers))
            if not rings:
                n_skip += 1
                continue
            poly = unary_union(rings)
            holes = list(polygonize(inners))
            if holes:
                poly = poly.difference(unary_union(holes))
            if poly.is_valid and not poly.is_empty:
                features.append((_depth_for_tags(tags), poly, tags))
                n_rel += 1
            else:
                n_skip += 1
            continue

        geom = el.get("geometry")
        if not geom:
            n_skip += 1
            continue

        if el["type"] == "way":
            coords = [(g["lon"], g["lat"]) for g in geom]
            if len(coords) < 2:
                n_skip += 1
                continue
            depth = _depth_for_tags(tags)
            # Closed way → polygon, open way → line
            if len(coords) >= 4 and coords[0] == coords[-1]:
                try:
                    poly = Polygon(coords)
                    if poly.is_valid and not poly.is_empty:
                        features.append((depth, poly, tags))
                        n_poly += 1
                        continue
                except Exception:
                    pass
            try:
                line = LineString(coords)
                features.append((depth, line, tags))
                n_line += 1
            except Exception:
                n_skip += 1

    print(f"  parsed {n_poly} way-polygons, {n_rel} relation-multipolygons, "
          f"{n_line} lines (skipped {n_skip})", flush=True)
    return features


def apply_water_mask(elevation, dst_transform, dst_crs, bbox_latlon):
    """
    Rasterize OSM water features onto the elevation grid, overriding cells
    with their tag-derived bed depth. Modifies `elevation` in place and
    returns it for chaining.
    """
    from shapely.geometry import LineString
    from rasterio.features import rasterize
    from rasterio.warp import transform_geom

    south, west, north, east = bbox_latlon
    features = fetch_water_features(south, west, north, east)
    if not features:
        print("  no water features found; mask skipped", flush=True)
        return elevation

    # Transform each geometry into UTM and buffer lines. Group by depth so we
    # can rasterize each depth band as one pass (shallow → deep so deep wins
    # on overlap).
    by_depth: dict[int, list] = {}
    for depth, geom, tags in features:
        utm_geom = transform_geom("EPSG:4326", dst_crs, geom.__geo_interface__)
        if utm_geom["type"] == "LineString":
            # Re-hydrate as shapely to buffer, then back to GeoJSON for rasterize
            from shapely.geometry import shape as shp_from_geo
            line = shp_from_geo(utm_geom)
            width = _width_for_tags(tags)
            buffered = line.buffer(width / 2.0)
            utm_geom = buffered.__geo_interface__
        by_depth.setdefault(depth, []).append(utm_geom)

    h, w = elevation.shape
    total_masked = 0
    for depth in sorted(by_depth.keys(), reverse=True):  # shallow first, deep last
        shapes = by_depth[depth]
        mask = rasterize(
            shapes, out_shape=(h, w), transform=dst_transform,
            fill=0, default_value=1, dtype=np.uint8,
        )
        n = int((mask == 1).sum())
        if n > 0:
            elevation[mask == 1] = depth
            total_masked += n
            print(f"  applied depth {depth:>4} m to {n:>10,} cells ({len(shapes)} shapes)", flush=True)
    pct = 100.0 * total_masked / (h * w)
    print(f"  water cells: {total_masked:,} ({pct:.2f}% of grid)", flush=True)
    return elevation


# --- Encoding -----------------------------------------------------------

def _to_int16(array: np.ndarray, nodata: int = 0) -> np.ndarray:
    """
    Coerce to signed int16. NaN and out-of-Earth-range values become
    `nodata`. Source DEMs often encode their own nodata as large-magnitude
    sentinels (-999999.0 in 3DEP, -32768.0 in some Copernicus tiles) — clamp
    those to nodata before they clip to int16's floor.

    Real Earth elevations: -432 m (Dead Sea) to +8848 m (Everest). Anything
    outside [-500, 10000] is a sentinel, not data.
    """
    arr = np.where(
        np.isnan(array) | (array < -500) | (array > 10000),
        nodata,
        array,
    )
    return np.clip(arr, -32768, 32767).astype(np.int16)


def report_and_preview(array: np.ndarray, out_dir: Path, name: str,
                       preview_px: int = 2000):
    """
    Coverage report + a small downsampled RGB preview so the map can be
    eyeballed BEFORE the long pre-gen. nodata (NaN / out-of-Earth sentinels)
    encodes to 0 = flat sea level, so it's worth knowing how much there is
    and where. Preview: land = grayscale by elevation, water (negative bed)
    = blue, nodata = red (coverage holes jump out).
    """
    h, w = array.shape
    total = h * w
    nodata = np.isnan(array) | (array < -500) | (array > 10000)
    nd = int(nodata.sum())
    print(f"coverage: {total - nd:,}/{total:,} cells have data "
          f"({100.0 * (total - nd) / total:.2f}%);  "
          f"nodata->flat-sea-level: {nd:,} ({100.0 * nd / total:.2f}%)",
          flush=True)

    step = max(1, max(h, w) // preview_px)
    sub = array[::step, ::step]
    sh, sw = sub.shape
    nd_s = np.isnan(sub) | (sub < -500) | (sub > 10000)
    water_s = (~nd_s) & (sub < 0)
    land_s = (~nd_s) & (sub >= 0)

    rgb = np.zeros((sh, sw, 3), dtype=np.uint8)
    if land_s.any():
        lmax = max(1.0, float(sub[land_s].max()))
        vals = np.clip(40 + 215 * (sub[land_s] / lmax), 40, 255).astype(np.uint8)
        rgb[land_s] = np.stack([vals] * 3, axis=-1)
    rgb[water_s] = (40, 90, 200)   # blue water
    rgb[nd_s] = (220, 40, 40)      # red = nodata / coverage holes
    prev = out_dir / f"{name}_preview.png"
    Image.fromarray(rgb).save(prev, "PNG", optimize=True)
    print(f"wrote preview: {prev}  ({sw}x{sh}px, 1px~{step} m; "
          f"land=grey water=blue nodata=red)", flush=True)


def encode_png(array: np.ndarray, dst_path: Path, nodata: int = 0):
    """
    Encode meters → uint16 PNG for human inspection (QGIS, GIMP). The PNG is
    unsigned, so negative water cells get clamped to 0 — depth information is
    only preserved in the .bin sibling.
    """
    arr = np.where(np.isnan(array) | (array < 0), nodata, array)
    arr = np.clip(arr, 0, 65535).astype(np.uint16)
    Image.fromarray(arr).save(dst_path, "PNG", optimize=True)
    print(f"wrote PNG: {dst_path}  "
          f"min={int(arr.min())} max={int(arr.max())} "
          f"mean={arr.mean():.1f} m", flush=True)


def encode_bin(array: np.ndarray, dst_path: Path, nodata: int = 0):
    """
    Raw little-endian int16 elevations for fast C# loading. Format v2:

        offset 0:  4 bytes  "VTOP" magic
        offset 4:  uint32   format version (2 = signed int16)
        offset 8:  uint32   width  (pixels / VS blocks east-west)
        offset 12: uint32   height (pixels / VS blocks north-south)
        offset 16: width*height*2 bytes  int16 LE meters from sea level,
                                         row-major NW→SE. Negative = water
                                         bed below sea level. Positive = land.
    """
    arr = _to_int16(array, nodata).astype("<i2", copy=False)
    h, w = arr.shape
    with open(dst_path, "wb") as f:
        f.write(b"VTOP")
        f.write(np.uint32(2).tobytes())
        f.write(np.uint32(w).tobytes())
        f.write(np.uint32(h).tobytes())
        f.write(arr.tobytes())
    size_mb = dst_path.stat().st_size / (1024 * 1024)
    print(f"wrote BIN: {dst_path}  ({size_mb:.1f} MB, "
          f"min={int(arr.min())} max={int(arr.max())})", flush=True)


def write_meta(meta_path: Path, *, name: str, width: int, height: int,
               block_size_m: int, vertical_m_per_block: int,
               sea_level_block: int, utm_zone: int, utm_bounds,
               bbox_latlon, source: str = "Copernicus GLO-30",
               anchor_world_x: int = 0,
               anchor_world_z: int = 0):
    south, west, north, east = bbox_latlon
    payload = {
        "schema_version": 1,
        "name": name,
        "generated_at": datetime.now(timezone.utc).isoformat(),
        "width_pixels": width,
        "height_pixels": height,
        "block_size_meters": block_size_m,
        "world_origin": {
            "x": anchor_world_x,
            "z": anchor_world_z,
            "description": "Heightmap pixel (0,0) lands at this VS world (X,Z). NW corner of region.",
        },
        "elevation": {
            "encoding": "meters_unsigned_uint16",
            "scale_meters_per_unit": 1.0,
            "offset_meters": 0,
            "sea_level_meters": 0,
            "nodata_value": 0,
        },
        "vertical": {
            "meters_per_block": vertical_m_per_block,
            "sea_level_block": sea_level_block,
            "formula": "vs_y = sea_level_block + round(elevation_meters / meters_per_block)",
        },
        "source": {
            "dem": source,
            "bbox_wgs84": {
                "south": south, "west": west, "north": north, "east": east,
            },
            "bbox_utm": {
                "west": utm_bounds[0], "south": utm_bounds[1],
                "east": utm_bounds[2], "north": utm_bounds[3],
            },
            "utm_zone": utm_zone,
            "utm_epsg": 32600 + utm_zone,
        },
    }
    with open(meta_path, "w") as f:
        json.dump(payload, f, indent=2)
    print(f"wrote meta: {meta_path}", flush=True)


# --- DOGAMI gap fill (Oregon 3 ft DTM) ----------------------------------

def fetch_dogami_fill(bbox_latlon, utm_zone, cache_dir, tile_px=2048,
                      ref_vrt=None, covered_thresh=0.98, delay=0.25):
    """
    Fill OR gaps with DOGAMI's statewide bare-earth DTM (3 ft lidar) via its
    ArcGIS ImageServer exportImage API — requested directly in UTM (server
    reprojects from Oregon Lambert) at 1 m, tiled, elevation converted
    FEET->METERS. Returns local GeoTIFF paths to list UNDER the 3DEP tiles
    (3DEP wins where it exists; DOGAMI fills the holes). Oregon only — tiles
    that come back all-nodata (outside OR coverage) are skipped.
    """
    import io
    import time
    import requests
    import rasterio
    # Gap-aware: only fetch where the 3DEP reference VRT has no data, so we
    # don't re-pull the covered core (or empty WA) from DOGAMI's public server.
    refsrc = rasterio.open(ref_vrt) if ref_vrt else None
    # Request DOGAMI in the SAME CRS as 3DEP (read from the ref VRT). CRITICAL:
    # gdalbuildvrt SKIPS any tile whose CRS differs from the first tile's, so
    # mixing WGS84/UTM (32610) DOGAMI with NAD83/UTM (26910) 3DEP silently
    # drops a whole set. Matching the ref CRS keeps the mosaic homogeneous.
    auth = refsrc.crs.to_authority() if (refsrc is not None and refsrc.crs) else None
    fill_epsg = int(auth[1]) if (auth and auth[0] == "EPSG") else (32600 + utm_zone)
    dst_crs = f"EPSG:{fill_epsg}"
    w0, s0, e0, n0 = transform_bounds(
        "EPSG:4326", dst_crs,
        bbox_latlon[1], bbox_latlon[0], bbox_latlon[3], bbox_latlon[2], densify_pts=21)
    w0, s0, e0, n0 = math.floor(w0), math.floor(s0), math.ceil(e0), math.ceil(n0)
    cache_dir.mkdir(parents=True, exist_ok=True)
    xs = list(range(int(w0), int(e0), tile_px))
    ys = list(range(int(s0), int(n0), tile_px))
    print(f"fetching DOGAMI DTM fill (OR 3ft->1m, feet->m), gap-aware: up to {len(xs)*len(ys)} tiles...", flush=True)
    paths, empty, failed, covered = [], 0, 0, 0
    for x in xs:
        x1 = min(x + tile_px, int(e0))
        for y in ys:
            y1 = min(y + tile_px, int(n0))
            out = cache_dir / f"dogami_{x}_{y}.tif"
            if out.exists() and out.stat().st_size > 0:
                paths.append(out)
                continue
            if refsrc is not None:
                SN = 32   # cheap 32x32 probe of the 3DEP VRT over this tile
                tf = Affine((x1 - x) / SN, 0, x, 0, -(y1 - y) / SN, y1)
                samp = np.full((SN, SN), -1e9, dtype="float32")
                reproject(source=rasterio.band(refsrc, 1), destination=samp,
                          src_transform=refsrc.transform, src_crs=refsrc.crs,
                          dst_transform=tf, dst_crs=dst_crs,
                          resampling=Resampling.nearest)
                if float(((samp > -500) & (samp < 10000)).mean()) >= covered_thresh:
                    covered += 1                # 3DEP already has this tile
                    continue
            params = dict(bbox=f"{x},{y},{x1},{y1}", bboxSR=fill_epsg, imageSR=fill_epsg,
                          size=f"{x1 - x},{y1 - y}", format="tiff", pixelType="F32",
                          f="image", noData=-9999)
            data = None
            for attempt in range(4):   # ImageServer 500s intermittently under load
                try:
                    r = requests.get(DOGAMI_DTM_URL, params=params, timeout=180)
                    r.raise_for_status()
                    if not r.headers.get("content-type", "").startswith("image"):
                        raise RuntimeError(f"non-image response: {r.text[:120]}")
                    data = r.content
                    break
                except Exception as ex:
                    if attempt == 3:
                        print(f"  DOGAMI tile ({x},{y}) failed: {ex}", flush=True)
                        failed += 1
                    else:
                        time.sleep(1.0 * (attempt + 1))
            if data is None:
                continue
            with rasterio.open(io.BytesIO(data)) as ds:
                a = ds.read(1)
                prof = ds.profile
            m = np.where(a == -9999.0, -9999.0, a * FEET_TO_M).astype("float32")
            if not np.any(m != -9999.0):
                empty += 1                      # outside OR coverage
                continue
            prof.update(dtype="float32", nodata=-9999.0, compress="deflate", tiled=True)
            with rasterio.open(out, "w", **prof) as dst:
                dst.write(m, 1)
            paths.append(out)
            time.sleep(delay)                   # be polite to the public server
    if refsrc is not None:
        refsrc.close()
    print(f"  DOGAMI fill: {len(paths)} tiles with data "
          f"({covered} already-covered/skipped, {empty} empty, {failed} failed)", flush=True)
    return paths


# --- Streaming (out-of-core) build --------------------------------------

def build_vrt(paths, vrt_path: Path) -> Path:
    """
    Build a GDAL VRT over the source tiles — a virtual mosaic, no array in
    RAM (vs rio_merge, which materializes the whole mosaic). Reproject then
    reads tiles lazily through it. Tiles arrive newest-first; we list them
    oldest-first so the newest ends up on top and its nodata lets older tiles
    fill gaps — matching rio_merge(method='first', newest-first).
    """
    import subprocess
    # Drop tiles that downloaded empty (TNM sometimes lists 0-byte products,
    # e.g. duplicate "WA Western South 2016" records) — they'd break the VRT.
    good = []
    for p in paths:
        try:
            if Path(p).stat().st_size > 0:
                good.append(p)
            else:
                print(f"  skipping empty tile: {Path(p).name}", flush=True)
        except OSError:
            pass
    ordered = list(reversed(good))
    listfile = vrt_path.with_suffix(".vrt.txt")
    listfile.write_text("\n".join(str(p) for p in ordered))
    print(f"building VRT over {len(ordered)} tiles -> {vrt_path.name}", flush=True)
    res = subprocess.run(
        ["gdalbuildvrt", "-overwrite",
         "-input_file_list", str(listfile), str(vrt_path)],
        check=True, capture_output=True, text=True,
    )
    listfile.unlink(missing_ok=True)
    # gdalbuildvrt SILENTLY skips tiles whose CRS differs from the first
    # tile's (only a warning, exit 0) — that once dropped all 67 3DEP tiles
    # when DOGAMI (32610) was mixed with 3DEP (26910). Make it fatal.
    skipped = [ln for ln in (res.stderr + res.stdout).splitlines()
               if "heterogeneous projection" in ln or "Skipping" in ln]
    if skipped:
        raise RuntimeError(
            f"gdalbuildvrt skipped {len(skipped)} tile(s) — the mosaic would be "
            f"incomplete (CRS mismatch?):\n  " + "\n  ".join(skipped[:5]))
    return vrt_path


def compute_dst_grid(bbox_latlon, block_size_m: int, utm_zone: int):
    """Destination grid geometry only (no allocation). Mirrors reproject_to_blocks."""
    south, west, north, east = bbox_latlon
    dst_crs = f"EPSG:{32600 + utm_zone}"
    utm_w, utm_s, utm_e, utm_n = transform_bounds(
        "EPSG:4326", dst_crs, west, south, east, north, densify_pts=21)
    utm_w = math.floor(utm_w / block_size_m) * block_size_m
    utm_s = math.floor(utm_s / block_size_m) * block_size_m
    utm_e = math.ceil(utm_e / block_size_m) * block_size_m
    utm_n = math.ceil(utm_n / block_size_m) * block_size_m
    width = int((utm_e - utm_w) / block_size_m)
    height = int((utm_n - utm_s) / block_size_m)
    dst_transform = Affine(block_size_m, 0, utm_w, 0, -block_size_m, utm_n)
    return width, height, (utm_w, utm_s, utm_e, utm_n), dst_transform, dst_crs


# Hydro-flatten: water cells carry their OWN surface elevation (not one global
# flood level), encoded in the int16 .bin (format v3) as -(surface_m + OFFSET),
# always <= -OFFSET so it can't collide with land (>= 0 here). The topo mod
# decodes it: rock up to (surface - waterDepthBlocks), water up to surface — so
# a stream sits flat at its altitude with a shallow bed, no absolute-carve trench.
WATER_LEVEL_OFFSET = 1000


def prepare_water_geoms(bbox_latlon, dst_crs):
    """Fetch OSM water once + project to UTM (lines buffered to a width). Returns
    a flat list of UTM geoms = the water FOOTPRINT. Each cell's water surface
    comes from the drainage surface (hydro-flatten), not a per-feature depth."""
    from rasterio.warp import transform_geom
    from shapely.geometry import shape as shp_from_geo
    south, west, north, east = bbox_latlon
    features = fetch_water_features(south, west, north, east)
    if not features:
        print("  no water features found; mask skipped", flush=True)
        return []
    geoms = []
    for _depth, geom, tags in features:
        utm_geom = transform_geom("EPSG:4326", dst_crs, geom.__geo_interface__)
        if utm_geom["type"] == "LineString":
            line = shp_from_geo(utm_geom)
            utm_geom = line.buffer(_width_for_tags(tags) / 2.0).__geo_interface__
        geoms.append(utm_geom)
    return geoms


def rasterize_water_mask(geoms, shape, band_transform):
    """Boolean water-footprint mask for one band."""
    from rasterio.features import rasterize
    if not geoms:
        return np.zeros(shape, dtype=bool)
    m = rasterize(geoms, out_shape=shape, transform=band_transform,
                  fill=0, default_value=1, dtype=np.uint8)
    return m == 1


def compute_drainage_surface(vrt_path, width, height, utm_bounds,
                             block_size_m, dst_crs, coarsen=32):
    """
    Coarse 'valley-floor' surface (meters from sea) = each water cell's flat
    water level (the hydro-flatten core). Reproject the DEM to a coarse grid
    taking the MIN per cell (the local low ground ~= the water surface; robust
    to lidar nodata-over-water, which falls back to the lowest bank), then fill
    coarse gaps. Bilinear-sampled per water cell at build time. Small
    (~width/coarsen x height/coarsen) so it stays in RAM.
    """
    utm_w, utm_s, utm_e, utm_n = utm_bounds
    cstep = block_size_m * coarsen
    cw = (width + coarsen - 1) // coarsen
    ch = (height + coarsen - 1) // coarsen
    ctf = Affine(cstep, 0, utm_w, 0, -cstep, utm_n)
    coarse = np.full((ch, cw), np.nan, dtype=np.float32)
    with rasterio.open(vrt_path) as src:
        reproject(source=rasterio.band(src, 1), destination=coarse,
                  src_transform=src.transform, src_crs=src.crs,
                  dst_transform=ctf, dst_crs=dst_crs,
                  resampling=Resampling.min, num_threads=os.cpu_count() or 4)
    bad = np.isnan(coarse) | (coarse < -500) | (coarse > 10000)
    if bad.any():
        coarse = fillnodata(coarse, mask=(~bad).astype("uint8"),
                            max_search_distance=max(cw, ch), smoothing_iterations=0)
        coarse = np.where(np.isnan(coarse) | (coarse < -500) | (coarse > 10000),
                          0.0, coarse).astype(np.float32)
    print(f"  drainage surface: {cw}x{ch} coarse cells @ {cstep} m "
          f"(min={float(coarse.min()):.0f} max={float(coarse.max()):.0f} m)", flush=True)
    return coarse


def sample_drainage_band(coarse, coarsen, r0, nrows, width):
    """Bilinear-upsample the coarse drainage surface to a (nrows x width) band."""
    ch, cw = coarse.shape
    if ch < 2 or cw < 2:
        return np.full((nrows, width), float(coarse.reshape(-1)[0]), dtype=np.float32)
    fr = (np.arange(r0, r0 + nrows, dtype=np.float32) + 0.5) / coarsen - 0.5
    fc = (np.arange(width, dtype=np.float32) + 0.5) / coarsen - 0.5
    ri = np.clip(np.floor(fr).astype(np.int32), 0, ch - 2)
    ci = np.clip(np.floor(fc).astype(np.int32), 0, cw - 2)
    wr = (fr - ri).reshape(-1, 1)
    wc = (fc - ci).reshape(1, -1)
    c00 = coarse[np.ix_(ri, ci)]; c01 = coarse[np.ix_(ri, ci + 1)]
    c10 = coarse[np.ix_(ri + 1, ci)]; c11 = coarse[np.ix_(ri + 1, ci + 1)]
    top = c00 * (1 - wc) + c01 * wc
    bot = c10 * (1 - wc) + c11 * wc
    return (top * (1 - wr) + bot * wr).astype(np.float32)


def grade_beaches(elev, is_water, surf, width, slope):
    """
    Soften steep DRY banks into beaches. Topographic lidar leaves real banks
    as honest terrain (often a steep cut bank / seawall once the wide river
    submerges the gentle toe), which reads as a cliff at the shore. This caps
    each land cell's height at a gentle ramp rising from the nearest water
    surface: height = min(natural, water_surface + dist_to_water * slope), for
    cells within `width` of water. Already-gentle shores (below the ramp) are
    untouched; only banks steeper than the ramp get pulled down.

    dist_to_water + nearest water surface come from a bounded grassfire: seed
    `cap` = surface at water cells, +inf at land, then propagate outward one
    cell per iteration (Jacobi, so the reach is exactly `width` cells), adding
    `slope` of height each step. cap[cell] then equals the lowest
    surface+dist*slope over all water within `width`.
    """
    INF = np.float32(1e9)
    s = np.float32(slope)
    a = np.where(is_water, surf.astype(np.float32), INF)
    b = np.empty_like(a)
    for _ in range(int(width)):
        np.copyto(b, a)
        np.minimum(b[1:, :],  a[:-1, :] + s, out=b[1:, :])
        np.minimum(b[:-1, :], a[1:, :]  + s, out=b[:-1, :])
        np.minimum(b[:, 1:],  a[:, :-1] + s, out=b[:, 1:])
        np.minimum(b[:, :-1], a[:, 1:]  + s, out=b[:, :-1])
        a, b = b, a
    out = elev.copy()
    land = ~is_water
    np.minimum(out, a, out=out, where=land)   # cap only dry land; +inf elsewhere = no-op
    return out


def build_streaming(vrt_path, bbox_latlon, block_size_m, utm_zone, water_geoms,
                    bin_path: Path, preview_path: Path, band_rows: int,
                    preview_px: int = 2000, fill_voids: bool = True,
                    fill_search: int = 200, fill_halo: int = 64,
                    drain_coarsen: int = 32, beach_width: int = 0,
                    beach_slope: float = 0.5):
    """
    Out-of-core build: process the grid in horizontal row-bands — reproject
    (lazily from the VRT) + water-mask + int16, appending each band's rows to
    the .bin. RAM is bounded by one band (~band_rows x width), independent of
    total map size. Each band reprojects with the global dst_transform shifted
    down by r0 rows, so bands stitch seamlessly (reproject samples the source
    per dst pixel — no dst-neighbor dependency, no halo needed). Returns
    (width, height, utm_bounds).
    """
    width, height, utm_bounds, _dt, dst_crs = compute_dst_grid(
        bbox_latlon, block_size_m, utm_zone)
    utm_w, utm_s, utm_e, utm_n = utm_bounds
    print(f"output: {width} x {height} blocks @ {block_size_m} m/block "
          f"(~{width*block_size_m/1000:.0f} x {height*block_size_m/1000:.0f} km); "
          f"streaming in {band_rows}-row bands", flush=True)

    # Hydro-flatten: precompute the coarse valley-floor surface once (water
    # cells get their flat level from it, bilinear-sampled per band).
    drainage = (compute_drainage_surface(vrt_path, width, height, utm_bounds,
                                         block_size_m, dst_crs, drain_coarsen)
                if water_geoms else None)

    step = max(1, max(height, width) // preview_px)
    prev_w = (width + step - 1) // step
    prev_h = (height + step - 1) // step
    prev_elev = np.full((prev_h, prev_w), np.nan, dtype=np.float32)
    prev_water = np.zeros((prev_h, prev_w), dtype=bool)
    nodata_total = 0
    water_total = 0
    filled_total = 0

    with rasterio.open(vrt_path) as src, open(bin_path, "wb") as out:
        out.write(b"VTOP")
        out.write(np.uint32(3).tobytes())   # v3: water cells = -(surface+OFFSET)
        out.write(np.uint32(width).tobytes())
        out.write(np.uint32(height).tobytes())

        for r0 in range(0, height, band_rows):
            nrows = min(band_rows, height - r0)
            band_tf = Affine(block_size_m, 0, utm_w,
                             0, -block_size_m, utm_n - r0 * block_size_m)
            if fill_voids:
                # Reproject with a vertical halo, then inpaint nodata holes
                # from surrounding terrain so DEM voids become smooth slope
                # (not a flat-sea-level cell that later floods to a water pit).
                # The halo lets voids straddling a band edge fill seamlessly;
                # any void wider than the search distance keeps its residual
                # nodata and falls back to sea-level fill as before.
                h0 = min(fill_halo, r0)
                h1 = min(fill_halo, height - (r0 + nrows))
                halo_tf = Affine(block_size_m, 0, utm_w,
                                 0, -block_size_m, utm_n - (r0 - h0) * block_size_m)
                dstH = np.zeros((h0 + nrows + h1, width), dtype=np.float32)
                reproject(
                    source=rasterio.band(src, 1), destination=dstH,
                    src_transform=src.transform, src_crs=src.crs,
                    dst_transform=halo_tf, dst_crs=dst_crs,
                    resampling=Resampling.bilinear,
                    num_threads=os.cpu_count() or 4,
                )
                voids = np.isnan(dstH) | (dstH < -500) | (dstH > 10000)
                band_pre = int(voids[h0:h0 + nrows].sum())   # core holes pre-fill
                if voids.any():
                    dstH = fillnodata(dstH, mask=(~voids).astype("uint8"),
                                      max_search_distance=fill_search,
                                      smoothing_iterations=0)
                # Beach-grading: cap steep dry banks near water into gentle
                # ramps. Done on the HALO'd band so water just outside the core
                # rows still pulls banks down seamlessly (fill_halo >= beach_width).
                if beach_width > 0 and water_geoms and drainage is not None:
                    iswH = rasterize_water_mask(water_geoms, dstH.shape, halo_tf)
                    if iswH.any():
                        surfH = sample_drainage_band(
                            drainage, drain_coarsen, r0 - h0, dstH.shape[0], width)
                        surfH = np.clip(np.nan_to_num(surfH, nan=0.0), 0, 12000)
                        dstH = grade_beaches(dstH, iswH, surfH, beach_width, beach_slope)
                dst = np.ascontiguousarray(dstH[h0:h0 + nrows])
            else:
                band_pre = 0
                dst = np.zeros((nrows, width), dtype=np.float32)
                reproject(
                    source=rasterio.band(src, 1), destination=dst,
                    src_transform=src.transform, src_crs=src.crs,
                    dst_transform=band_tf, dst_crs=dst_crs,
                    resampling=Resampling.bilinear,
                    num_threads=os.cpu_count() or 4,
                )
            # nodata accounting on the land DEM (before water encoding)
            band_nd = int((np.isnan(dst) | (dst < -500) | (dst > 10000)).sum())
            nodata_total += band_nd
            filled_total += max(0, band_pre - band_nd)

            # encode int16: land = elevation (nodata->0); water cells =
            # -(hydro-flattened surface + OFFSET) so the mod floods each to its level
            i16 = _to_int16(dst)
            is_water = (rasterize_water_mask(water_geoms, (nrows, width), band_tf)
                        if water_geoms else None)
            if is_water is not None and is_water.any():
                surf = sample_drainage_band(drainage, drain_coarsen, r0, nrows, width)
                surf = np.clip(np.nan_to_num(surf, nan=0.0), 0, 12000)
                wenc = np.clip(-(np.rint(surf).astype(np.int32) + WATER_LEVEL_OFFSET),
                               -32768, 32767).astype(np.int16)
                i16[is_water] = wenc[is_water]
                water_total += int(is_water.sum())

            g = ((r0 + step - 1) // step) * step   # first preview row in this band
            while g < r0 + nrows:
                prev_elev[g // step] = dst[g - r0, ::step]
                if is_water is not None:
                    prev_water[g // step] = is_water[g - r0, ::step]
                g += step

            out.write(i16.astype("<i2", copy=False).tobytes())
            print(f"\r  band rows {r0 + nrows}/{height}    ", end="", flush=True)
    print()

    total = width * height
    print(f"coverage: {total - nodata_total:,}/{total:,} cells have data "
          f"({100.0 * (total - nodata_total) / total:.2f}%);  "
          f"nodata->flat-sea-level: {nodata_total:,} "
          f"({100.0 * nodata_total / total:.2f}%)", flush=True)
    if fill_voids:
        print(f"void-fill: interpolated {filled_total:,} nodata cells from "
              f"surrounding terrain ({nodata_total:,} too large to fill remain)",
              flush=True)
    if water_geoms:
        print(f"water cells (hydro-flattened): {water_total:,} "
              f"({100.0 * water_total / total:.2f}%)", flush=True)

    # colorize the downsampled preview once, with the global elevation max
    nd = np.isnan(prev_elev) | (prev_elev < -500) | (prev_elev > 10000)
    water = (~nd) & prev_water
    land = (~nd) & (~prev_water)
    rgb = np.zeros((prev_h, prev_w, 3), dtype=np.uint8)
    if land.any():
        lmax = max(1.0, float(prev_elev[land].max()))
        vals = np.clip(40 + 215 * (prev_elev[land] / lmax), 40, 255).astype(np.uint8)
        rgb[land] = np.stack([vals] * 3, axis=-1)
    rgb[water] = (40, 90, 200)
    rgb[nd] = (220, 40, 40)
    Image.fromarray(rgb).save(preview_path, "PNG", optimize=True)
    sz = bin_path.stat().st_size / (1024 * 1024)
    print(f"wrote BIN: {bin_path}  ({sz:.1f} MB)", flush=True)
    print(f"wrote preview: {preview_path}  ({prev_w}x{prev_h}px, 1px~{step} m; "
          f"land=grey water=blue nodata=red)", flush=True)
    return width, height, utm_bounds


# --- CLI -----------------------------------------------------------------

def _cached_tile_paths(cache_dir: Path, newest_first: bool = True):
    """All cached .tif tiles in a dir, for an offline (--use-cached-tiles)
    rebuild. 3DEP tiles are returned newest acquisition first so the VRT (which
    reverses the list) draws the newest on top and older fills the gaps;
    DOGAMI fill order is irrelevant. Year is parsed from the USGS filename
    (e.g. PortlandMetro_B24 -> 2024, OLCMetro_2019 -> 2019)."""
    import re
    tiles = sorted(Path(cache_dir).glob("*.tif"))
    if not newest_first:
        return tiles

    def year(p):
        m = re.search(r"_B(\d\d)\b", p.name)        # batch code, e.g. _B24
        if m:
            return 2000 + int(m.group(1))
        m = re.search(r"(20\d\d)", p.name)
        return int(m.group(1)) if m else 0

    return sorted(tiles, key=lambda p: (-year(p), p.name))


def parse_bbox(s: str):
    parts = [float(x) for x in s.split(",")]
    if len(parts) != 4:
        raise argparse.ArgumentTypeError(
            "bbox must be 'south,west,north,east' (4 numbers)")
    south, west, north, east = parts
    if not (south < north and west < east):
        raise argparse.ArgumentTypeError(
            f"bbox order wrong: need south<north and west<east, got {parts}")
    return (south, west, north, east)


def default_output_dir() -> Path:
    base = os.environ.get("VINTAGE_STORY_DATA")
    if base:
        return Path(base) / "Heightmaps"
    return Path.home() / ".config" / "VintagestoryData" / "Heightmaps"


def main(argv=None):
    p = argparse.ArgumentParser(
        description="Build a Vintage Story heightmap PNG from Copernicus GLO-30 DEM.",
        formatter_class=argparse.ArgumentDefaultsHelpFormatter,
    )
    p.add_argument("--bbox", required=True, type=parse_bbox,
                   help="WGS84 bbox as 'south,west,north,east' "
                        "(e.g. 43.6,-124.05,46.5,-120.0)")
    p.add_argument("--block-size", type=int, default=30,
                   help="Real-world meters per VS block (horizontal)")
    p.add_argument("--vertical-block-size", type=int, default=30,
                   help="Real-world meters per VS block (vertical)")
    p.add_argument("--sea-level-block", type=int, default=110,
                   help="VS block Y for sea level (default VS sea level)")
    p.add_argument("--utm-zone", type=int, default=10,
                   help="UTM zone number (northern hemisphere)")
    p.add_argument("--name", default="topo",
                   help="Base filename for output PNG and metadata")
    p.add_argument("--output-dir", type=Path, default=None,
                   help="Where to write {name}.png and {name}.meta.json")
    p.add_argument("--cache-dir", type=Path,
                   default=Path.home() / ".cache" / "vs-topo-tiles",
                   help="Where to cache downloaded Copernicus tiles")
    p.add_argument("--keep-mosaic", action="store_true",
                   help="Keep the intermediate stitched GeoTIFF (debug)")
    p.add_argument("--use-cached-tiles", action="store_true",
                   help="Offline rebuild: skip the TNM/DOGAMI discovery APIs "
                        "(which re-query every run and are flaky) and build the "
                        "VRT straight from the tiles already in --cache-dir. "
                        "Use when all tiles are cached from a prior run.")
    p.add_argument("--beach-width", type=int, default=0,
                   help="Beach-grading: cap dry-land height within this many "
                        "blocks of water to a gentle ramp from the waterline, "
                        "softening steep banks into beaches. 0 = off. Needs "
                        "void-fill on (default).")
    p.add_argument("--beach-slope", type=float, default=0.5,
                   help="Beach ramp slope (blocks of rise per block from water). "
                        "Lower = gentler/flatter beach. Only with --beach-width.")
    p.add_argument("--anchor-world-x", type=int, default=0)
    p.add_argument("--anchor-world-z", type=int, default=0)
    p.add_argument("--skip-water-mask", action="store_true",
                   help="Skip the OSM water mask pass (faster; rivers may not render)")
    p.add_argument("--source", choices=["copernicus", "3dep"], default="copernicus",
                   help="DEM source. 'copernicus' = global GLO-30 (30 m). "
                        "'3dep' = USGS 3D Elevation Program 1 m DEM (US only).")
    p.add_argument("--band-rows", type=int, default=2048,
                   help="Streaming band height in rows. RAM ~= band-rows * width "
                        "* 4 bytes; lower it if the build OOMs, raise for speed.")
    p.add_argument("--fill-dogami", action="store_true",
                   help="Fill nodata gaps with DOGAMI's Oregon bare-earth DTM "
                        "(3 ft lidar -> 1 m, feet->m), listed under 3DEP. Oregon only.")
    p.add_argument("--no-fill-voids", dest="fill_voids", action="store_false",
                   default=True,
                   help="Disable nodata void interpolation; leave holes as flat "
                        "sea-level (which then flood to water pits on slopes).")
    args = p.parse_args(argv)

    south, west, north, east = args.bbox
    out_dir = args.output_dir or default_output_dir()
    out_dir.mkdir(parents=True, exist_ok=True)

    print(f"bbox:    {south},{west},{north},{east}")
    print(f"output:  {out_dir}/{args.name}.png (+.meta.json)")
    print(f"cache:   {args.cache_dir}")
    print()

    # Out-of-core build: VRT (virtual mosaic, no array in RAM) + streamed
    # row-bands. RAM is bounded by one band, independent of map size.
    vrt_path = args.cache_dir / f"_mosaic_{args.name}.vrt"

    if args.use_cached_tiles:
        # Offline rebuild: the discovery APIs (TNM, DOGAMI ArcGIS) are flaky and
        # re-query every run. With all tiles already cached, assemble the VRT
        # straight from the cache — 3DEP newest-first (build_vrt reverses so the
        # newest draws on top), then DOGAMI to fill the gaps — and skip discovery.
        paths = _cached_tile_paths(args.cache_dir / "3dep")
        if args.fill_dogami:
            paths = paths + _cached_tile_paths(args.cache_dir / "dogami",
                                               newest_first=False)
        if not paths:
            sys.exit("ERROR: --use-cached-tiles but no .tif tiles in the cache")
        print(f"offline: {len(paths)} cached tiles (3DEP + DOGAMI) -> VRT", flush=True)
        build_vrt(paths, vrt_path)
    else:
        if args.source == "3dep":
            paths = fetch_3dep_tiles_for_bbox(
                south, west, north, east, args.cache_dir / "3dep"
            )
        else:
            names = tiles_for_bbox(south, west, north, east)
            print(f"tiles needed: {len(names)}")
            paths = download_tiles(names, args.cache_dir / "copernicus")
        if not paths:
            sys.exit("ERROR: no tiles fetched — check the bbox and your network")

        build_vrt(paths, vrt_path)

        # Optional: fill the holes 3DEP leaves with DOGAMI OR DTM. Gap-aware —
        # pass the 3DEP VRT as the reference so DOGAMI is only pulled where 3DEP
        # is nodata; the DOGAMI tiles are listed AFTER 3DEP (newest-first) so
        # 3DEP stays on top and DOGAMI only fills the holes. Then rebuild the VRT.
        if args.fill_dogami:
            dogami = fetch_dogami_fill(
                args.bbox, args.utm_zone, args.cache_dir / "dogami", ref_vrt=vrt_path)
            if dogami:
                paths = list(paths) + dogami
                build_vrt(paths, vrt_path)

    # Grid geometry up front (for the water-mask CRS + the meta).
    width, height, utm_bounds, _dt, dst_crs = compute_dst_grid(
        args.bbox, args.block_size, args.utm_zone)

    water_geoms = [] if args.skip_water_mask else prepare_water_geoms(args.bbox, dst_crs)

    bin_path = out_dir / f"{args.name}.bin"
    meta_path = out_dir / f"{args.name}.meta.json"
    preview_path = out_dir / f"{args.name}_preview.png"

    build_streaming(vrt_path, args.bbox, args.block_size, args.utm_zone, water_geoms,
                    bin_path, preview_path, args.band_rows,
                    fill_voids=args.fill_voids,
                    beach_width=args.beach_width, beach_slope=args.beach_slope)

    write_meta(
        meta_path,
        name=args.name, width=width, height=height,
        block_size_m=args.block_size,
        vertical_m_per_block=args.vertical_block_size,
        sea_level_block=args.sea_level_block,
        utm_zone=args.utm_zone, utm_bounds=utm_bounds,
        bbox_latlon=args.bbox,
        source="USGS 3DEP 1 m" if args.source == "3dep" else "Copernicus GLO-30",
        anchor_world_x=args.anchor_world_x,
        anchor_world_z=args.anchor_world_z,
    )

    if not args.keep_mosaic:
        vrt_path.unlink(missing_ok=True)


if __name__ == "__main__":
    main()
