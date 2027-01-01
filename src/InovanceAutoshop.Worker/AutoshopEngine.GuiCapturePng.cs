using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace InovanceAutoshop.Worker;

// Pure-managed helpers for capture_ladder (scroll argument parsing, output path naming,
// dependency-free PNG encoding). Kept free of P/Invoke so unit tests can compile this file directly.
public sealed partial class AutoshopEngine
{
    internal static string NormalizeCaptureScroll(string? raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0 || s == "top") return "top";
        if (s == "bottom" || s == "end") return "bottom";
        if (s == "none") return "none";
        if (s == "page") return "page:1";
        if (s.StartsWith("page:", StringComparison.Ordinal))
        {
            if (int.TryParse(s[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0 && n <= 200)
                return "page:" + n.ToString(CultureInfo.InvariantCulture);
        }
        throw new ArgumentException($"Invalid scroll value '{raw}'. Use 'top', 'bottom', 'none' or 'page:<n>' (0..200 page-downs from top).");
    }

    internal static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
        string s = sb.ToString().Trim('_');
        if (s.Length == 0) s = "pou";
        if (s.Length > 60) s = s[..60];
        return s;
    }

    internal static string DefaultCapturePngPath(string projectStem, string pouName)
    {
        string dir = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "captures");
        string file = $"{SanitizeFileName(projectStem)}_{SanitizeFileName(pouName)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        return Path.Combine(dir, file);
    }

    private static uint[]? _pngCrcTable;
    private static uint PngCrc(byte[] buf, int offset, int count)
    {
        uint[] table = _pngCrcTable ??= BuildCrcTable();
        uint c = 0xFFFFFFFF;
        for (int i = 0; i < count; i++)
            c = table[(c ^ buf[offset + i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }
    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
    private static void PngWriteChunk(Stream s, string type, byte[] data)
    {
        byte[] len = new byte[4];
        len[0] = (byte)(data.Length >> 24); len[1] = (byte)(data.Length >> 16); len[2] = (byte)(data.Length >> 8); len[3] = (byte)data.Length;
        s.Write(len, 0, 4);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes, 0, 4);
        s.Write(data, 0, data.Length);
        byte[] crcBuf = new byte[4 + data.Length];
        Buffer.BlockCopy(typeBytes, 0, crcBuf, 0, 4);
        Buffer.BlockCopy(data, 0, crcBuf, 4, data.Length);
        uint crc = PngCrc(crcBuf, 0, crcBuf.Length);
        byte[] crcBytes = [(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
        s.Write(crcBytes, 0, 4);
    }

    // BGRA (bottom-up rows, 32bpp) -> 24-bit RGB PNG.
    internal static byte[] EncodePngFromBgraBottomUp(byte[] bgra, int w, int h)
    {
        int stride = 1 + w * 3;
        byte[] rows = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int srcRow = (h - 1 - y) * w * 4;
            int dst = y * stride;
            rows[dst++] = 0; // filter type 0 (None)
            for (int x = 0; x < w; x++)
            {
                rows[dst++] = bgra[srcRow + x * 4 + 2]; // R
                rows[dst++] = bgra[srcRow + x * 4 + 1]; // G
                rows[dst++] = bgra[srcRow + x * 4 + 0]; // B
            }
        }
        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(rows, 0, rows.Length);
            idat = ms.ToArray();
        }
        byte[] ihdr = new byte[13];
        ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
        ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // color type: truecolor RGB
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;

        using var outMs = new MemoryStream();
        outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], 0, 8);
        PngWriteChunk(outMs, "IHDR", ihdr);
        PngWriteChunk(outMs, "IDAT", idat);
        PngWriteChunk(outMs, "IEND", []);
        return outMs.ToArray();
    }
}
