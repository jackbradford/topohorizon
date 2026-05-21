using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RealisticWorlds.Topo
{
    /// <summary>
    /// A loaded real-world elevation grid: uint16 meters in row-major NW→SE order,
    /// plus the metadata required to map between world (X,Z) and pixel (col,row).
    ///
    /// The binary file format is produced by pipeline/build_heightmap.py:
    ///   offset 0:  "VTOP"  4 byte magic
    ///   offset 4:  uint32  format version (1)
    ///   offset 8:  uint32  width  (pixels)
    ///   offset 12: uint32  height (pixels)
    ///   offset 16: width*height uint16 little-endian elevations in meters
    ///
    /// The sidecar .meta.json carries: block_size_meters (1 px = N m), the world
    /// anchor for pixel (0,0), and the vertical scaling the encoder assumed.
    /// </summary>
    public class Heightmap
    {
        public readonly ushort[] Data;
        public readonly int Width;
        public readonly int Height;

        /// <summary>Real-world meters per pixel (= meters per VS block at this scale).</summary>
        public readonly int BlockSizeMeters;

        /// <summary>VS world coords where pixel (0,0) lands.</summary>
        public readonly int WorldOriginX;
        public readonly int WorldOriginZ;

        /// <summary>Vertical scaling baked into the encoder; the mod can override.</summary>
        public readonly int VerticalMetersPerBlock;
        public readonly int SeaLevelBlock;

        private Heightmap(ushort[] data, int width, int height, int blockSize,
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

            byte[] bytes = File.ReadAllBytes(binPath);
            if (bytes.Length < 16)
                throw new InvalidDataException($"{binPath}: too small ({bytes.Length} bytes)");
            if (bytes[0] != (byte)'V' || bytes[1] != (byte)'T'
             || bytes[2] != (byte)'O' || bytes[3] != (byte)'P')
                throw new InvalidDataException($"{binPath}: missing VTOP magic header");

            uint version = BitConverter.ToUInt32(bytes, 4);
            if (version != 1)
                throw new InvalidDataException($"{binPath}: unsupported format version {version}");

            int width = (int)BitConverter.ToUInt32(bytes, 8);
            int height = (int)BitConverter.ToUInt32(bytes, 12);
            long expectedBody = (long)width * height * 2;
            if (bytes.Length - 16 != expectedBody)
                throw new InvalidDataException(
                    $"{binPath}: body size {bytes.Length - 16} != expected {expectedBody} ({width}×{height} px)");

            var data = new ushort[width * height];
            MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan(16)).CopyTo(data);

            // Parse sidecar metadata.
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

        /// <summary>Pixel value (meters) at integer pixel coords, or 0 if out of range.</summary>
        public ushort GetMetersAtPixel(int px, int pz)
        {
            if (px < 0 || px >= Width || pz < 0 || pz >= Height) return 0;
            return Data[pz * Width + px];
        }
    }
}
