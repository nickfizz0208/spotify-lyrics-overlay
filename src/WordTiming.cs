using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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
            if (tags.Count < 1 || tags.Count > 256 || tags[0].Index != head.Length) continue;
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

    // Kugou KRC: "krc1", then zlib data XOR-ed with a fixed public key. Each line is
    // "[start,length]<offset,length,0>word..." with offsets relative to the line.
    internal static readonly byte[] KrcKey = { 64, 71, 97, 119, 94, 50, 116, 71, 81, 54, 49, 45, 206, 210, 110, 105 };
    private static readonly Regex KrcPart = new Regex(@"<([0-9]{1,9}),([0-9]{1,7}),[0-9]{1,5}>");

    internal static string DecodeKrc(byte[] data)
    {
        if (data == null || data.Length <= 6 || data[0] != 'k' || data[1] != 'r' || data[2] != 'c' || data[3] != '1')
            return null;
        var body = new byte[data.Length - 4];
        for (int i = 0; i < body.Length; i++) body[i] = (byte)(data[i + 4] ^ KrcKey[i % KrcKey.Length]);
        try
        {
            // Skip the two-byte zlib header and bound the inflated size.
            using (var input = new MemoryStream(body, 2, body.Length - 2))
            using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int read;
                while ((read = inflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > 2 * 1024 * 1024) return null;
                    output.Write(buffer, 0, read);
                }
                string text = Encoding.UTF8.GetString(output.ToArray()).TrimStart('\ufeff');
                return text.Length == 0 ? null : text;
            }
        }
        catch (InvalidDataException) { return null; }
    }

    internal static void AttachKrc(List<Line> lines, string krc)
    {
        if (lines == null || string.IsNullOrEmpty(krc)) return;
        foreach (string raw in krc.Split('\n'))
        {
            string entry = raw.TrimEnd('\r');
            if (entry.Length > 8192) continue;
            Match head = YrcLine.Match(entry);
            if (!head.Success) continue;
            var tags = KrcPart.Matches(entry);
            if (tags.Count < 1 || tags.Count > 256 || tags[0].Index != head.Length) continue;
            double cue = int.Parse(head.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
            var words = new List<Word>();
            var content = new StringBuilder();
            bool valid = true;
            for (int i = 0; i < tags.Count; i++)
            {
                Match tag = tags[i];
                double start = cue + int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
                double length = int.Parse(tag.Groups[2].Value, CultureInfo.InvariantCulture) / 1000.0;
                if (length < 0 || length > 60 || (i > 0 && start < words.Last().Start)) { valid = false; break; }
                int begin = tag.Index + tag.Length;
                int end = i + 1 < tags.Count ? tags[i + 1].Index : entry.Length;
                if (end == begin) continue;
                content.Append(entry, begin, end - begin);
                words.Add(new Word { Until = content.Length, Start = start, End = start + Math.Max(length, 0.01) });
            }
            if (valid && words.Count >= 1) AttachMatchedWords(lines, cue, content.ToString(), words.ToArray());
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
        if (seen != to.Length || mapped.Count < 1) return;
        mapped.Last().Until = row.Text.Length;
        row.Words = mapped.ToArray();
    }

    // Only augment identical cues. Never wait for a slower catalog for extras.
    internal static void FillExtras(List<Line> rows, List<Line> source, bool translations = true)
    {
        if (rows == null || source == null || rows == source) return;
        foreach (var row in rows)
        {
            if (row.Text.Length == 0 || ((!translations || row.Chinese != null) && row.Reading != null && !row.ReadingChecked)) continue;
            int i = PairedCue(row, rows, source);
            if (i < 0) continue;
            var other = source[i];
            if (other.Chinese == null && other.Reading == null) continue;
            string key = Compact(row.Text);
            if (key.Length == 0 || key != Compact(other.Text)) continue;
            if (translations && row.Chinese == null) row.Chinese = CleanExtra(other.Chinese);
            if ((row.Reading == null || row.ReadingChecked) && other.Reading != null && !other.ReadingChecked)
            {
                row.ReadingEnds = null;
                row.Reading = CleanExtra(other.Reading);
                row.ReadingChecked = false;
            }
        }
    }

    internal static void MatchTiming(List<Line> lines, List<Line> timed)
    {
        if (lines == null || timed == null || lines == timed) return;
        foreach (Line line in timed)
            if (line.Words != null) AttachMatchedWords(lines, line.Seconds, line.Text, line.Words);
        // Providers split phrases differently: "Baby" + "Got me looking so crazy" in
        // one source is "Baby got me looking so crazy" in another. Match the joined
        // text exactly before moving any word between rows.
        for (int t = 0; t < timed.Count; t++)
        {
            Line one = timed[t];
            if (one.Words == null) continue;
            int i = Nearest(lines, one.Seconds);
            if (i < 0) continue;
            if (i + 1 < lines.Count) SplitWords(one, lines[i], lines[i + 1]);
            if (t + 1 < timed.Count && timed[t + 1].Words != null) JoinWords(one, timed[t + 1], lines[i]);
        }
    }

    internal static double TimedShare(List<Line> rows)
    {
        if (rows == null) return 0;
        int sung = rows.Count(r => r.Text.Trim().Length > 0);
        return sung == 0 ? 0 : (double)rows.Count(r => r.Text.Trim().Length > 0 && r.Words != null) / sung;
    }

    // Automatic mode only. When the chosen lyrics still lack most word timing but
    // another provider returned the same recording almost fully timed, show that
    // version. The provider search already matched title, artist and length, and
    // the two must also cover the same span. Translations move over by timestamp.
    internal static List<Line> PreferTimed(List<Line> chosen, List<Line> timed, bool translations = true)
    {
        if (chosen == null || timed == null || chosen == timed) return chosen;
        if (TimedShare(chosen) >= 0.8 || TimedShare(timed) < 0.9) return chosen;
        var a = chosen.Where(r => r.Text.Trim().Length > 0).ToList();
        var b = timed.Where(r => r.Text.Trim().Length > 0).ToList();
        if (a.Count == 0 || b.Count < a.Count * 0.6 || b.Count > a.Count * 1.8) return chosen;
        // Same recording: most chosen lines start within a second of a timed line.
        int aligned = a.Count(x => b.Any(y => Math.Abs(y.Seconds - x.Seconds) <= 1.0));
        if (aligned < a.Count * 0.7) return chosen;
        // Similar timestamps alone do not establish that two texts match.
        // Allow a romanized track to be replaced by its native script.
        bool nativeScript = !a.Any(x => ContainsKana(x.Text) || ContainsHan(x.Text) || Regex.IsMatch(x.Text, "[가-힣]")) &&
            b.Any(x => ContainsKana(x.Text) || Regex.IsMatch(x.Text, "[가-힣]")) &&
            (ReadingOnly(a) || MatchesSideField(a, b, a[0].RecordingLength) ||
             b.Take(12).Where(x => Regex.IsMatch(x.Text, "[가-힣]")).Count(x => {
                 int i = PairedCue(x, b, a);
                 return i >= 0 && Compact(Romanization.ConvertLine(x.Text, false)) == Compact(a[i].Text);
             }) >= 2);
        if (!nativeScript)
        {
            var keys = new HashSet<string>(b.Select(x => Compact(x.Text)).Where(x => x.Length != 0));
            if (a.Count(x => keys.Contains(Compact(x.Text))) < a.Count * 0.5) return chosen;
        }
        FillExtras(timed, chosen, translations);
        if (!translations || !nativeScript) return timed;
        foreach (var row in timed)
        {
            if (row.Chinese != null || row.Text.Trim().Length == 0) continue;
            int match = PairedCue(row, b, a);
            if (match >= 0) row.Chinese = CleanExtra(a[match].Chinese);
        }
        return timed;
    }

    // The row whose timestamp is closest to seconds, within the matching tolerance.
    private static int Nearest(List<Line> lines, double seconds)
    {
        int best = -1;
        for (int i = 0; i < lines.Count; i++)
            if (Math.Abs(lines[i].Seconds - seconds) <= 0.75 &&
                (best < 0 || Math.Abs(lines[i].Seconds - seconds) < Math.Abs(lines[best].Seconds - seconds))) best = i;
        return best;
    }

    // Letters of each timed word, in order, as (start, end) per letter.
    private static List<Word> LetterTimes(Line source)
    {
        var positions = LetterPositions(source.Text);
        var result = new List<Word>();
        int seen = 0;
        foreach (Word word in source.Words)
            for (; seen < positions.Length && positions[seen] <= word.Until; seen++)
                result.Add(new Word { Start = word.Start, End = word.End });
        return result.Count == positions.Length ? result : null;
    }

    // Rebuild words for a row from per-letter times, merging letters of one source word.
    private static Word[] WordsFor(Line row, List<Word> letters, int from)
    {
        var positions = LetterPositions(row.Text);
        if (positions.Length == 0 || from + positions.Length > letters.Count) return null;
        var words = new List<Word>();
        for (int k = 0; k < positions.Length; k++)
        {
            Word letter = letters[from + k];
            if (words.Count > 0 && words.Last().Start == letter.Start) words.Last().Until = positions[k];
            else words.Add(new Word { Start = letter.Start, End = letter.End, Until = positions[k] });
        }
        words.Last().Until = row.Text.Length;
        return words.ToArray();
    }

    private static void SplitWords(Line source, Line first, Line second)
    {
        if (first.Words != null || second.Words != null || first.Text.Length == 0 || second.Text.Length == 0 ||
            Compact(first.Text + second.Text) != Compact(source.Text)) return;
        var letters = LetterTimes(source);
        if (letters == null) return;
        int split = LetterPositions(first.Text).Length;
        if (LetterPositions(second.Text).Length != letters.Count - split) return;
        var head = WordsFor(first, letters, 0);
        var tail = WordsFor(second, letters, split);
        // The second row must not start before its own timestamp is reached.
        if (head == null || tail == null || tail[0].Start < second.Seconds - 0.75) return;
        first.Words = head;
        second.Words = tail;
    }

    private static void JoinWords(Line first, Line second, Line row)
    {
        if (row.Words != null || row.Text.Length == 0 || Compact(first.Text + second.Text) != Compact(row.Text)) return;
        var a = LetterTimes(first);
        var b = LetterTimes(second);
        if (a == null || b == null) return;
        a.AddRange(b);
        if (LetterPositions(row.Text).Length != a.Count) return;
        row.Words = WordsFor(row, a, 0);
    }

    // Automatic mode only: borrow word timing for lyrics that have none. NetEase
    // first unless the lookup already visited it, then Kugou's KRC. Text and time
    // must match before any word is attached.
    private static List<Line> OptionalWords(CatalogBatch batch, System.Threading.CancellationToken token, bool skipNetEase)
    {
        List<Line> netease = null, kugou = null;
        if (!skipNetEase)
        {
            try { netease = batch.Read(NetEase, token); }
            catch (IOException) { }
            if (TimedShare(netease) >= 0.9) return netease;
        }
        try { kugou = batch.Read(Kugou, token); }
        catch (IOException) { }
        // Keep the more completely timed version of the two.
        return TimedShare(kugou) > TimedShare(netease) ? kugou : netease ?? kugou;
    }

    internal Word[] CurrentWords
    {
        get { return index < 0 || Lines == null ? null : Lines[index].Words; }
    }
}
