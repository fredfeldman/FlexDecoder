using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FlexDecoder.Modes.Wefax;

/// <summary>Writes 8-bit greyscale PNG files, with optional text chunks (station, frequency, time).</summary>
public static class GrayPng
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void Save(string path, IReadOnlyList<byte[]> rows, IReadOnlyDictionary<string, string>? text = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        Write(file, rows, text);
    }

    public static void Write(Stream output, IReadOnlyList<byte[]> rows, IReadOnlyDictionary<string, string>? text = null)
    {
        if (rows.Count == 0)
        {
            throw new ArgumentException("No rows.", nameof(rows));
        }

        var width = rows[0].Length;
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)rows.Count);
        header[8] = 8;   // bit depth
        header[9] = 0;   // greyscale
        Chunk(output, "IHDR", header);

        foreach (var (key, value) in text ?? new Dictionary<string, string>())
        {
            Chunk(output, "tEXt", [.. Encoding.Latin1.GetBytes(key), 0, .. Encoding.Latin1.GetBytes(value)]);
        }

        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            foreach (var row in rows)
            {
                z.WriteByte(0); // filter: none
                z.Write(row, 0, Math.Min(width, row.Length));
                for (var i = row.Length; i < width; i++)
                {
                    z.WriteByte(0);
                }
            }
        }

        Chunk(output, "IDAT", raw.ToArray());
        Chunk(output, "IEND", []);
    }

    private static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, typeBytes), data) ^ 0xFFFFFFFF;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
