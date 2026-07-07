#!/usr/bin/env sh
#
# Build the "portland2" heightmap -- the Portland / Vancouver metro, ~47 x 49 km,
# at 1 block = 1 metre, from USGS 3DEP 1 m lidar. This is Topographer's showcase
# world, and this script doubles as a concrete worked example of the pipeline.
#
# Prerequisites:
#   * The pipeline venv set up (see pipeline/README.md: python3 -m venv .venv &&
#     .venv/bin/pip install -r requirements.txt).
#   * VINTAGE_STORY_DATA pointing at your Vintage Story data directory. The
#     heightmap lands in <VINTAGE_STORY_DATA>/Heightmaps/portland2.{bin,meta.json}.
#   * Free disk: a few GB for the tile cache + the ~4.6 GB output .bin.
#
# Heads up (read ./README.md for the full walkthrough + caveats):
#   * This fetches 67 USGS 3DEP tiles across 3 collections via the USGS TNM API,
#     which is frequently flaky. Tiles are cached, so just re-run on failure; once
#     they are all local you can add --use-cached-tiles to skip the network.
#   * The build is streamed/out-of-core (~1 GB RAM) but not fast -- it's a big map.
#   * OpenStreetMap rivers/lakes and beach grading are applied automatically.
#   * The WA (Clark County) side of the bbox can have 3DEP gaps; check the
#     generated portland2_preview.png for flat nodata bands. See ./README.md.
#
set -eu

: "${VINTAGE_STORY_DATA:?set VINTAGE_STORY_DATA to your Vintage Story data directory}"

HERE="$(cd "$(dirname "$0")" && pwd)"
PIPELINE="$HERE/../.."

"$PIPELINE/.venv/bin/python" "$PIPELINE/build_heightmap.py" \
    --bbox 45.407,-122.927,45.843,-122.324 \
    --source 3dep \
    --block-size 1 --vertical-block-size 1 \
    --sea-level-block 110 \
    --utm-zone 10 \
    --name portland2

# On success you'll have:
#   <VINTAGE_STORY_DATA>/Heightmaps/portland2.bin          (~4.6 GB)
#   <VINTAGE_STORY_DATA>/Heightmaps/portland2.meta.json
#   <VINTAGE_STORY_DATA>/Heightmaps/portland2_preview.png  (inspect this first!)
# Note the printed width/height and "max=" elevation -- they set MapSizeY (see README).
