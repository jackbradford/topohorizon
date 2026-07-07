using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// A loaded real-world elevation grid: signed int16 meters-from-sea-level
    /// in row-major NW→SE order, plus the metadata required to map between
    /// world (X,Z) and pixel (col,row).
    ///
    /// **Memory-mapped (M2.9):** the grid is NOT read into a single
    /// <c>short[]</c> — it is memory-mapped read-only and accessed per cell
    /// via <see cref="GetMetersAtPixel"/>. The OS pages in only the cells
    /// worldgen touches (and worldgen access is spatially local), so resident
    /// RAM stays small regardless of the map's total size. This sidesteps the
    /// 2 GiB single-object cap and the int32 element-count cap that the
    /// whole-array load hit (offsets here are <c>long</c>), so 1 m maps far
    /// larger than ~32 km/side are supported — bounded only by disk. See
    /// doc/topo-worldgen/scaling-beyond-30km.md.
    ///
    /// Binary format v2/v3, produced by pipeline/build_heightmap.py:
    ///   offset 0:  "VTOP"  4 byte magic
    ///   offset 4:  uint32  format version (2 or 3)
    ///   offset 8:  uint32  width  (pixels)
    ///   offset 12: uint32  height (pixels)
    ///   offset 16: width*height int16 little-endian meters from sea level.
    ///             v2: positive = land; negative = carved water bed below sea
    ///                 (filled to a global flood level by the mod).
    ///             v3 (hydro-flatten): value > -WaterLevelOffset = land
    ///                 elevation; value &lt;= -WaterLevelOffset = a water cell
    ///                 whose SURFACE (meters from sea) is
    ///                 -value - WaterLevelOffset. The mod places rock to
    ///                 (surface - waterDepth) and water up to the surface, so
    ///                 each body sits flat at its own altitude (no trenches).
    ///
    /// The sidecar .meta.json carries scale + anchor metadata.
    ///
    /// Holds the mmap open for its lifetime; <see cref="Dispose"/> releases it
    /// (the topo mod loads one map for the server's lifetime, so it normally
    /// lives until process exit).
    /// </summary>
    public sealed class Heightmap : IDisposable
    {
        public readonly int Width;
        public readonly int Height;

        /// <summary>Real-world meters per pixel (== meters per VS block at this scale).</summary>
        public readonly int BlockSizeMeters;

        /// <summary>VS world coords where pixel (0,0) lands.</summary>
        public readonly int WorldOriginX;
        public readonly int WorldOriginZ;

        /// <summary>Vertical scaling baked into the encoder; the mod can override.</summary>
        public readonly int VerticalMetersPerBlock;
        public readonly int SeaLevelBlock;

        /// <summary>Binary format version (2 = legacy carved beds; 3 = per-cell
        /// hydro-flattened water surface).</summary>
        public readonly int Version;

        /// <summary>v3 water encoding offset. A stored value &lt;= -WaterLevelOffset
        /// is a water cell whose surface (meters from sea) = -value - WaterLevelOffset.
        /// Must match WATER_LEVEL_OFFSET in pipeline/build_heightmap.py.</summary>
        public const int WaterLevelOffset = 1000;

        private const int HeaderBytes = 16;
        private readonly MemoryMappedFile mmf;
        private readonly MemoryMappedViewAccessor view;

        private Heightmap(MemoryMappedFile mmf, MemoryMappedViewAccessor view,
                          int width, int height, int blockSize,
                          int worldX, int worldZ, int vertM, int seaLevel, int version)
        {
            this.mmf = mmf;
            this.view = view;
            Width = width;
            Height = height;
            BlockSizeMeters = blockSize;
            WorldOriginX = worldX;
            WorldOriginZ = worldZ;
            VerticalMetersPerBlock = vertM;
            SeaLevelBlock = seaLevel;
            Version = version;
        }

        public static Heightmap Load(string binPath, string metaPath)
        {
            if (!File.Exists(binPath))
                throw new FileNotFoundException($"Heightmap binary not found: {binPath}");
            if (!File.Exists(metaPath))
                throw new FileNotFoundException($"Heightmap metadata not found: {metaPath}");

            // Read + validate the 16-byte header without touching the body —
            // the body is never read into managed memory; it's mmap'd below.
            int width, height, fmtVersion;
            long fileLen;
            using (var fs = new FileStream(binPath, FileMode.Open, FileAccess.Read))
            {
                fileLen = fs.Length;
                Span<byte> header = stackalloc byte[HeaderBytes];
                fs.ReadExactly(header);
                if (header[0] != (byte)'V' || header[1] != (byte)'T'
                 || header[2] != (byte)'O' || header[3] != (byte)'P')
                    throw new InvalidDataException($"{binPath}: missing VTOP magic header");

                uint version = BitConverter.ToUInt32(header.Slice(4, 4));
                if (version != 2 && version != 3)
                    throw new InvalidDataException(
                        $"{binPath}: format version {version} not supported (expected 2 or 3). " +
                        "Re-run pipeline/build_heightmap.py to regenerate.");
                fmtVersion = (int)version;

                width = (int)BitConverter.ToUInt32(header.Slice(8, 4));
                height = (int)BitConverter.ToUInt32(header.Slice(12, 4));
            }

            long expectedBody = (long)width * height * 2;
            if (fileLen - HeaderBytes != expectedBody)
                throw new InvalidDataException(
                    $"{binPath}: body size {fileLen - HeaderBytes} != expected {expectedBody} ({width}×{height} px)");

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;

            int blockSize = root.GetProperty("block_size_meters").GetInt32();
            var origin = root.GetProperty("world_origin");
            int worldX = origin.GetProperty("x").GetInt32();
            int worldZ = origin.GetProperty("z").GetInt32();
            var vert = root.GetProperty("vertical");
            int vertM = vert.GetProperty("meters_per_block").GetInt32();
            int seaLevel = vert.GetProperty("sea_level_block").GetInt32();

            // Map the whole file read-only. On 64-bit the view + its accessor
            // can span >2 GiB (offsets are long); the OS backs it with paged
            // virtual memory, so only touched cells become resident.
            var mmf = MemoryMappedFile.CreateFromFile(
                binPath, FileMode.Open, mapName: null, capacity: 0,
                MemoryMappedFileAccess.Read);
            MemoryMappedViewAccessor view;
            try
            {
                view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
            catch
            {
                mmf.Dispose();
                throw;
            }

            return new Heightmap(mmf, view, width, height, blockSize,
                                 worldX, worldZ, vertM, seaLevel, fmtVersion);
        }

        /// <summary>Signed meters at integer pixel coords, or 0 if out of range.</summary>
        public short GetMetersAtPixel(int px, int pz)
        {
            if (px < 0 || px >= Width || pz < 0 || pz >= Height) return 0;
            // long offset: (pz*Width + px) can exceed int.MaxValue for large
            // maps, so the multiply must be done in long, not int.
            long offset = HeaderBytes + 2L * ((long)pz * Width + px);
            return view.ReadInt16(offset);
        }

        /// <summary>
        /// Coarse-sampled (lowest, highest) surface block-Y across the map, for
        /// auto climate anchors. Samples a ~400x400 grid rather than every cell
        /// (the map can be billions of cells); consecutive samples in a row share
        /// memory pages, so this is cheap. Water / below-sea / nodata cells count
        /// as the sea-level floor (meters 0). Uses the same meters->Y rounding as
        /// TopoFeature.MetersToY.
        /// </summary>
        public (float lowY, float highY) GetSurfaceElevationRange()
        {
            int stepX = Math.Max(1, Width / 400);
            int stepZ = Math.Max(1, Height / 400);
            int vert = Math.Max(1, VerticalMetersPerBlock);
            int minM = int.MaxValue, maxM = 0;
            for (int pz = 0; pz < Height; pz += stepZ)
            {
                for (int px = 0; px < Width; px += stepX)
                {
                    int m = GetMetersAtPixel(px, pz);
                    int sm = m > 0 ? m : 0;   // land meters above sea; water/sea/nodata -> 0
                    if (sm < minM) minM = sm;
                    if (sm > maxM) maxM = sm;
                }
            }
            if (minM == int.MaxValue) minM = 0;
            return (SeaLevelBlock + (float)((minM + vert / 2) / vert),
                    SeaLevelBlock + (float)((maxM + vert / 2) / vert));
        }

        public void Dispose()
        {
            view?.Dispose();
            mmf?.Dispose();
        }
    }
}
