using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// A loaded real-world elevation grid: signed int16 meters-from-sea-level
    /// in row-major NW→SE order, plus the metadata required to map between
    /// world (X,Z) and pixel (col,row).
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
    /// </summary>
    public class Heightmap
    {
        public readonly short[] Data;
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

        private Heightmap(short[] data, int width, int height, int blockSize,
                          int worldX, int worldZ, int vertM, int seaLevel)
        {
            Data = data;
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

            // Stream-read the body straight into a short[] — avoids holding a
            // duplicate byte[] in memory, which matters at 1 m/block scales
            // where the body can be hundreds of megabytes.
            using var fs = new FileStream(binPath, FileMode.Open, FileAccess.Read);
            Span<byte> header = stackalloc byte[16];
            fs.ReadExactly(header);
            if (header[0] != (byte)'V' || header[1] != (byte)'T'
             || header[2] != (byte)'O' || header[3] != (byte)'P')
                throw new InvalidDataException($"{binPath}: missing VTOP magic header");

            uint version = BitConverter.ToUInt32(header.Slice(4, 4));
            if (version != 2)
                throw new InvalidDataException(
                    $"{binPath}: format version {version} not supported (expected 2). " +
                    "Re-run pipeline/build_heightmap.py to regenerate.");

            int width = (int)BitConverter.ToUInt32(header.Slice(8, 4));
            int height = (int)BitConverter.ToUInt32(header.Slice(12, 4));
            long expectedBody = (long)width * height * 2;
            if (fs.Length - 16 != expectedBody)
                throw new InvalidDataException(
                    $"{binPath}: body size {fs.Length - 16} != expected {expectedBody} ({width}×{height} px)");

            var data = new short[width * height];
            fs.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;

            int blockSize = root.GetProperty("block_size_meters").GetInt32();
            var origin = root.GetProperty("world_origin");
            int worldX = origin.GetProperty("x").GetInt32();
            int worldZ = origin.GetProperty("z").GetInt32();
            var vert = root.GetProperty("vertical");
            int vertM = vert.GetProperty("meters_per_block").GetInt32();
            int seaLevel = vert.GetProperty("sea_level_block").GetInt32();

            return new Heightmap(data, width, height, blockSize, worldX, worldZ, vertM, seaLevel);
        }

        /// <summary>Signed meters at integer pixel coords, or 0 if out of range.</summary>
        public short GetMetersAtPixel(int px, int pz)
        {
            if (px < 0 || px >= Width || pz < 0 || pz >= Height) return 0;
            return Data[pz * Width + px];
        }
    }
}
