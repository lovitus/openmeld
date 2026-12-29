using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenMeld.Desktop.Services;

/// <summary>
/// Pure C# ISO-BMFF / MP4 metadata box rewriter injecting moov/udta/meta/ilst
/// (©nam title, ©ART artist, covr PNG artwork) and shifting stco/co64 chunk offsets
/// whenever moov precedes mdat.
/// </summary>
public static class Mp4MetadataWriter
{
    private readonly record struct BoxSpan(string Type, int Offset, int Size, int Header);

    private static readonly HashSet<string> ContainerBoxes = new(StringComparer.Ordinal)
    {
        "moov", "trak", "mdia", "minf", "stbl", "edts", "dinf"
    };

    public static byte[] With(ReadOnlySpan<byte> mp4, string title, string artist, byte[]? coverPng)
    {
        List<BoxSpan> topBoxes = ParseBoxes(mp4);
        BoxSpan moov = topBoxes.FirstOrDefault(b => b.Type == "moov");
        BoxSpan mdat = topBoxes.FirstOrDefault(b => b.Type == "mdat");
        if (moov.Type == null)
        {
            throw new InvalidDataException("MP4 stream does not contain a moov box.");
        }

        ReadOnlySpan<byte> moovPayload = mp4.Slice(moov.Offset + moov.Header, moov.Size - moov.Header);
        List<BoxSpan> keptChildren = ParseBoxes(moovPayload)
            .Where(child => child.Type != "udta")
            .ToList();

        var moovParts = new List<byte[]>(keptChildren.Count + 1);
        foreach (BoxSpan child in keptChildren)
        {
            moovParts.Add(moovPayload.Slice(child.Offset, child.Size).ToArray());
        }
        moovParts.Add(BuildUdtaBox(title ?? "", artist ?? "", coverPng));

        int newMoovSize = 8 + moovParts.Sum(p => p.Length);
        int delta = newMoovSize - moov.Size;

        if (mdat.Type != null && moov.Offset < mdat.Offset && delta != 0)
        {
            foreach (byte[] part in moovParts)
            {
                ShiftChunkOffsets(part, delta);
            }
        }

        using var ms = new MemoryStream(Math.Max(64, mp4.Length + delta));
        foreach (BoxSpan box in topBoxes)
        {
            if (box.Type == "moov")
            {
                byte[] concatenated = moovParts.SelectMany(p => p).ToArray();
                ms.Write(MakeBox("moov", concatenated));
            }
            else
            {
                ms.Write(mp4.Slice(box.Offset, box.Size));
            }
        }
        return ms.ToArray();
    }

    public static byte[]? ReadItem(ReadOnlySpan<byte> mp4, string type)
    {
        string normalized = type switch
        {
            "covr" => "covr",
            _ when type.StartsWith('\u00A9') => type,
            _ => "\u00A9" + type
        };
        byte[]? dataBody = FindBoxPayload(mp4, new[] { "moov", "udta", "meta", "ilst", normalized, "data" });
        if (dataBody == null || dataBody.Length < 8)
        {
            return null;
        }
        return dataBody[8..];
    }

    private static List<BoxSpan> ParseBoxes(ReadOnlySpan<byte> data)
    {
        var list = new List<BoxSpan>();
        long boxSize;
        for (int offset = 0; offset + 8 <= data.Length; offset += (int)boxSize)
        {
            boxSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            string type = Encoding.Latin1.GetString(data.Slice(offset + 4, 4));
            int headerLen = 8;

            if (boxSize == 1L)
            {
                if (offset + 16 > data.Length)
                {
                    throw new InvalidDataException($"64-bit box {type} header truncated at {offset}.");
                }
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                headerLen = 16;
            }
            else if (boxSize == 0L)
            {
                boxSize = data.Length - offset;
            }

            if (boxSize < headerLen || offset + boxSize > data.Length)
            {
                throw new InvalidDataException($"Box {type} at {offset} (size {boxSize}) exceeds buffer length {data.Length}.");
            }
            list.Add(new BoxSpan(type, offset, (int)boxSize, headerLen));
        }
        return list;
    }

    private static void ShiftChunkOffsets(Span<byte> box, int delta)
    {
        if (box.Length < 8) return;
        string type = Encoding.Latin1.GetString(box.Slice(4, 4));
        if (ContainerBoxes.Contains(type))
        {
            uint rawLen = BinaryPrimitives.ReadUInt32BigEndian(box[..4]);
            int hdr = rawLen == 1u ? 16 : 8;
            if (box.Length <= hdr) return;
            foreach (BoxSpan child in ParseBoxes(box.Slice(hdr)))
            {
                ShiftChunkOffsets(box.Slice(hdr + child.Offset, child.Size), delta);
            }
            return;
        }

        if (type != "stco" && type != "co64") return;
        if (box.Length < 16) return;

        int entryCount = (int)BinaryPrimitives.ReadUInt32BigEndian(box.Slice(12, 4));
        for (int i = 0; i < entryCount; i++)
        {
            if (type == "stco")
            {
                int pos = 16 + i * 4;
                if (pos + 4 > box.Length) break;
                Span<byte> slot = box.Slice(pos, 4);
                uint oldOff = BinaryPrimitives.ReadUInt32BigEndian(slot);
                BinaryPrimitives.WriteUInt32BigEndian(slot, checked((uint)((long)oldOff + delta)));
            }
            else
            {
                int pos = 16 + i * 8;
                if (pos + 8 > box.Length) break;
                Span<byte> slot = box.Slice(pos, 8);
                ulong oldOff = BinaryPrimitives.ReadUInt64BigEndian(slot);
                BinaryPrimitives.WriteUInt64BigEndian(slot, checked((ulong)((long)oldOff + delta)));
            }
        }
    }

    private static byte[] BuildUdtaBox(string title, string artist, byte[]? coverPng)
    {
        // Apple QuickTime/iTunes meta hdlr payload: 8 zero bytes + "mdir" + "appl" + 9 zero bytes (25 bytes)
        byte[] hdlrBody = new byte[25];
        "mdir"u8.CopyTo(hdlrBody.AsSpan(8, 4));
        "appl"u8.CopyTo(hdlrBody.AsSpan(12, 4));

        var items = new List<byte[]>
        {
            MakeIlstItem(new byte[] { 0xA9, (byte)'n', (byte)'a', (byte)'m' }, dataType: 1, Encoding.UTF8.GetBytes(title)),
            MakeIlstItem(new byte[] { 0xA9, (byte)'A', (byte)'R', (byte)'T' }, dataType: 1, Encoding.UTF8.GetBytes(artist))
        };

        if (coverPng is { Length: > 0 })
        {
            items.Add(MakeIlstItem("covr"u8.ToArray(), dataType: 14, coverPng));
        }

        var metaPayload = new List<byte>(64)
        {
            0, 0, 0, 0 // FullBox version (0) + flags (0)
        };
        metaPayload.AddRange(MakeBox("hdlr", hdlrBody));
        metaPayload.AddRange(MakeBox("ilst", items.SelectMany(x => x).ToArray()));

        return MakeBox("udta", MakeBox("meta", metaPayload.ToArray()));
    }

    private static byte[] MakeIlstItem(byte[] fourCc, int dataType, byte[] value)
    {
        byte[] dataPayload = new byte[8 + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(dataPayload.AsSpan(0, 4), dataType);
        // bytes 4..7 = locale indicator 0
        value.CopyTo(dataPayload, 8);
        return MakeBox(fourCc, MakeBox("data", dataPayload));
    }

    private static byte[] MakeBox(string type, byte[] body) =>
        MakeBox(Encoding.Latin1.GetBytes(type), body);

    private static byte[] MakeBox(byte[] type, byte[] body)
    {
        byte[] box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), checked((uint)box.Length));
        type.AsSpan(0, 4).CopyTo(box.AsSpan(4, 4));
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[]? FindBoxPayload(ReadOnlySpan<byte> data, string[] path)
    {
        foreach (BoxSpan box in ParseBoxes(data))
        {
            if (box.Type != path[0]) continue;
            ReadOnlySpan<byte> body = data.Slice(box.Offset + box.Header, box.Size - box.Header);
            if (path.Length == 1)
            {
                return body.ToArray();
            }
            ReadOnlySpan<byte> childrenSpan = box.Type == "meta" && body.Length >= 4
                ? body.Slice(4)
                : body;
            return FindBoxPayload(childrenSpan, path[1..]);
        }
        return null;
    }
}

/// <summary>
/// Studio-grade 1024x1024 Call Recording Cover PNG renderer built natively on WPF DrawingVisual
/// and RenderTargetBitmap (zero external Direct2D NuGet required; 100% Windows 10 Pro N &amp; Windows 11 compatible).
/// Renders dot-grid paper texture, radial-shadow circular caller avatar or silhouette,
/// 56-bar waveform envelope, caller title, and localized timestamp.
/// </summary>
public static class CallCoverArtRenderer
{
    public const int Side = 1024;

    public static byte[]? RenderPng(
        string wordmark,
        string title,
        string subtitle,
        byte[]? avatarBytes,
        IReadOnlyList<float>? envelope)
    {
        try
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                return RenderOnStaThread(wordmark, title, subtitle, avatarBytes, envelope);
            }

            byte[]? result = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    result = RenderOnStaThread(wordmark, title, subtitle, avatarBytes, envelope);
                }
                catch
                {
                    result = null;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();
            staThread.Join(3000);
            return result;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatTimestampSubtitle(DateTimeOffset startedAt)
    {
        var culture = CultureInfo.CurrentCulture;
        return startedAt.ToLocalTime().ToString(
            culture.DateTimeFormat.LongDatePattern + " " + culture.DateTimeFormat.ShortTimePattern,
            culture);
    }

    private static byte[] RenderOnStaThread(
        string wordmark,
        string title,
        string subtitle,
        byte[]? avatarBytes,
        IReadOnlyList<float>? envelope)
    {
        const double s = Side;
        var bgBrush = new SolidColorBrush(Color.FromRgb(247, 247, 245));
        var dotBrush = new SolidColorBrush(Color.FromRgb(236, 236, 233));
        var wordmarkBrush = new SolidColorBrush(Color.FromRgb(74, 79, 88));
        var titleBrush = new SolidColorBrush(Color.FromRgb(43, 47, 54));
        var subtitleBrush = new SolidColorBrush(Color.FromRgb(138, 143, 152));
        var waveBrush = new SolidColorBrush(Color.FromRgb(185, 190, 203));
        var silhouetteBrush = new SolidColorBrush(Color.FromRgb(233, 234, 236));

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            // 1. Warm paper background + dot-grid texture
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, s, s));
            double step = s * 0.0274; // clean 2x stride dot grid for fast rendering
            double dotRadius = s * 0.0014;
            for (double y = step / 2.0; y < s; y += step)
            {
                for (double x = step / 2.0; x < s; x += step)
                {
                    dc.DrawEllipse(dotBrush, null, new Point(x, y), dotRadius, dotRadius);
                }
            }

            // 2. Top-right wordmark
            if (!string.IsNullOrWhiteSpace(wordmark))
            {
                DrawFittedLine(dc, wordmark, 50.0, FontWeights.ExtraBold, wordmarkBrush, 64.0, s - 128.0, TextAlignment.Right, 90.0);
            }

            // 3. Radial shadow + 430px circular caller avatar or silhouette
            double diameter = s * 0.42;
            double radius = diameter / 2.0;
            Point center = new(s / 2.0, s * 0.373);
            double shadowPad = s * 0.026;
            double shadowRadius = radius + shadowPad;
            Point shadowCenter = new(center.X, center.Y + s * 0.008);

            var shadowGrad = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.5, 0.5),
                Center = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5,
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(56, 89, 94, 107), Math.Max(0.0, (radius - shadowPad) / shadowRadius)),
                    new GradientStop(Color.FromArgb(28, 89, 94, 107), radius / shadowRadius),
                    new GradientStop(Color.FromArgb(0, 89, 94, 107), 1.0)
                }
            };
            dc.DrawEllipse(shadowGrad, null, shadowCenter, shadowRadius, shadowRadius);
            dc.DrawEllipse(bgBrush, null, center, radius, radius);

            bool drewPhoto = false;
            if (avatarBytes is { Length: > 0 })
            {
                try
                {
                    using var ms = new MemoryStream(avatarBytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();

                    dc.PushClip(new EllipseGeometry(center, radius, radius));
                    dc.DrawImage(bmp, new Rect(center.X - radius, center.Y - radius, diameter, diameter));
                    dc.Pop();
                    drewPhoto = true;
                }
                catch { }
            }

            if (!drewPhoto)
            {
                var avatarGrad = new LinearGradientBrush(
                    Color.FromRgb(182, 186, 193),
                    Color.FromRgb(164, 168, 177),
                    90.0);
                dc.DrawEllipse(avatarGrad, null, center, radius, radius);
                dc.PushClip(new EllipseGeometry(center, radius, radius));
                dc.DrawEllipse(silhouetteBrush, null, new Point(center.X, center.Y - diameter * 0.142), diameter * 0.127, diameter * 0.127);
                dc.DrawEllipse(silhouetteBrush, null, new Point(center.X, center.Y + diameter * 0.356), diameter * 0.262, diameter * 0.262);
                dc.Pop();
            }

            // 4. 56-bar rounded waveform envelope
            if (envelope is { Count: > 0 })
            {
                float peak = Math.Max(envelope.Max(), 0.05f);
                double marginX = s * 0.055;
                double slotW = (s - marginX * 2.0) / envelope.Count;
                double barW = slotW * 0.72;
                double centerY = s * 0.702;
                double maxExtraH = s * 0.135 - barW;

                for (int i = 0; i < envelope.Count; i++)
                {
                    double norm = Math.Clamp(envelope[i] / peak, 0.0, 1.0);
                    double barH = barW + maxExtraH * norm;
                    double barX = marginX + slotW * i + (slotW - barW) / 2.0;
                    double barY = centerY - barH / 2.0;
                    dc.DrawRoundedRectangle(waveBrush, null, new Rect(barX, barY, barW, barH), barW / 2.0, barW / 2.0);
                }
            }

            // 5. Caller Title & Timestamp Subtitle
            if (!string.IsNullOrWhiteSpace(title))
            {
                DrawFittedLine(dc, title, 67.5, FontWeights.ExtraBold, titleBrush, 72.0, 880.0, TextAlignment.Center, 861.0);
            }
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                DrawFittedLine(dc, subtitle, 28.5, FontWeights.Normal, subtitleBrush, 72.0, 880.0, TextAlignment.Center, 941.0);
            }
        }

        var rtb = new RenderTargetBitmap(Side, Side, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var outStream = new MemoryStream();
        encoder.Save(outStream);
        return outStream.ToArray();
    }

    private static void DrawFittedLine(
        DrawingContext dc,
        string text,
        double baseFontSize,
        FontWeight weight,
        Brush foreground,
        double x,
        double maxWidth,
        TextAlignment alignment,
        double centerY)
    {
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal);
        var probe = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            baseFontSize,
            foreground,
            1.0);

        double scale = Math.Clamp(maxWidth / Math.Max(probe.WidthIncludingTrailingWhitespace, 1.0), 0.55, 1.0);
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            baseFontSize * scale,
            foreground,
            1.0)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = alignment
        };
        dc.DrawText(ft, new Point(x, centerY - ft.Height / 2.0));
    }
}
