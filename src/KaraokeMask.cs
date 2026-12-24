using System;
using System.Drawing;
using System.Drawing.Imaging;

// Keep the rendered glyph shapes for the active row. Moving the sweep should
// never relayout the song or dim the translation and neighboring lines.
internal sealed class KaraokeMask
{
    internal readonly SyncedLyrics.Line Line;
    private readonly Rectangle band;
    private readonly byte[] coverage;
    private readonly double end;
    private readonly float[] advances;
    private int first, last;
    private const int Feather = 4;
    private float edge;
    internal bool Complete { get { return edge >= last + Feather; } }

    private KaraokeMask(Rectangle band, SyncedLyrics.Line line, double end, float[] advances)
    {
        this.band = band;
        this.Line = line;
        this.end = end;
        this.advances = advances;
        coverage = new byte[band.Width * band.Height];
    }

    internal static void Attach(Bitmap frame, Rectangle band, SyncedLyrics.Line line, double end,
        Graphics measure, Font font, double position)
    {
        if (end <= line.Seconds || (double.IsInfinity(end) && line.Words == null)) return;
        if (double.IsInfinity(end))
        {
            var final = line.Words[line.Words.Length - 1];
            end = final.End > final.Start ? final.End : final.Start + 1;
        }
        var mask = new KaraokeMask(band, line, end, MeasureStops(line, end, measure, font));
        mask.Capture(frame);
        if (mask.last <= mask.first) return;
        frame.Tag = mask;
        mask.Advance(frame, position);
    }

    // Use typographic advances, not character counts. For example "ill" and
    // "WWW" span very different parts of the same run in a proportional font.
    private static float[] MeasureStops(SyncedLyrics.Line line, double end, Graphics g, Font font)
    {
        var parts = line.Words;
        if (parts == null || parts.Length == 0 || parts[parts.Length - 1].Start >= end) return null;
        var stops = new float[parts.Length];
        using (var format = StringFormat.GenericTypographic)
        {
            format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            float width = g.MeasureString(line.Text, font, PointF.Empty, format).Width;
            if (width <= 0) return null;
            for (int i = 0; i + 1 < parts.Length; i++)
            {
                int length = parts[i].Until;
                if (length <= 0 || length >= line.Text.Length || char.IsHighSurrogate(line.Text[length - 1]))
                    return null;
                float x = g.MeasureString(line.Text.Substring(0, length), font, PointF.Empty, format).Width;
                stops[i] = Math.Min(1, x / width);
                if (i > 0 && stops[i] < stops[i - 1]) return null;
            }
            stops[parts.Length - 1] = 1;
        }
        return stops;
    }

    internal double Fraction(double position)
    {
        if (position >= end) return 1;
        if (advances == null) return Math.Max(0, (position - Line.Seconds) / (end - Line.Seconds));
        double left = 0;
        for (int i = 0; i < advances.Length; i++)
        {
            var part = Line.Words[i];
            if (position <= part.Start) return left;
            double limit = i + 1 == advances.Length ? end : Line.Words[i + 1].Start;
            double stop = part.End > part.Start ? Math.Min(part.End, limit) : limit;
            if (position < stop) return left + (advances[i] - left) * (position - part.Start) / (stop - part.Start);
            left = advances[i];
        }
        return 1;
    }

    private unsafe void Capture(Bitmap frame)
    {
        first = band.Width;
        last = 0;
        var bits = frame.LockBits(band, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < band.Height; y++)
            {
                byte* src = (byte*)bits.Scan0 + y * bits.Stride;
                for (int x = 0; x < band.Width; x++)
                {
                    byte alpha = src[4 * x + 3];
                    coverage[y * band.Width + x] = alpha;
                    if (alpha == 0) continue;
                    first = Math.Min(x, first);
                    last = Math.Max(x + 1, last);
                }
            }
        }
        finally { frame.UnlockBits(bits); }
        edge = last + Feather;
    }

    internal unsafe bool Advance(Bitmap frame, double position)
    {
        double progress = Fraction(position);
        float next = progress <= 0 ? first - Feather : progress >= 1 ? last + Feather :
            first + (float)Math.Round(progress * (last - first) * 2) / 2;
        if (edge == next) return false;
        // Rebuild only the changed columns, from the original coverage even
        // when seeking backwards. White premultiplied pixels have B=G=R=A.
        int left = Math.Max(first, (int)Math.Min(edge, next) - Feather);
        int right = Math.Min(last, (int)Math.Ceiling(Math.Max(edge, next)) + Feather);
        var bits = frame.LockBits(band, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            for (int x = left; x < right; x++)
            {
                float mix = Math.Max(0, Math.Min(1, (next - x - 0.5f + Feather) / (2 * Feather)));
                int alpha = 145 + (int)Math.Round(110 * mix);
                for (int y = 0; y < band.Height; y++)
                {
                    int value = coverage[y * band.Width + x];
                    if (value == 0) continue;
                    uint* dst = (uint*)((byte*)bits.Scan0 + y * bits.Stride);
                    dst[x] = (uint)((alpha * value + 127) / 255) * 0x01010101u;
                }
            }
        }
        finally { frame.UnlockBits(bits); }
        edge = next;
        return true;
    }
}
