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
    /// Binary format v2, produced by pipeline/build_heightmap.py:
    ///   offset 0:  "VTOP"  4 byte magic
    ///   offset 4:  uint32  format version (2)
    ///   offset 8:  uint32  width  (pixels)
    ///   offset 12: uint32  height (pixels)
    ///   offset 16: width*height int16 little-endian meters from sea level.
    ///             Positive = land elevation above sea level.
    ///             Negative = water bed below sea level (set by water-mask
    ///             pass in the encoder).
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

        private const int HeaderBytes = 16;
        private readonly MemoryMappedFile mmf;
        private readonly MemoryMappedViewAccessor view;

        private Heightmap(MemoryMappedFile mmf, MemoryMappedViewAccessor view,
                          int width, int height, int blockSize,
                          int worldX, int worldZ, int vertM, int seaLevel)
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
        }

        public static Heightmap Load(string binPath, string metaPath)
        {
            if (!File.Exists(binPath))
                throw new FileNotFoundException($"Heightmap binary not found: {binPath}");
            if (!File.Exists(metaPath))
                throw new FileNotFoundException($"Heightmap metadata not found: {metaPath}");

            // Read + validate the 16-byte header without touching the body —
            // the body is never read into managed memory; it's mmap'd below.
            int width, height;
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
                if (version != 2)
                    throw new InvalidDataException(
                        $"{binPath}: format version {version} not supported (expected 2). " +
                        "Re-run pipeline/build_heightmap.py to regenerate.");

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
                                 worldX, worldZ, vertM, seaLevel);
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

        public void Dispose()
        {
            view?.Dispose();
            mmf?.Dispose();
        }
    }
}
