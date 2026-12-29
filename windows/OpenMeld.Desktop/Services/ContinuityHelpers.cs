using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenMeld.Desktop.Services;

// ==================== 1. ClipboardLedger (Text + RGBA Pixel-SHA256 Dedup) ====================
public sealed record ClipboardContent(string Mime, string? Text, byte[]? PngBytes, string Identity, string Sha256Hex)
{
    public const int MaxBytes = 10 * 1024 * 1024; // 10 MiB

    public bool CanSend =>
        (!string.IsNullOrEmpty(Text) && Encoding.UTF8.GetByteCount(Text) <= MaxBytes)
        || (PngBytes != null && PngBytes.Length > 0 && PngBytes.Length <= MaxBytes);

    public static ClipboardContent FromText(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        string sha = Convert.ToHexStringLower(SHA256.HashData(utf8));
        return new ClipboardContent("text/plain", text, null, "text:" + text, sha);
    }

    public static ClipboardContent? FromBitmap(BitmapSource bitmap, byte[]? existingPngBytes = null)
    {
        string pixelHash = ComputePixelSha256(bitmap);
        byte[] pngBytes;
        if (existingPngBytes != null && existingPngBytes.Length > 0 && existingPngBytes.Length <= MaxBytes)
        {
            pngBytes = existingPngBytes;
        }
        else
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            pngBytes = ms.ToArray();
        }
        if (pngBytes.Length == 0 || pngBytes.Length > MaxBytes) return null;
        return new ClipboardContent("image/png", null, pngBytes, "image:" + pixelHash, pixelHash);
    }

    /// <summary>
    /// Computes format-independent SHA-256 over [u32BE width][u32BE height][Premultiplied RGBA8 pixels]
    /// so PNG re-encoding or Bitmap format conversion never triggers clipboard echo loops.
    /// </summary>
    public static string ComputePixelSha256(BitmapSource source)
    {
        BitmapSource converted = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0.0);

        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 4;
        byte[] pbgra = new byte[stride * h];
        converted.CopyPixels(pbgra, stride, 0);

        // Convert Pbgra32 -> Premultiplied RGBA8 in-place for canonical hash
        for (int i = 0; i + 3 < pbgra.Length; i += 4)
        {
            (pbgra[i], pbgra[i + 2]) = (pbgra[i + 2], pbgra[i]);
        }

        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..8], (uint)h);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(header);
        sha.AppendData(pbgra);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}

public sealed class ClipboardLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _latest = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, uint> _sentSequences = new(StringComparer.Ordinal);
    private uint? _ownSequence;

    public bool IsOwnWrite(uint sequence)
    {
        lock (_gate) return _ownSequence == sequence;
    }

    public void RecordWrite(uint sequence)
    {
        lock (_gate) _ownSequence = sequence;
    }

    public bool ShouldSend(string device, ClipboardContent content, uint sequence)
    {
        lock (_gate)
        {
            if (!content.CanSend || _latest.GetValueOrDefault(device) == content.Identity)
            {
                return false;
            }
            if (_sentSequences.TryGetValue(device, out uint prevSeq))
            {
                return prevSeq != sequence;
            }
            return true;
        }
    }

    public void RecordSend(string device, ClipboardContent content, uint? sequence = null)
    {
        lock (_gate)
        {
            if (sequence.HasValue)
            {
                _sentSequences[device] = sequence.Value;
            }
            if (!_pending.TryGetValue(device, out var list))
            {
                list = new List<string>();
                _pending[device] = list;
            }
            if (!list.Contains(content.Identity))
            {
                list.Add(content.Identity);
            }
            while (list.Count > 8)
            {
                list.RemoveAt(0);
            }
        }
    }

    public bool AcceptDevice(string device, string identity)
    {
        lock (_gate)
        {
            if (_latest.GetValueOrDefault(device) == identity)
            {
                return false;
            }
            _latest[device] = identity;
            if (_pending.TryGetValue(device, out var list))
            {
                return !list.Remove(identity);
            }
            return true;
        }
    }

    public void Forget(string device)
    {
        lock (_gate)
        {
            _latest.Remove(device);
            _sentSequences.Remove(device);
            _pending.Remove(device);
        }
    }
}

// ==================== 2. VerificationCodeExtractor (Verbatim OTP Regex + Rune Offsets) ====================
public static class VerificationCodeExtractor
{
    private static readonly Regex CodeRegex = new(
        @"(?<![A-Za-z_\d])\d{4,8}(?![A-Za-z_\d])(?![ \t]*(?i:[%％]|(?:[KMGT]i?B|B)(?![A-Za-z0-9_])))",
        RegexOptions.Compiled);

    public static IReadOnlyList<string> ExtractCodes(string? title, string? body, string? category = null, int limit = 4)
    {
        if (limit <= 0) return Array.Empty<string>();
        string cat = (category ?? "").ToLowerInvariant();
        if (cat is "media" or "call" or "progress")
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        foreach (string candidate in new[] { title ?? "", body ?? "" })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            foreach (string code in MatchSingle(candidate))
            {
                if (!results.Contains(code, StringComparer.Ordinal))
                {
                    results.Add(code);
                    if (results.Count >= limit) return results;
                }
            }
        }
        return results;
    }

    private static IEnumerable<string> MatchSingle(string text)
    {
        if (!text.Any(char.IsSurrogate))
        {
            foreach (Match m in CodeRegex.Matches(text))
            {
                yield return m.Value;
            }
            yield break;
        }

        var sb = new StringBuilder();
        var offsets = new List<int>();
        int idx = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            offsets.Add(idx);
            if (!rune.IsBmp && Rune.IsDigit(rune))
            {
                sb.Append('0');
            }
            else if (rune.IsBmp)
            {
                sb.Append((char)rune.Value);
            }
            else
            {
                sb.Append(rune.ToString());
                offsets.Add(idx + 1);
            }
            idx += rune.Utf16SequenceLength;
        }
        offsets.Add(text.Length);

        foreach (Match match in CodeRegex.Matches(sb.ToString()))
        {
            int start = offsets[match.Index];
            int end = offsets[match.Index + match.Length];
            yield return text.Substring(start, end - start);
        }
    }
}

// ==================== 3. OpenContent (AppsView Smart Search Action Planner) ====================
public enum OpenContentKind
{
    Link,
    PhoneNumber,
    TextMessage,
    Email,
    Address
}

public sealed record OpenContent(OpenContentKind Kind, string Uri, string Action, bool Browsable)
{
    private static readonly Regex SchemeRegex = new(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:\S+$", RegexOptions.Compiled);
    private static readonly Regex EmailRegex = new(@"^[^\s@]+@[^\s@]+\.[a-zA-Z]{2,}$", RegexOptions.Compiled);
    private static readonly Regex WebRegex = new(@"^(www\.)?[a-zA-Z0-9\-]+(\.[a-zA-Z0-9\-]+)*\.[a-zA-Z]{2,}(/\S*)?$", RegexOptions.Compiled);
    private static readonly Regex PhoneRegex = new(@"^\+?[\d\s\-().*#]{5,}$", RegexOptions.Compiled);

    public OpenContent? TextMessageCounterpart =>
        Kind == OpenContentKind.PhoneNumber && Uri.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
            ? new OpenContent(OpenContentKind.TextMessage, "smsto:" + Uri["tel:".Length..], "android.intent.action.SENDTO", false)
            : null;

    public static OpenContent? Plan(string? rawText)
    {
        string text = (rawText ?? "").Trim();
        if (text.Length == 0 || text.Contains('\n')) return null;

        if (SchemeRegex.IsMatch(text))
        {
            string scheme = text[..text.IndexOf(':')].ToLowerInvariant();
            return scheme switch
            {
                "tel" or "telprompt" => Phone(text[(scheme.Length + 1)..]),
                "sms" or "mms" or "mmsto" or "smsto" => new OpenContent(OpenContentKind.TextMessage, text, "android.intent.action.SENDTO", false),
                "mailto" => new OpenContent(OpenContentKind.Email, text, "android.intent.action.VIEW", true),
                "geo" or "maps" or "comgooglemaps" => new OpenContent(OpenContentKind.Address, text, "android.intent.action.VIEW", true),
                "file" => null,
                _ => new OpenContent(OpenContentKind.Link, text, "android.intent.action.VIEW", true)
            };
        }
        if (EmailRegex.IsMatch(text))
        {
            return new OpenContent(OpenContentKind.Email, "mailto:" + text, "android.intent.action.VIEW", true);
        }
        if (WebRegex.IsMatch(text))
        {
            return new OpenContent(OpenContentKind.Link, "https://" + text, "android.intent.action.VIEW", true);
        }
        if (PhoneRegex.IsMatch(text))
        {
            return Phone(text);
        }
        return null;
    }

    private static OpenContent? Phone(string number)
    {
        var sb = new StringBuilder();
        foreach (char c in number)
        {
            if (char.IsAsciiDigit(c) || "*#;,".Contains(c))
            {
                sb.Append(c);
            }
            else if (c == '+' && sb.Length == 0)
            {
                sb.Append(c);
            }
        }
        string cleaned = sb.ToString();
        if (!cleaned.Any(char.IsAsciiDigit)) return null;
        return new OpenContent(
            OpenContentKind.PhoneNumber,
            "tel:" + cleaned.Replace("#", "%23", StringComparison.Ordinal),
            "android.intent.action.DIAL",
            false);
    }
}

// ==================== 4. Squarified Treemap Layout (Storage Visual Drill-Down) ====================
public readonly record struct TreemapInput(string Label, string Subtitle, double Weight, Color Color, string? TagPath = null);
public readonly record struct TreemapCell(TreemapInput Item, Rect Bounds);

public static class SquarifiedTreemap
{
    public static IReadOnlyList<TreemapCell> Layout(IEnumerable<TreemapInput> rawItems, double width, double height)
    {
        var items = rawItems.Where(x => x.Weight > 0).OrderByDescending(x => x.Weight).ToList();
        var cells = new List<TreemapCell>();
        if (items.Count == 0 || width <= 4 || height <= 4) return cells;

        double totalWeight = items.Sum(x => x.Weight);
        double totalArea = width * height;
        var scaled = items.Select(x => (Item: x, Area: x.Weight / totalWeight * totalArea)).ToList();

        Rect remaining = new(0, 0, width, height);
        var currentRow = new List<(TreemapInput Item, double Area)>();

        foreach (var entry in scaled)
        {
            if (currentRow.Count == 0)
            {
                currentRow.Add(entry);
                continue;
            }
            double shortSide = Math.Min(remaining.Width, remaining.Height);
            if (shortSide <= 0.5) break;

            double currentWorst = WorstAspect(currentRow, shortSide);
            currentRow.Add(entry);
            double nextWorst = WorstAspect(currentRow, shortSide);

            if (nextWorst > currentWorst)
            {
                currentRow.RemoveAt(currentRow.Count - 1);
                remaining = CommitRow(currentRow, remaining, cells);
                currentRow.Clear();
                currentRow.Add(entry);
            }
        }

        if (currentRow.Count > 0 && remaining.Width > 0.5 && remaining.Height > 0.5)
        {
            CommitRow(currentRow, remaining, cells);
        }
        return cells;
    }

    private static double WorstAspect(List<(TreemapInput Item, double Area)> row, double side)
    {
        double sum = row.Sum(r => r.Area);
        if (sum <= 0 || side <= 0) return double.MaxValue;
        double maxA = row.Max(r => r.Area);
        double minA = Math.Max(row.Min(r => r.Area), 1e-6);
        double s2 = side * side;
        double sum2 = sum * sum;
        return Math.Max((s2 * maxA) / sum2, sum2 / (s2 * minA));
    }

    private static Rect CommitRow(List<(TreemapInput Item, double Area)> row, Rect rect, List<TreemapCell> output)
    {
        double rowArea = row.Sum(r => r.Area);
        if (rect.Width >= rect.Height)
        {
            double stripWidth = Math.Clamp(rowArea / Math.Max(rect.Height, 1.0), 0.0, rect.Width);
            double y = rect.Y;
            foreach (var r in row)
            {
                double h = rowArea > 0 ? (r.Area / rowArea * rect.Height) : 0;
                output.Add(new TreemapCell(r.Item, new Rect(rect.X, y, stripWidth, Math.Max(0, h))));
                y += h;
            }
            return new Rect(rect.X + stripWidth, rect.Y, Math.Max(0, rect.Width - stripWidth), rect.Height);
        }
        else
        {
            double stripHeight = Math.Clamp(rowArea / Math.Max(rect.Width, 1.0), 0.0, rect.Height);
            double x = rect.X;
            foreach (var r in row)
            {
                double w = rowArea > 0 ? (r.Area / rowArea * rect.Width) : 0;
                output.Add(new TreemapCell(r.Item, new Rect(x, rect.Y, Math.Max(0, w), stripHeight)));
                x += w;
            }
            return new Rect(rect.X, rect.Y + stripHeight, rect.Width, Math.Max(0, rect.Height - stripHeight));
        }
    }
}

// ==================== 5. ISO/IEC 18004 Scannable QR Bitmap Generator (Zero NuGet) ====================
public static class QrCodeBitmapGenerator
{
    /// <summary>
    /// Encodes a UTF-8 payload (up to 106 bytes, e.g. WIFI:T:ADB;S:studio-...;P:...;;)
    /// into an ISO/IEC 18004 Version 5-L (37x37) QR matrix and renders a crisp scannable BitmapSource.
    /// </summary>
    public static bool[,] EncodeMatrix(string payload)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(payload ?? "");
        if (utf8.Length > 106)
        {
            utf8 = utf8[..106];
        }

        // Version 5-L: 37x37, single ECC block of 108 data codewords + 26 ECC codewords = 134 codewords
        const int size = 37;
        const int dataCodewords = 108;
        const int eccCodewords = 26;

        byte[] data = new byte[dataCodewords];
        int bitPos = 0;

        static void AppendBits(byte[] buf, ref int pos, int val, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                if (((val >> i) & 1) != 0)
                {
                    buf[pos >> 3] |= (byte)(1 << (7 - (pos & 7)));
                }
                pos++;
            }
        }

        // Byte mode indicator (0100) + 8-bit character count + payload bytes + terminator
        AppendBits(data, ref bitPos, 0b0100, 4);
        AppendBits(data, ref bitPos, utf8.Length, 8);
        foreach (byte b in utf8)
        {
            AppendBits(data, ref bitPos, b, 8);
        }
        int remainingBits = dataCodewords * 8 - bitPos;
        AppendBits(data, ref bitPos, 0, Math.Min(4, remainingBits));
        while ((bitPos & 7) != 0) bitPos++;

        byte padByte = 0xEC;
        for (int idx = bitPos >> 3; idx < dataCodewords; idx++)
        {
            data[idx] = padByte;
            padByte = (byte)(padByte == 0xEC ? 0x11 : 0xEC);
        }

        byte[] ecc = ComputeReedSolomon(data, eccCodewords);
        byte[] allCodewords = new byte[dataCodewords + eccCodewords];
        Buffer.BlockCopy(data, 0, allCodewords, 0, dataCodewords);
        Buffer.BlockCopy(ecc, 0, allCodewords, dataCodewords, eccCodewords);

        bool[,] modules = new bool[size, size];
        bool[,] isFunction = new bool[size, size];

        void SetFunction(int r, int c, bool dark)
        {
            if (r >= 0 && r < size && c >= 0 && c < size)
            {
                modules[r, c] = dark;
                isFunction[r, c] = true;
            }
        }

        void DrawFinder(int top, int left)
        {
            for (int dr = -1; dr <= 7; dr++)
            {
                for (int dc = -1; dc <= 7; dc++)
                {
                    bool dark = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6
                        && (dr == 0 || dr == 6 || dc == 0 || dc == 6 || (dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4));
                    SetFunction(top + dr, left + dc, dark);
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(0, size - 7);
        DrawFinder(size - 7, 0);

        // Alignment pattern for Version 5 at (30, 30)
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                bool dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                SetFunction(30 + dr, 30 + dc, dark);
            }
        }

        // Timing patterns
        for (int i = 8; i < size - 8; i++)
        {
            if (!isFunction[6, i]) SetFunction(6, i, (i & 1) == 0);
            if (!isFunction[i, 6]) SetFunction(i, 6, (i & 1) == 0);
        }

        // Reserve format areas + dark module
        for (int i = 0; i <= 8; i++)
        {
            if (!isFunction[8, i]) SetFunction(8, i, false);
            if (!isFunction[i, 8]) SetFunction(i, 8, false);
        }
        for (int i = 0; i < 8; i++)
        {
            SetFunction(8, size - 1 - i, false);
            SetFunction(size - 1 - i, 8, false);
        }
        SetFunction(size - 8, 8, true);

        // Zigzag data placement
        int bitIdx = 0;
        int totalBits = allCodewords.Length * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (isFunction[r, c]) continue;
                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((allCodewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    // Apply Mask 0: (r + c) % 2 == 0
                    if (((r + c) & 1) == 0) dark = !dark;
                    modules[r, c] = dark;
                }
            }
            upward = !upward;
        }

        // Format info for Level L (01) + Mask 0 (000) = 0x77C4
        const int formatBits = 0x77C4;
        static bool FBit(int i) => ((formatBits >> i) & 1) != 0;

        int[] topCols = { 0, 1, 2, 3, 4, 5, 7, 8 };
        for (int k = 0; k < 8; k++) modules[8, topCols[k]] = FBit(14 - k);
        int[] leftRows = { 7, 5, 4, 3, 2, 1, 0 };
        for (int k = 0; k < 7; k++) modules[leftRows[k], 8] = FBit(6 - k);

        for (int k = 0; k < 7; k++) modules[size - 1 - k, 8] = FBit(14 - k);
        for (int k = 0; k < 8; k++) modules[8, size - 8 + k] = FBit(7 - k);

        return modules;
    }

    public static BitmapSource Render(string payload, int scale = 5, int quietZone = 3)
    {
        bool[,] matrix = EncodeMatrix(payload);
        int n = matrix.GetLength(0);
        int totalModules = n + quietZone * 2;
        int imgPx = totalModules * scale;
        int stride = imgPx * 4;
        byte[] bgra = new byte[stride * imgPx];
        Array.Fill(bgra, (byte)255); // Crisp white background

        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++)
            {
                if (!matrix[r, c]) continue;
                int startY = (r + quietZone) * scale;
                int startX = (c + quietZone) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowOff = (startY + dy) * stride;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int pxOff = rowOff + (startX + dx) * 4;
                        bgra[pxOff] = 17;     // B
                        bgra[pxOff + 1] = 24; // G
                        bgra[pxOff + 2] = 39; // R
                        bgra[pxOff + 3] = 255;
                    }
                }
            }
        }

        var bmp = BitmapSource.Create(imgPx, imgPx, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        bmp.Freeze();
        return bmp;
    }

    private static byte[] ComputeReedSolomon(byte[] data, int degree)
    {
        byte[] gen = new byte[degree];
        gen[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                gen[j] = GfMul(gen[j], (byte)root);
                if (j + 1 < degree) gen[j] ^= gen[j + 1];
            }
            root = GfMul((byte)root, 0x02);
        }

        byte[] rem = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            for (int j = 0; j < degree; j++)
            {
                rem[j] ^= GfMul(gen[j], factor);
            }
        }
        return rem;
    }

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        int xi = x;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * xi;
        }
        return (byte)z;
    }
}

// ==================== 6. DragOutFileNames (DOS-Reserved, Illegal-Char, Surrogate-Safe & Dedup) ====================
public static class DragOutFileNames
{
    private static readonly HashSet<string> DosReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string[] SanitizeBatch(IReadOnlyList<string> rawDisplayNames)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new string[rawDisplayNames.Count];

        for (int idx = 0; idx < rawDisplayNames.Count; idx++)
        {
            string raw = rawDisplayNames[idx] ?? "";
            char[] cleanedChars = raw
                .Select(c => (c >= ' ' && !"<>:\"/\\|?*".Contains(c)) ? c : '_')
                .ToArray();
            string text = new string(cleanedChars).Trim().TrimEnd(' ', '.');
            if (text.Length == 0)
            {
                text = "file";
            }

            string stem = Path.GetFileNameWithoutExtension(text);
            if (DosReservedNames.Contains(stem))
            {
                text = "_" + text;
            }

            if (text.Length > 240)
            {
                text = text[..240];
            }
            if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
            {
                text = text[..^1];
            }
            if (text.Length == 0)
            {
                text = "file";
            }

            string candidate = text;
            int suffix = 2;
            while (!used.Add(candidate))
            {
                candidate = $"{Path.GetFileNameWithoutExtension(text)} ({suffix}){Path.GetExtension(text)}";
                suffix++;
            }
            results[idx] = candidate;
        }
        return results;
    }

    public static string SanitizeSingle(string? rawDisplayName) =>
        SanitizeBatch(new[] { rawDisplayName ?? "" })[0];
}

// ==================== 7. AppSearchMatcher (ICU Any-Latin Pinyin / Acronym + Managed Fallback) ====================
public static class AppSearchMatcher
{
    private const CompareOptions LooseOptions =
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

    private const string TranslitRuleId = "Any-Latin; NFD; [:Nonspacing Mark:] Remove; NFC; Lower";
    private static readonly ConcurrentDictionary<string, (string Folded, string Compact, string Initials)> Cache = new(StringComparer.Ordinal);
    private static volatile bool _icuAvailable = true;

    [DllImport("icu.dll", EntryPoint = "utrans_openU", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr utrans_openU(
        string id,
        int idLength,
        int direction,
        string? rules,
        int rulesLength,
        IntPtr parseError,
        ref int status);

    [DllImport("icu.dll", EntryPoint = "utrans_transUChars", ExactSpelling = true)]
    private static extern unsafe void utrans_transUChars(
        IntPtr trans,
        char* text,
        ref int textLength,
        int textCapacity,
        int start,
        ref int limit,
        ref int status);

    [DllImport("icu.dll", EntryPoint = "utrans_close", ExactSpelling = true)]
    private static extern void utrans_close(IntPtr trans);

    public static bool Matches(
        string? displayName,
        string? packageName,
        string? rawQuery,
        bool isWorkProfile = false,
        string? profileName = null)
    {
        string query = (rawQuery ?? "").Trim();
        if (query.Length == 0) return true;

        string name = displayName ?? "";
        if (name.Length > 0 && CultureInfo.CurrentCulture.CompareInfo.IndexOf(name, query, LooseOptions) >= 0)
        {
            return true;
        }
        if (!string.IsNullOrEmpty(packageName) && packageName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (isWorkProfile && MatchesWorkProfileQuery(query, profileName))
        {
            return true;
        }

        string queryCompact = FoldToLatinKeys(TransliterateToLatin(query)).Compact;
        if (queryCompact.Length == 0) return false;

        if (name.Length > 0)
        {
            var keys = Cache.GetOrAdd(name, static n => FoldToLatinKeys(TransliterateToLatin(n)));
            if (keys.Compact.Contains(queryCompact, StringComparison.Ordinal)
                || keys.Initials.Contains(queryCompact, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (isWorkProfile)
        {
            foreach (string tag in GetWorkProfileSearchTokens(profileName))
            {
                var tagKeys = Cache.GetOrAdd(tag, static n => FoldToLatinKeys(TransliterateToLatin(n)));
                if (tagKeys.Compact.Contains(queryCompact, StringComparison.Ordinal)
                    || tagKeys.Initials.Contains(queryCompact, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool MatchesWorkProfileQuery(string query, string? profileName)
    {
        if ("工作资料".Contains(query, StringComparison.OrdinalIgnoreCase)
            || "work profile".Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(profileName)
            && CultureInfo.CurrentCulture.CompareInfo.IndexOf(profileName, query, LooseOptions) >= 0)
        {
            return true;
        }
        return false;
    }

    private static IEnumerable<string> GetWorkProfileSearchTokens(string? profileName)
    {
        yield return "工作";
        yield return "工作资料";
        yield return "work profile";
        if (!string.IsNullOrWhiteSpace(profileName))
        {
            yield return profileName.Trim();
        }
    }

    public static (string Folded, string Compact, string Initials) FoldToLatinKeys(string latin)
    {
        if (string.IsNullOrEmpty(latin)) return ("", "", "");
        var foldedSb = new StringBuilder(latin.Length);
        foreach (Rune rune in latin.Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
            {
                foldedSb.Append(rune.ToString());
            }
        }
        string folded = foldedSb.ToString().ToLowerInvariant().Normalize();

        var compactSb = new StringBuilder(folded.Length);
        var initialsSb = new StringBuilder(16);
        bool wordBoundary = true;
        foreach (Rune rune in folded.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                string s = rune.ToString();
                compactSb.Append(s);
                if (wordBoundary)
                {
                    initialsSb.Append(s);
                }
                wordBoundary = false;
            }
            else
            {
                wordBoundary = true;
            }
        }
        return (folded, compactSb.ToString(), initialsSb.ToString());
    }

    private static readonly (string Cjk, string Pinyin)[] BuiltinPinyinFallbacks =
    {
        ("壶中界", "hu zhong jie"),
        ("工作资料", "gong zuo zi liao"),
        ("工作", "gong zuo"),
        ("个人", "ge ren"),
        ("微信", "wei xin"),
        ("企业微信", "qi ye wei xin")
    };

    private static string ApplyFallbackPinyinIfNeeded(string original, string candidate)
    {
        if (!string.Equals(original, candidate, StringComparison.Ordinal)) return candidate;
        string replaced = original;
        foreach (var (cjk, py) in BuiltinPinyinFallbacks)
        {
            if (replaced.Contains(cjk, StringComparison.Ordinal))
            {
                replaced = replaced.Replace(cjk, $" {py} ", StringComparison.Ordinal);
            }
        }
        return replaced;
    }

    public static unsafe string TransliterateToLatin(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (!_icuAvailable) return ApplyFallbackPinyinIfNeeded(value, value);

        // Fast path for pure ASCII strings: skip ICU P/Invoke completely
        bool allAscii = true;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] > 0x7F) { allAscii = false; break; }
        }
        if (allAscii) return value;

        try
        {
            int err = 0;
            IntPtr handle = utrans_openU(TranslitRuleId, TranslitRuleId.Length, 0, null, 0, IntPtr.Zero, ref err);
            if (err > 0 || handle == IntPtr.Zero) return ApplyFallbackPinyinIfNeeded(value, value);
            try
            {
                int cap = Math.Max(128, value.Length * 8);
                while (cap <= 16384)
                {
                    char[] buf = new char[cap];
                    value.CopyTo(0, buf, 0, value.Length);
                    int textLen = value.Length;
                    int limit = textLen;
                    err = 0;
                    fixed (char* ptr = buf)
                    {
                        utrans_transUChars(handle, ptr, ref textLen, cap, 0, ref limit, ref err);
                    }
                    if (err == 15) // U_BUFFER_OVERFLOW_ERROR
                    {
                        cap = Math.Max(cap * 2, textLen + 4);
                        continue;
                    }
                    if (err > 0 || textLen < 0 || textLen > buf.Length) return ApplyFallbackPinyinIfNeeded(value, value);
                    return ApplyFallbackPinyinIfNeeded(value, new string(buf, 0, textLen));
                }
            }
            finally
            {
                utrans_close(handle);
            }
        }
        catch
        {
            _icuAvailable = false;
        }
        return ApplyFallbackPinyinIfNeeded(value, value);
    }
}

// ==================== 7b. WorkProfileAppIdentity (Composite (packageName, userId) Slot, Cache & Shortcut Helpers) ====================
public static class WorkProfileAppIdentity
{
    public static string AppSlotKey(string? packageName, int userId = 0)
    {
        string pkg = (packageName ?? "").Trim();
        return userId > 0 ? $"{pkg}@u{userId}" : pkg;
    }

    public static (string PackageName, int UserId) ParseSlotKey(string? slotKey)
    {
        string raw = (slotKey ?? "").Trim();
        int at = raw.LastIndexOf("@u", StringComparison.Ordinal);
        if (at > 0 && int.TryParse(raw[(at + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid) && uid >= 0)
        {
            return (raw[..at], uid);
        }
        return (raw, 0);
    }

    public static string FusionAppKey(string serial, string? packageName, int userId = 0)
    {
        string pkg = string.IsNullOrWhiteSpace(packageName) ? "main" : packageName.Trim();
        return (userId > 0 && !string.IsNullOrWhiteSpace(packageName))
            ? $"{serial}/{pkg}@u{userId}"
            : $"{serial}/{pkg}";
    }

    public static string IconCacheKey(string serial, string packageName, int userId = 0) =>
        $"{serial ?? ""}:{(packageName ?? "").Trim()}#{Math.Max(0, userId)}";

    public static string SafeShortcutFileStem(string packageName, int userId = 0)
    {
        string safePkg = string.Concat((packageName ?? "").Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '_'));
        return userId > 0 ? $"{safePkg}_u{userId}" : safePkg;
    }

    public static (int UserId, bool IsWorkProfile, string ProfileName) ReadFromJson(JsonNode? appNode)
    {
        int userId = 0;
        try { userId = Math.Max(0, appNode?["user_id"]?.GetValue<int>() ?? 0); } catch { }

        bool jsonWork = false;
        try { jsonWork = appNode?["is_work_profile"]?.GetValue<bool>() ?? false; } catch { }

        bool isWork = userId > 0 || jsonWork;
        string rawProfile = "";
        try { rawProfile = (appNode?["profile_name"]?.GetValue<string>() ?? "").Trim(); } catch { }

        string profileName = isWork && string.IsNullOrEmpty(rawProfile) ? "工作资料" : rawProfile;
        return (userId, isWork, profileName);
    }

    public static string FormatShortcutArguments(string? serial, string packageName, int userId = 0)
    {
        string cleanPkg = QuoteIfNeeded((packageName ?? "").Trim());
        int uid = Math.Max(0, userId);
        if (!string.IsNullOrWhiteSpace(serial))
        {
            return $"--launch-app {QuoteIfNeeded(serial.Trim())} {cleanPkg} --user {uid}";
        }
        return $"--launch-meld {cleanPkg} --user {uid}";
    }

    public static bool TryParseLaunchArguments(
        IReadOnlyList<string> args,
        out string? serial,
        out string? packageName,
        out int userId)
    {
        serial = null;
        packageName = null;
        userId = 0;
        if (args == null || args.Count == 0) return false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg == "--launch-app" && i + 2 < args.Count)
            {
                serial = args[++i];
                var (parsedPkg, slotUid) = ParseSlotKey(args[++i]);
                packageName = parsedPkg;
                userId = slotUid;
            }
            else if (arg == "--launch-meld" && i + 1 < args.Count)
            {
                var (parsedPkg, slotUid) = ParseSlotKey(args[++i]);
                packageName = parsedPkg;
                userId = slotUid;
            }
            else if (arg == "--user" && i + 1 < args.Count
                     && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int explicitUid))
            {
                userId = Math.Max(0, explicitUid);
            }
        }
        return !string.IsNullOrWhiteSpace(packageName);
    }

    private static string QuoteIfNeeded(string token) =>
        token.Any(char.IsWhiteSpace) ? $"\"{token}\"" : token;
}

// ==================== 8. PNG-Embedded Windows .ICO Writer & Notification Relative Time ====================
public static class PngIconConverter
{
    private static ReadOnlySpan<byte> PngSignature => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>
    /// Wraps a PNG image buffer in a standards-compliant 32-bpp Windows .ICO container
    /// (matching AppShortcutFiles.Ico) so Desktop and Start Menu shortcuts render crisp app icons.
    /// </summary>
    public static byte[]? BuildIcoFromPng(ReadOnlySpan<byte> png)
    {
        if (png.Length < 24 || !png[..8].SequenceEqual(PngSignature)) return null;

        int width = BinaryPrimitives.ReadInt32BigEndian(png.Slice(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.Slice(20, 4));
        if (width <= 0 || height <= 0) return null;

        byte icoW = width >= 256 ? (byte)0 : (byte)width;
        byte icoH = height >= 256 ? (byte)0 : (byte)height;

        byte[] outBytes = new byte[22 + png.Length];
        Span<byte> span = outBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), 0); // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), 1); // Type = 1 (ICON)
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), 1); // Count = 1
        span[6] = icoW;
        span[7] = icoH;
        span[8] = 0; // Palette count
        span[9] = 0; // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10, 2), 1);  // Color planes
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), 32); // Bits per pixel
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(14, 4), png.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(18, 4), 22);  // Offset to PNG data
        png.CopyTo(span.Slice(22));
        return outBytes;
    }
}

public static class RelativeTimeFormatter
{
    public static string FormatZh(DateTimeOffset timestamp, DateTimeOffset now)
    {
        TimeSpan diff = now - timestamp;
        if (diff.TotalSeconds < 45) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{Math.Max(1, (int)Math.Floor(diff.TotalMinutes))} 分钟前";
        if (diff.TotalHours < 24 && timestamp.LocalDateTime.Date == now.LocalDateTime.Date)
        {
            return $"{Math.Max(1, (int)Math.Floor(diff.TotalHours))} 小时前";
        }
        if (timestamp.LocalDateTime.Date == now.LocalDateTime.Date.AddDays(-1))
        {
            return $"昨天 {timestamp.ToLocalTime():HH:mm}";
        }
        return timestamp.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
