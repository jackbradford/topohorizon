using System.IO;
using System.IO.Compression;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M3 region-file codec for the LOD pyramid stores (<see cref="LodColumnStore"/>,
    /// <see cref="LodNodeStore"/>): Deflate-compressed protobuf behind a 4-byte
    /// magic header. Done-pass detail-0 is very redundant (long vertical runs,
    /// near-identical neighbouring columns), so Deflate is ~2.5-3× smaller with
    /// zero quality loss — the lossless half of doc/planning.clipmap-horizon.md
    /// §13 (the surface-skin half is NOT lossless for a clipmap, so we don't do it).
    ///
    /// **Backward compatible.** Pre-compression files are raw protobuf, which for
    /// <see cref="LodRegionData"/> begins with the field-1 tag 0x0A — never the
    /// magic — so <see cref="Load{T}"/> auto-detects and reads either form. That
    /// lets the one-time <c>/topohorizon recompress</c> migration upgrade the
    /// existing ~464 GB of detail-0 in place. Writes are .tmp + atomic rename.
    /// </summary>
    internal static class LodRegionIo
    {
        // "THZ1" — distinct from any raw-protobuf first byte for our region type.
        private static readonly byte[] Magic = { 0x54, 0x48, 0x5A, 0x31 };

        public static void Save<T>(string path, T data)
        {
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            {
                fs.Write(Magic, 0, Magic.Length);
                using var ds = new DeflateStream(fs, CompressionLevel.Optimal, leaveOpen: true);
                Serializer.Serialize(ds, data);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        public static T Load<T>(string path)
        {
            using var fs = File.OpenRead(path);
            var hdr = new byte[Magic.Length];
            int n = fs.Read(hdr, 0, hdr.Length);
            if (n == Magic.Length
                && hdr[0] == Magic[0] && hdr[1] == Magic[1]
                && hdr[2] == Magic[2] && hdr[3] == Magic[3])
            {
                using var ds = new DeflateStream(fs, CompressionMode.Decompress);
                return Serializer.Deserialize<T>(ds);
            }
            fs.Seek(0, SeekOrigin.Begin);   // pre-compression raw protobuf
            return Serializer.Deserialize<T>(fs);
        }
    }
}
