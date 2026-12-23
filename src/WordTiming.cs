using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

internal sealed partial class SyncedLyrics
{
    // Absolute media time and exclusive end in the displayed (UTF-16) string.
    // The last enhanced LRC word may have no explicit ending.
    internal sealed class Word
    {
        internal double Start, End;
        internal int Until;
    }

    private static double TagTime(Match tag)
    {
        double seconds = double.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture) * 60 +
            double.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture);
        if (tag.Groups[3].Success) seconds += double.Parse("0." + tag.Groups[3].Value, CultureInfo.InvariantCulture);
        return seconds;
    }

    private static Word[] EnhancedWords(string raw, double cue, string text)
    {
        if (text.Length == 0 || text.Length > 1024 || raw.Length > 8192 || raw.IndexOf('<') < 0) return null;
        var markers = WordTag.Matches(raw);
        if (markers.Count == 0 || markers.Count > 256) return null;
        int leading = WordTag.Replace(raw, "").TakeWhile(char.IsWhiteSpace).Count();
        var result = new List<Word>();
        int previous = 0, endIndex = -leading;
        double time = cue;
        for (int i = 0; i <= markers.Count; i++)
        {
            Match marker = i < markers.Count ? markers[i] : null;
            int end = marker == null ? raw.Length : marker.Index;
            double next = marker == null ? 0 : TagTime(marker);
            if (marker != null && next < time) return null;
            endIndex = Math.Min(text.Length, endIndex + end - previous);
            int first = result.Count == 0 ? 0 : result.Last().Until;
            if (endIndex > first)
            {
                if (marker != null && next == time) return null;
                result.Add(new Word { Start = time - cue, End = marker == null ? 0 : next - cue, Until = endIndex });
            }
            if (marker == null) break;
            previous = marker.Index + marker.Length;
            time = next;
        }
        return result.Count == 0 || result.Last().Until != text.Length ? null : result.ToArray();
    }

    private static Word[] ShiftWords(Word[] relative, double origin)
    {
        if (relative == null) return null;
        return relative.Select(w => new Word { Until = w.Until, Start = Math.Max(0, w.Start + origin),
            End = w.End == 0 ? 0 : Math.Max(0, w.End + origin) }).ToArray();
    }

    private static readonly Regex YrcLine = new Regex(@"^\[([0-9]{1,9}),[0-9]{1,9}\]");
    private static readonly Regex YrcPart = new Regex(@"\(([0-9]{1,9}),([0-9]{1,7}),[0-9]{1,5}\)");

    // Timed text is optional. Keep the chosen provider's line boundaries,
    // punctuation and translations even when a different spelling is returned.
    internal static void AttachYrc(List<Line> lines, string timed)
    {
        foreach (string entry in timed.Split('\n'))
        {
            if (entry.Length > 8192) continue;
            Match head = YrcLine.Match(entry);
            if (!head.Success) continue;
            var tags = YrcPart.Matches(entry);
            if (tags.Count < 2 || tags.Count > 256 || tags[0].Index != head.Length) continue;
            double cue = int.Parse(head.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
            var words = new List<Word>();
            var content = new StringBuilder();
            bool valid = true;
            for (int i = 0; i < tags.Count; i++)
            {
                Match tag = tags[i];
                double start = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
                double length = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture) / 1000.0;
                if (length <= 0 || length > 60 || start < cue - 0.1 ||
                    (i > 0 && start <= words.Last().Start)) { valid = false; break; }
                int begin = tag.Index + tag.Length;
                int end = i + 1 < tags.Count ? tags[i + 1].Index : entry.Length;
                if (end == begin) { valid = false; break; }
                content.Append(entry, begin, end - begin);
                words.Add(new Word { Until = content.Length, Start = start, End = start + length });
            }
            if (valid) AttachMatchedWords(lines, cue, content.ToString(), words.ToArray());
        }
    }

    // Use text elements so surrogate pairs, spaces and punctuation do not move
    // the highlight into the wrong syllable when the two providers differ.
    private static int[] LetterPositions(string text)
    {
        var offsets = new List<int>();
        var parts = StringInfo.GetTextElementEnumerator(text);
        while (parts.MoveNext())
        {
            string part = parts.GetTextElement();
            for (int k = Compact(part).Length; k > 0; k--) offsets.Add(parts.ElementIndex + part.Length);
        }
        return offsets.ToArray();
    }

    private static void AttachMatchedWords(List<Line> lines, double seconds, string source, Word[] words)
    {
        if (source.Length > 1024 || words == null) return;
        int i = FindLine(lines, seconds);
        if (i + 1 < lines.Count && (i < 0 || lines[i + 1].Seconds - seconds < seconds - lines[i].Seconds)) i++;
        if (i < 0 || Math.Abs(lines[i].Seconds - seconds) > 0.75) return;
        Line row = lines[i];
        if (row.Words != null || row.Text.Length == 0 || row.Text.Length > 1024 ||
            (i + 1 < lines.Count && words.Last().Start >= lines[i + 1].Seconds) ||
            Compact(source) != Compact(row.Text)) return;

        var from = LetterPositions(source);
        var to = LetterPositions(row.Text);
        if (from.Length == 0 || from.Length != to.Length) return;
        var mapped = new List<Word>();
        int seen = 0;
        foreach (Word word in words)
        {
            int before = seen;
            while (seen < from.Length && from[seen] <= word.Until) seen++;
            if (seen == before) continue;
            mapped.Add(new Word { Until = to[seen - 1], Start = word.Start, End = word.End });
        }
        if (seen != to.Length || mapped.Count < 2) return;
        mapped.Last().Until = row.Text.Length;
        row.Words = mapped.ToArray();
    }

    internal static void MatchTiming(List<Line> lines, List<Line> timed)
    {
        if (lines == null || timed == null || lines == timed) return;
        foreach (Line line in timed)
            if (line.Words != null) AttachMatchedWords(lines, line.Seconds, line.Text, line.Words);
    }

    private static List<Line> OptionalWords(Track track, System.Threading.CancellationToken token)
    {
        try { return FromSource(NetEase, track, token); }
        catch (System.IO.IOException) { return null; }
    }

    internal Word[] CurrentWords
    {
        get { return index < 0 || Lines == null ? null : Lines[index].Words; }
    }
}
