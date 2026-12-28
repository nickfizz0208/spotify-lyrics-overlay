using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using System.Collections.Generic;

// Keep the rendered glyph shapes for the active row. Moving the sweep should
// never relayout the song or dim the translation and neighboring lines.
// A wrapped line has one band per visual row, swept in reading order.
internal sealed class KaraokeMask
{
    internal readonly SyncedLyrics.Line Line;
    private readonly Band[] bands;
    private KaraokeMask readingMask;
    internal bool HasReading { get { return readingMask != null; } }
    private int color = 0xffffff;
    private readonly double end;
    private readonly float[] advances;
    private readonly SyncedLyrics.Word[] parts;
    private const int Feather = 4;
    private bool glow;
    internal int Rows { get { return bands.Length; } }
    internal bool Rapid
    {
        get
        {
            return parts != null && parts.Length >= 4 &&
                parts[parts.Length - 1].Start - parts[0].Start < (parts.Length - 1) * 0.18;
        }
    }
    internal bool Complete
    {
        get
        {
            foreach (var band in bands) if (band.HasInk && band.Edge < band.Last + Feather) return false;
            return readingMask == null || readingMask.Complete;
        }
    }

    private sealed class Band
    {
        internal Rectangle Area;
        internal byte[] Coverage;
        internal int First, Last;
        internal float Edge;
        // Share of the whole sweep that precedes this row, and its own share.
        internal float Start, Span;
        internal bool HasInk { get { return Last > First; } }
    }

    private KaraokeMask(Rectangle[] areas, float[] starts, SyncedLyrics.Line line, double end, float[] advances, SyncedLyrics.Word[] parts)
    {
        this.Line = line;
        this.end = end;
        this.advances = advances;
        this.parts = parts;
        bands = new Band[areas.Length];
        for (int i = 0; i < areas.Length; i++)
        {
            float start = starts[i], stop = i + 1 < starts.Length ? starts[i + 1] : 1;
            bands[i] = new Band { Area = areas[i], Coverage = new byte[areas[i].Width * areas[i].Height],
                Start = start, Span = Math.Max(0.0001f, stop - start) };
        }
    }

    internal static void Attach(Bitmap frame, Rectangle band, SyncedLyrics.Line line, double end,
        Graphics measure, Font font, double position)
    {
        Attach(frame, new[] { band }, null, line, end, measure, font, position);
    }

    // breaks[i] is the text index where visual row i + 1 begins.
    internal static void Attach(Bitmap frame, Rectangle[] areas, int[] breaks, SyncedLyrics.Line line, double end,
        Graphics measure, Font font, double position, bool glow = false)
    {
        if (end <= line.Seconds || (double.IsInfinity(end) && line.Words == null)) return;
        if (double.IsInfinity(end))
        {
            var final = line.Words[line.Words.Length - 1];
            end = final.End > final.Start ? final.End : final.Start + 1;
        }
        float[] starts = RowStarts(line.Text, breaks, areas.Length, measure, font);
        if (starts == null) return;
        var parts = line.Words ?? Estimate(line, end);
        var mask = new KaraokeMask(areas, starts, line, end, MeasureStops(line, end, measure, font, parts), parts);
        mask.glow=glow;
        if (!mask.Capture(frame)) return;
        frame.Tag = mask;
        mask.Advance(frame, position);
    }

    // Reading text has its own wrap widths, but follows the same timed fraction.
    internal void AttachReading(Bitmap frame, Rectangle[] areas, string text, int[] breaks,
        Graphics measure, Font font, double position, int rgb)
    {
        if (areas.Length == 0) return;
        float[] starts = RowStarts(text, breaks, areas.Length, measure, font);
        if (starts == null) return;
        var mapped = ReadingParts(Line.Text, text, parts);
        var stops = MeasureStops(new SyncedLyrics.Line { Text = text }, end, measure, font, mapped);
        var layer = new KaraokeMask(areas, starts, Line, end, stops, mapped) { color = rgb };
        if (!layer.Capture(frame)) return;
        readingMask = layer;
        layer.Sweep(frame, stops == null ? Fraction(position) : layer.Fraction(position));
    }

    // Accept only a complete monotone match; never pair words just by count.
    internal static SyncedLyrics.Word[] ReadingParts(string original, string reading, SyncedLyrics.Word[] timing)
    {
        if (timing == null || timing.Length < 2 || timing.Length > 100 || reading.Length > 1024) return null;
        var result = new List<SyncedLyrics.Word>();
        int start = 0, pos = 0;
        for (int i = 0; i < timing.Length;)
        {
            bool matched = false;
            // A single compound or a contracted kana may span several provider marks.
            int first = i;
            if (original.IndexOf("一輪草", start, StringComparison.Ordinal) == start)
                while (first + 1 < timing.Length && timing[first].Until < start + 3) first++;
            for (int j = first; j < timing.Length && j < i + 5; j++)
            {
                int endIndex = timing[j].Until;
                if (endIndex <= (j == i ? start : timing[j-1].Until) || endIndex > original.Length) return null;
                string token = original.Substring(start, endIndex - start).Trim();
                if (token.Length == 0 || char.IsSurrogate(token[0]) || char.IsSurrogate(token[token.Length-1])) continue;
                if (j > i && token.Length > 12) break;
                string sound = Romanization.TokenReading(token);
                if (string.IsNullOrWhiteSpace(sound)) continue;
                int cursor = pos;
                bool ok = true;
                foreach (char ch in sound)
                {
                    if (char.IsWhiteSpace(ch)) continue;
                    while (cursor < reading.Length && char.IsWhiteSpace(reading[cursor])) cursor++;
                    if (cursor >= reading.Length || char.ToLowerInvariant(reading[cursor++]) != char.ToLowerInvariant(ch))
                    { ok = false; break; }
                }
                if (!ok) continue;
                result.Add(new SyncedLyrics.Word { Start = timing[i].Start, End = timing[j].End, Until = cursor });
                pos = cursor;
                start = endIndex;
                i = j + 1;
                matched = true;
                break;
            }
            if (!matched) return null;
        }
        if (start != original.Length || reading.Substring(pos).Trim().Length != 0) return null;
        var mapped = result.ToArray();
        mapped[mapped.Length - 1].Until = reading.Length;
        return mapped;
    }

    private static StringFormat Typographic()
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        return format;
    }

    // Map each wrapped row to the part of the single-line advance it carries,
    // so word timings measured on the whole line stay valid after the break.
    private static float[] RowStarts(string text, int[] breaks, int rows, Graphics g, Font font)
    {
        var starts = new float[rows];
        if (rows == 1) return starts;
        if (breaks == null || breaks.Length != rows - 1) return null;
        using (var format = Typographic())
        {
            float width = g.MeasureString(text, font, PointF.Empty, format).Width;
            if (width <= 0) return null;
            for (int i = 1; i < rows; i++)
            {
                int at = breaks[i - 1];
                if (at <= 0 || at >= text.Length) return null;
                starts[i] = Math.Min(1, g.MeasureString(text.Substring(0, at), font, PointF.Empty, format).Width / width);
                if (starts[i] < starts[i - 1]) return null;
            }
        }
        return starts;
    }

    // Use typographic advances, not character counts. For example "ill" and
    // "WWW" span very different parts of the same run in a proportional font.
    // Relative syllable/mora weights are used only for the rendered frame.
    // Never serialize estimates or promote them to synchronized source data.
    private static readonly Regex Units = new Regex(
        @"[A-Za-z]+(?:['’][A-Za-z]+)*|[ぁ-ヺ][ゃゅょぁぃぅぇぉャュョァィゥェォ]?|ー|[一-鿿가-힣]|\d+", RegexOptions.Compiled);
    internal static SyncedLyrics.Word[] Estimate(SyncedLyrics.Line line, double end)
    {
        string text = line.Text;
        if (end <= line.Seconds || text.Length > 512 || end - line.Seconds > 10 ||
            !Regex.IsMatch(text, "[A-Za-zぁ-ヺ가-힣]")) return null;
        var units = Units.Matches(text);
        if (units.Count < 2 || units.Count > 80) return null;
        var weights = new List<double>();
        var pauses = new List<double>();
        double total = 0;
        for (int i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            int stop = unit.Index + unit.Length;
            int next = i + 1 < units.Count ? units[i+1].Index : text.Length;
            string gap = text.Substring(stop, next - stop);
            if (Regex.IsMatch(gap, @"[\p{L}\p{N}]")) return null;
            double weight = 1;
            if (Regex.IsMatch(unit.Value, "[A-Za-z]"))
            {
                string word = unit.Value.ToLowerInvariant();
                int vowels = Regex.Matches(word, "[aeiouy]+").Count;
                if (word.Length > 3 && Regex.IsMatch(word, "[^aeiouyl]e$")) vowels--;
                weight = Math.Max(1, vowels) + Math.Min(0.4, word.Length * 0.04);
            }
            else if (Regex.IsMatch(unit.Value, "[一-鿿]")) weight = 1.8;
            if (gap.Contains("〜") || gap.Contains("~")) weight += 1;
            double pause = Regex.IsMatch(gap, "[、。，,.!?！？…;；]") ? 0.45 : 0;
            weights.Add(weight);
            pauses.Add(pause);
            total += weight + pause;
        }
        var result = new SyncedLyrics.Word[units.Count];
        double scale = (end - line.Seconds) / total, start = line.Seconds;
        for (int i = 0; i < units.Count; i++)
        {
            result[i] = new SyncedLyrics.Word { Start = start, End = start + scale * weights[i],
                Until = i + 1 < units.Count ? units[i+1].Index : text.Length };
            start = result[i].End + scale * pauses[i];
        }
        return result;
    }

    private static float[] MeasureStops(SyncedLyrics.Line line, double end, Graphics g, Font font, SyncedLyrics.Word[] parts)
    {
        if (parts == null || parts.Length == 0 || parts[parts.Length - 1].Start >= end) return null;
        var stops = new float[parts.Length];
        using (var format = Typographic())
        {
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
        // Find the last word starting strictly before the playhead, even
        // after a backward seek. Preserve the exact boundary of held words.
        int lo = 0, hi = advances.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (parts[mid].Start < position) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return 0;
        int i = lo - 1;
        var part = parts[i];
        double left = i == 0 ? 0 : advances[i - 1];
        double limit = lo == advances.Length ? end : parts[lo].Start;
        double stop = part.End > part.Start ? Math.Min(part.End, limit) : limit;
        return position >= stop ? advances[i] :
            left + (advances[i] - left) * (position - part.Start) / (stop - part.Start);
    }

    private unsafe bool Capture(Bitmap frame)
    {
        bool any = false;
        foreach (var band in bands)
        {
            band.First = band.Area.Width;
            band.Last = 0;
            var bits = frame.LockBits(band.Area, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = 0; y < band.Area.Height; y++)
                {
                    byte* src = (byte*)bits.Scan0 + y * bits.Stride;
                    for (int x = 0; x < band.Area.Width; x++)
                    {
                        byte alpha = src[4 * x + 3];
                        band.Coverage[y * band.Area.Width + x] = alpha;
                        if (alpha == 0) continue;
                        band.First = Math.Min(x, band.First);
                        band.Last = Math.Max(x + 1, band.Last);
                    }
                }
            }
            finally { frame.UnlockBits(bits); }
            band.Edge = band.Last + Feather;
            any |= band.HasInk;
        }
        return any;
    }

    internal bool Advance(Bitmap frame, double position)
    {
        double progress = Fraction(position);
        bool updated = Sweep(frame, progress);
        if (readingMask != null) updated |= readingMask.Sweep(frame, readingMask.advances == null ? progress : readingMask.Fraction(position));
        return updated;
    }

    private bool Sweep(Bitmap frame, double progress)
    {
        bool changed = false;
        foreach (var band in bands)
            if (band.HasInk) changed |= Advance(frame, band, (progress - band.Start) / band.Span);
        return changed;
    }

    private unsafe bool Advance(Bitmap frame, Band band, double progress)
    {
        int first = band.First, last = band.Last;
        float next = progress <= 0 ? first - Feather : progress >= 1 ? last + Feather :
            first + (float)Math.Round(progress * (last - first) * 2) / 2;
        if (band.Edge == next) return false;
        // Rebuild only the changed columns, from the original coverage even
        // when seeking backwards. White premultiplied pixels have B=G=R=A.
        int left = Math.Max(first, (int)Math.Min(band.Edge, next) - Feather);
        int right = Math.Min(last, (int)Math.Ceiling(Math.Max(band.Edge, next)) + Feather);
        int width = band.Area.Width;
        if (right <= left) { band.Edge = next; return false; }
        var strip = new Rectangle(band.Area.X + left, band.Area.Y, right - left, band.Area.Height);
        var bits = frame.LockBits(strip, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            for (int x = left; x < right; x++)
            {
                float mix = Math.Max(0, Math.Min(1, (next - x - 0.5f + Feather) / (2 * Feather)));
                mix = mix * mix * (3 - 2 * mix);
                int alpha = 145 + (int)Math.Round(110 * mix);
                for (int y = 0; y < band.Area.Height; y++)
                {
                    int value = band.Coverage[y * width + x];
                    if (glow && value < 255 && x > 0 && x+1 < width && y > 0 && y+1 < band.Area.Height)
                    {
                        int p=y*width+x;
                        int around=band.Coverage[p-1]+band.Coverage[p+1]+band.Coverage[p-width]+band.Coverage[p+width];
                        value+= (int)((255-value)*around/4080.0 * (4*mix*(1-mix)));
                    }
                    if (value == 0 && !glow) continue;
                    uint* dst = (uint*)((byte*)bits.Scan0 + y * bits.Stride);
                    uint pixel = (uint)((alpha * value + 127) / 255) * 0x01010101u;
                    dst[x - left] = color == 0xffffff ? pixel : LyricsFrame.Tint(pixel, color);
                }
            }
        }
        finally { frame.UnlockBits(bits); }
        band.Edge = next;
        return true;
    }
}
