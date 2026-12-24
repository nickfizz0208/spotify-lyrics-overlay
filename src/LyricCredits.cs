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

    // "Keyboards : Steve Mac", "Mixing Assistant：..." and other short role labels.
    // Too broad alone, so it only counts inside a run that is clearly credits.
    private static readonly Regex RoleLabel = new Regex(@"^\s*\p{L}[\p{L}\p{M}'’&./ -]{0,28}[:：]\s*\S",
        RegexOptions.CultureInvariant);

    // Production notes, copyright and source notices: "Recorded at ...",
    // "QQ音乐享有本翻译作品的著作权", "未经许可不得翻唱", web addresses.
    private static readonly Regex NoticeLine = new Regex(
        @"^\s*[\(（]?\s*(?:(?:recorded|mastered|mixed|produced|engineered|written|arranged|programmed|performed|composed|" +
        @"published|distributed|licensed|remastered|edited)\s+(?:at|by|in|under|for|with)\b|courtesy\s+of\b|" +
        @"℗|©|\([cp]\)\s|all\s+rights\s+reserved|lyrics?\s+(?:provided|powered|licensed|synced)\s+by|lrc\s+(?:by|made)|" +
        @"(?:translat(?:ed|ion))\s+by)|" +
        @"著作权|著作權|版权所有|版權所有|享有本翻译作品|享有本翻譯作品|未经.{0,16}许可|未經.{0,16}許可|不得翻唱|翻录或使用|" +
        @"翻錄或使用|文曲大模型|歌词贡献者|歌詞貢獻者|纯音乐[，,]?\s*请|純音樂[，,]?\s*請|请您欣赏|請您欣賞|https?://|www\.",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsCreditLine(string text)
    {
        return CreditLabel.IsMatch(text) || NoticeLine.IsMatch(text);
    }

    // Song-structure tags copied from annotation sites: "[Chorus: Roy Blair]",
    // "[Verse 1]", "(Bridge)", "【副歌】". A whole-line tag is never sung.
    private static readonly Regex SectionTag = new Regex(
        @"^\s*[\[【(（]\s*(?:verse|chorus|pre-?chorus|post-?chorus|hook|bridge|intro|outro|refrain|interlude|" +
        @"instrumental|break(?:down)?|drop|spoken|rap|ad-?libs?|part|主歌|副歌|間奏|间奏|前奏|尾奏|橋段|桥段|導歌|导歌|" +
        @"說唱|说唱|合唱|獨白|独白)(?![a-z])[^\]】)）]*[\]】)）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsSectionTag(string text)
    {
        return SectionTag.IsMatch(text);
    }

    // Lines such as "♫" or "* * *" carry no words; treat them as timed gaps.
    private static bool HasWords(string text)
    {
        foreach (char c in text) if (char.IsLetterOrDigit(c)) return true;
        return false;
    }

    // A "Title - Artist" (or "Artist - Title") header naming the current song.
    private static bool IsTitleHeader(string text, Track track)
    {
        if (track == null) return false;
        string line = Compact(text), title = Compact(track.Title), artist = Compact(track.Artist);
        if (title.Length == 0 || line.Length == 0) return false;
        // Extra text after the names, such as "aespa (에스파)", still marks a header.
        // A line that only repeats the title may be sung, so the artist must be there too.
        return artist.Length > 0 && (line.StartsWith(title + artist, StringComparison.Ordinal) ||
            line.StartsWith(artist + title, StringComparison.Ordinal));
    }

    // A header directly followed by credits, however it is spelled: any
    // "Something - Someone" line, or simply the first line of the song, since a
    // sung line is never followed straight away by the credits.
    private static bool IsHeaderBeforeCredits(List<Line> lines, int i)
    {
        bool first = true;
        for (int j = 0; j < i; j++)
            if (lines[j].Text.Trim().Length > 0) { first = false; break; }
        if (!first && lines[i].Text.IndexOf(" - ", StringComparison.Ordinal) < 0) return false;
        for (int j = i + 1; j < lines.Count; j++)
            if (lines[j].Text.Trim().Length > 0) return IsCreditLine(lines[j].Text);
        return false;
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
        foreach (var line in lines)
        {
            if (line.Text.Trim().Length > 0 && !HasWords(line.Text))
            {
                line.Text = "";
                line.Words = null;
                line.Chinese = null;
            }
            // A copyright notice from the translation file must not appear as a translation.
            if (line.Chinese != null && NoticeLine.IsMatch(line.Chinese)) line.Chinese = null;
        }
        var drop = new bool[lines.Count];
        // Dropped rather than blanked, so the previous line stays until the next one.
        for (int i = 0; i < lines.Count; i++) if (IsSectionTag(lines[i].Text)) drop[i] = true;
        Func<int, bool> credit = i => IsCreditLine(lines[i].Text) || IsTitleHeader(lines[i].Text, track) ||
            IsHeaderBeforeCredits(lines, i);
        for (int pass = 0; pass < 2; pass++)
        {
            bool fromEnd = pass == 1;
            var run = new List<int>();
            bool certain = false;
            int roles = 0;
            for (int k = 0; k < lines.Count; k++)
            {
                int i = fromEnd ? lines.Count - 1 - k : k;
                if (lines[i].Text.Trim().Length == 0) continue;
                bool known = credit(i) || (IsCreditContinuation(lines[i].Text) &&
                    (NeighbourIsCredit(lines, i, -1, credit) || NeighbourIsCredit(lines, i, 1, credit)));
                bool role = !known && RoleLabel.IsMatch(lines[i].Text);
                if (!known && !role) break;
                run.Add(i);
                if (known) certain = true;
                else roles++;
            }
            // A lone "Word: text" at an end may be sung; two role lines or a known
            // credit next to it make the whole run credits.
            if (certain || roles >= 2)
                foreach (int i in run) drop[i] = true;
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
