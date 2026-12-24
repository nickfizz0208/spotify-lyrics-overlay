using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// Online lyrics often open or close with credits such as "Composed by : ..."
// or a "Title - Artist" header. They are not sung, so drop them from the ends.
internal sealed partial class SyncedLyrics
{
    private static readonly Regex CreditLabel = new Regex(
        @"^\s*[\(（\[]?\s*(?:作词|作詞|作曲|编曲|編曲|词|詞|曲|翻译|翻譯|原唱|演唱|歌手|制作人|製作人|制作|製作|" +
        @"监制|監製|混音|混音师|混音師|母带|母帶|录音|錄音|和声|和聲|吉他|贝斯|貝斯|鼓|键盘|鍵盤|弦乐|弦樂|" +
        @"出品|发行|發行|企划|企劃|统筹|統籌|OP|SP|ISRC|작사|작곡|편곡|프로듀서|" +
        @"lyrics?(?:\s+by)?|lyricist|composed\s+by|composers?|composition|arranged\s+by|arrangers?|arrangement|" +
        @"produced\s+by|producers?|written\s+by|writers?|music\s+by|words\s+by|mixed\s+by|mix(?:ing)?\s+engineer|" +
        @"mastered\s+by|mastering(?:\s+engineer)?|recorded\s+by|recording(?:\s+engineer)?|engineered\s+by|" +
        @"vocal\s+direct(?:ed\s+by|or)|background\s+vocals?|publishers?|label)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsCreditLine(string text)
    {
        return CreditLabel.IsMatch(text);
    }

    // A "Title - Artist" (or "Artist - Title") header naming the current song.
    private static bool IsTitleHeader(string text, Track track)
    {
        if (track == null) return false;
        string line = Compact(text), title = Compact(track.Title), artist = Compact(track.Artist);
        if (title.Length == 0 || line.Length == 0) return false;
        return line == title || line == title + artist || line == artist + title;
    }

    // A parenthesised list of names that continues the credits, e.g. "(A/B/C)".
    private static bool IsCreditContinuation(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length > 2 && (trimmed[0] == '(' || trimmed[0] == '（') &&
            (trimmed.EndsWith(")") || trimmed.EndsWith("）")) &&
            (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('、') >= 0);
    }

    // Remove credit lines only from the leading and trailing runs, so a sung line
    // in the middle of a song is never dropped. Blank timing markers are kept.
    internal static List<Line> StripCredits(List<Line> lines, Track track)
    {
        if (lines == null || lines.Count == 0) return lines;
        var drop = new bool[lines.Count];
        Func<int, bool> credit = i => IsCreditLine(lines[i].Text) || IsTitleHeader(lines[i].Text, track);
        for (int pass = 0; pass < 2; pass++)
        {
            bool fromEnd = pass == 1;
            for (int k = 0; k < lines.Count; k++)
            {
                int i = fromEnd ? lines.Count - 1 - k : k;
                if (lines[i].Text.Trim().Length == 0) continue;
                if (credit(i) || (IsCreditContinuation(lines[i].Text) &&
                    (NeighbourIsCredit(lines, i, -1, credit) || NeighbourIsCredit(lines, i, 1, credit))))
                {
                    drop[i] = true;
                    continue;
                }
                break;
            }
        }
        if (!drop.Any(x => x)) return lines;
        var kept = lines.Where((line, i) => !drop[i]).ToList();
        return kept.Any(x => x.Text.Trim().Length > 0) ? kept : lines;
    }

    private static bool NeighbourIsCredit(List<Line> lines, int i, int step, Func<int, bool> credit)
    {
        for (int j = i + step; j >= 0 && j < lines.Count; j += step)
            if (lines[j].Text.Trim().Length > 0) return credit(j);
        return false;
    }
}
