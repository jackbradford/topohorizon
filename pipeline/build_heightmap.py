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
from rasterio.merge import merge as rio_merge
from rasterio.warp import Resampling, reproject, transform_bounds
from tqdm import tqdm


COPERNICUS_BASE = "https://copernicus-dem-30m.s3.amazonaws.com"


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

def mosaic_tiles(paths, dst_path: Path) -> Path:
    print(f"mosaicking {len(paths)} tiles -> {dst_path.name}", flush=True)
    srcs = [rasterio.open(p) for p in paths]
    try:
        arr, transform = rio_merge(srcs)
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

    return dst, (utm_w, utm_s, utm_e, utm_n)


# --- Encode --------------------------------------------------------------

def _to_uint16(array: np.ndarray, nodata: int = 0) -> np.ndarray:
    arr = np.where(np.isnan(array) | (array < 0), nodata, array)
    return np.clip(arr, 0, 65535).astype(np.uint16)


def encode_png(array: np.ndarray, dst_path: Path, nodata: int = 0):
    """
    Encode meters → uint16 PNG. Negative values and NaN become `nodata` (0).
    Cells above 65535 m are clipped (shouldn't happen on Earth).
    """
    arr = _to_uint16(array, nodata)
    # Pillow infers 'I;16' from uint16 single-channel arrays.
    Image.fromarray(arr).save(dst_path, "PNG", optimize=True)
    print(f"wrote PNG: {dst_path}  "
          f"min={int(arr.min())} max={int(arr.max())} "
          f"mean={arr.mean():.1f} m", flush=True)


def encode_bin(array: np.ndarray, dst_path: Path, nodata: int = 0):
    """
    Raw little-endian uint16 elevations for fast C# loading. Format:

        offset 0:  4 bytes  "VTOP" magic
        offset 4:  uint32   format version (1)
        offset 8:  uint32   width  (pixels / VS blocks east-west)
        offset 12: uint32   height (pixels / VS blocks north-south)
        offset 16: width*height*2 bytes  uint16 LE meters, row-major NW→SE
    """
    arr = _to_uint16(array, nodata).astype("<u2", copy=False)
    h, w = arr.shape
    with open(dst_path, "wb") as f:
        f.write(b"VTOP")
        f.write(np.uint32(1).tobytes())
        f.write(np.uint32(w).tobytes())
        f.write(np.uint32(h).tobytes())
        f.write(arr.tobytes())
    size_mb = dst_path.stat().st_size / (1024 * 1024)
    print(f"wrote BIN: {dst_path}  ({size_mb:.1f} MB)", flush=True)


def write_meta(meta_path: Path, *, name: str, width: int, height: int,
               block_size_m: int, vertical_m_per_block: int,
               sea_level_block: int, utm_zone: int, utm_bounds,
               bbox_latlon, anchor_world_x: int = 0,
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
            "dem": "Copernicus GLO-30",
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


# --- CLI -----------------------------------------------------------------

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
    p.add_argument("--anchor-world-x", type=int, default=0)
    p.add_argument("--anchor-world-z", type=int, default=0)
    args = p.parse_args(argv)

    south, west, north, east = args.bbox
    out_dir = args.output_dir or default_output_dir()
    out_dir.mkdir(parents=True, exist_ok=True)

    print(f"bbox:    {south},{west},{north},{east}")
    print(f"output:  {out_dir}/{args.name}.png (+.meta.json)")
    print(f"cache:   {args.cache_dir}")
    print()

    names = tiles_for_bbox(south, west, north, east)
    print(f"tiles needed: {len(names)}")
    paths = download_tiles(names, args.cache_dir)
    if not paths:
        sys.exit("ERROR: no tiles fetched — check the bbox and your network")

    mosaic_path = args.cache_dir / f"_mosaic_{args.name}.tif"
    mosaic_tiles(paths, mosaic_path)

    array, utm_bounds = reproject_to_blocks(
        mosaic_path, args.bbox, args.block_size, args.utm_zone
    )
    height, width = array.shape

    png_path = out_dir / f"{args.name}.png"
    bin_path = out_dir / f"{args.name}.bin"
    meta_path = out_dir / f"{args.name}.meta.json"
    encode_png(array, png_path)
    encode_bin(array, bin_path)
    write_meta(
        meta_path,
        name=args.name, width=width, height=height,
        block_size_m=args.block_size,
        vertical_m_per_block=args.vertical_block_size,
        sea_level_block=args.sea_level_block,
        utm_zone=args.utm_zone, utm_bounds=utm_bounds,
        bbox_latlon=args.bbox,
        anchor_world_x=args.anchor_world_x,
        anchor_world_z=args.anchor_world_z,
    )

    if not args.keep_mosaic:
        try:
            mosaic_path.unlink()
        except OSError:
            pass


if __name__ == "__main__":
    main()
