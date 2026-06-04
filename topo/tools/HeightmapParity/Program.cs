using System;
using System.IO;
using System.Runtime.InteropServices;
using RealisticWorlds.Topo;

// Parity harness: prove the new mmap Heightmap.GetMetersAtPixel returns the
// same value as a reference whole-array read of the same VTOP v2 .bin, for
// EVERY cell. Read-only; no server; touches no world.
//
//   dotnet run --project topo/tools/HeightmapParity -- <bin> <meta.json>

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: HeightmapParity <name.bin> <name.meta.json>");
    return 2;
}
string binPath = args[0];
string metaPath = args[1];

// --- reference: the OLD whole-array read (header + new short[w*h] + index) ---
int width, height;
short[] refData;
using (var fs = new FileStream(binPath, FileMode.Open, FileAccess.Read))
{
    Span<byte> hdr = stackalloc byte[16];
    fs.ReadExactly(hdr);
    if (hdr[0] != (byte)'V' || hdr[1] != (byte)'T' || hdr[2] != (byte)'O' || hdr[3] != (byte)'P')
        throw new InvalidDataException("missing VTOP magic");
    uint ver = BitConverter.ToUInt32(hdr.Slice(4, 4));
    if (ver != 2 && ver != 3) throw new InvalidDataException($"version {ver} != 2 or 3");
    width = (int)BitConverter.ToUInt32(hdr.Slice(8, 4));
    height = (int)BitConverter.ToUInt32(hdr.Slice(12, 4));

    long n = (long)width * height;
    if (n > int.MaxValue)
    {
        Console.Error.WriteLine(
            $"This map has {n:N0} cells — too many for the reference short[] " +
            "(that's exactly why mmap exists). Run the parity check on a " +
            "smaller map like portland.bin; trust mmap for the big ones.");
        return 3;
    }
    refData = new short[n];
    fs.ReadExactly(MemoryMarshal.AsBytes(refData.AsSpan()));
}

// --- new: the REAL mmap Heightmap ---
using var map = Heightmap.Load(binPath, metaPath);
if (map.Width != width || map.Height != height)
{
    Console.Error.WriteLine($"DIM MISMATCH: ref {width}x{height} vs map {map.Width}x{map.Height}");
    return 1;
}

Console.WriteLine($"comparing {width} x {height} = {(long)width * height:N0} cells (mmap vs whole-array)...");
long mismatches = 0, shown = 0, sumRef = 0, sumMmap = 0;
for (int pz = 0; pz < height; pz++)
{
    long rowBase = (long)pz * width;
    for (int px = 0; px < width; px++)
    {
        short a = refData[rowBase + px];
        short b = map.GetMetersAtPixel(px, pz);
        sumRef += a;
        sumMmap += b;
        if (a != b)
        {
            mismatches++;
            if (shown < 10) { Console.WriteLine($"  MISMATCH ({px},{pz}): ref={a} mmap={b}"); shown++; }
        }
    }
    if ((pz & 0x7FF) == 0) Console.Write($"\r  row {pz}/{height}    ");
}
Console.WriteLine("\r                              ");

// out-of-range must return 0 (matches the old behavior)
bool oobOk =
    map.GetMetersAtPixel(-1, 0) == 0 &&
    map.GetMetersAtPixel(width, 0) == 0 &&
    map.GetMetersAtPixel(0, -1) == 0 &&
    map.GetMetersAtPixel(0, height) == 0 &&
    map.GetMetersAtPixel(width, height) == 0;

Console.WriteLine($"checksum  ref={sumRef}  mmap={sumMmap}  ({(sumRef == sumMmap ? "match" : "DIFFER")})");
Console.WriteLine($"out-of-range returns 0: {(oobOk ? "OK" : "FAIL")}");

if (mismatches == 0 && oobOk)
{
    Console.WriteLine("PARITY OK  — mmap matches the whole-array read for every cell.");
    return 0;
}
Console.WriteLine($"PARITY FAILED — {mismatches:N0} mismatched cells.");
return 1;
