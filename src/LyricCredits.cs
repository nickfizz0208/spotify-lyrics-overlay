using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// Online lyrics often open or close with credits such as "Composed by : ..."
// or a "Title - Artist" header. They are not sung, so drop them from the ends.
internal sealed partial class SyncedLyrics
{
    private static readonly Regex CreditLabel = new Regex(
        @"^\s*[\(（\[]?\s*(?:(?:作?[词詞]|作?曲|[編编]曲|[製制]作人?|混音|母[帶带]|[錄录]音|和[聲声])\s*[/|·-]?\s*" +
        @"(?:lyrics?|words|lyricist|music|compose[dr]?|composers?|composition|arrange[dr]?|arrangement|produced?|producer|mixing|mastering|recording|backing vocals?)(?:\s+by)?|" +
        @"作词|作詞|作曲|编曲|編曲|词|詞|曲|翻译|翻譯|原唱|演唱|歌手|制作人|製作人|制作|製作|" +
        @"监制|監製|混音|混音师|混音師|母带|母帶|录音|錄音|和声|和聲|吉他|贝斯|貝斯|鼓|键盘|鍵盤|弦乐|弦樂|" +
        @"出品|发行|發行|企划|企劃|统筹|統籌|OP|SP|ISRC|작사|작곡|편곡|프로듀서|" +
        @"lyrics?(?:\s+by)?|lyricist|composed\s+by|composers?|composition|arranged\s+by|arrangers?|arrangement|" +
        @"produced\s+by|producers?|written\s+by|writers?|music\s+by|words\s+by|mixed\s+by|mix(?:ing)?\s+engineer|" +
        @"mastered\s+by|mastering(?:\s+engineer)?|recorded\s+by|recording(?:\s+engineer)?|engineered\s+by|" +
        @"vocal\s+direct(?:ed\s+by|or)|background\s+vocals?|publishers?|label)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "Keyboards : Steve Mac", "Mixing Assistant：..." and other short role labels.
    // Too broad alone, so it only counts inside a run that is clearly credits.
    private static readonly Regex RoleLabel = new Regex(@"^\s*\p{L}[\p{L}\p{M}'’&./ -]{0,48}[:：]\s*\S",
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

    // Only an explicit legal marker or production role starts a block. Ordinary
    // words like "songs", "crew", "rights" and "publishing" are not anchors.
    private static readonly Regex RightsMarker = new Regex(
        @"^\s*(?:(?-i:(?:[\p{Lu}\d&][\p{L}\p{M}\d&.’'-]*\s+){0,6})(?:Publishing|Publishers?|Songs|Records|Music|Music Group|LLC|Ltd)|" +
        @"[\p{L}\d.'’-]{1,32}(?=[ \t]*[(（\[][^\r\n]{1,12}[)）\]]\s*/\s*[A-Z]{2,10}\s*$))\s*" +
        @"[\(（\[]\s*(?:BMI|ASCAP|SESAC|SOCAN|PRS|GEMA|JASRAC|KOMCA|APRA|SACEM|KODA|STIM)\s*[\)）\]]" +
        @"(?:\s*[/&,;|]\s*[^\r\n]{0,160})?\s*[\.,;]*\s*$|" +
        @"^\s*(?:[©℗]|copyright\s*(?:[:：©]|\d{4})|all rights reserved\b|" +
        @"(?:music\s+)?publish(?:ing|ers?)\s*[:：]|(?:published|administered|co-?produced|produced|mixed|mastered|engineered)\s+by\b|" +
        @"(?:音[楽樂乐]出版|版[權权]代理|저작권|음악출판|프로듀싱|プロデュース)\s*[:：])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Wrapped company names need an adjacent anchor. A bare personal name
    // also needs list punctuation or corroboration in the closing credit.
    private static readonly Regex CompanyTail = new Regex(
        @"(?:^|\s)(?:Music\s+Publishing|Publishing(?:\s+(?:Group|Company))?|Records|Music\s+Group|LLC|Ltd|Inc|GmbH|Inc\.,?\s+Ltd)\.?[,;/&]?\s*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex JoinedNames = new Regex(
        @"^(?:[\p{Lu}][\p{L}\p{M}.'’-]*|[&/,])(?:[\s,&/]+[\p{Lu}][\p{L}\p{M}.'’-]*){1,8}[\s,/&]*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex OpenCredit = new Regex(@"(?:\bby|[:：/,&])\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool[] RightsBlock(List<Line> lines)
    {
        var remove = new bool[lines.Count];
        for (int i = 0; i < lines.Count; i++)
            remove[i] = lines[i].Words == null && RightsMarker.IsMatch(lines[i].Text);
        for (int i = 0; i < lines.Count; i++)
        {
            if (!remove[i]) continue;
            int j = i + 1;
            for (; j < lines.Count && j <= i + 3 && !remove[j]; j++)
            {
                string part = lines[j].Text.Trim();
                if (part.Length == 0 || part.Length > 120 || lines[j].Words != null ||
                    lines[j].Seconds - lines[i].Seconds > 6 ||
                    !(CompanyTail.IsMatch(part) || JoinedNames.IsMatch(part))) break;
            }
            bool closed = j < lines.Count && lines[j].Words == null && lines[j].Seconds - lines[i].Seconds <= 6 &&
                (remove[j] || CreditLabel.IsMatch(lines[j].Text));
            bool unfinished = OpenCredit.IsMatch(lines[i].Text);
            for (int k = i + 1; k < j; k++)
            {
                string part = lines[k].Text.Trim();
                bool company = CompanyTail.IsMatch(part);
                bool credited = closed && unfinished && (Regex.IsMatch(part, @"\p{L}\s*[/&,]\s*\p{Lu}") ||
                    lines[j].Text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0);
                if (credited || (company && (closed || unfinished))) remove[k] = true;
                else break;
                unfinished = OpenCredit.IsMatch(part);
            }
            i = j - 1;
        }
        return remove;
    }

    internal static bool IsCreditLine(string text)
    {
        return CreditLabel.IsMatch(text) || NoticeLine.IsMatch(text);
    }

    // Require a specific role plus a delimiter or an explicit byline. Never match names alone.
    private const string Attribution =
        @"(?:(?:翻[譯译訳]者?|[譯译訳]者|中[譯译]|和訳|作[詞词曲]|[編编]曲|[製制]作人?|歌[詞词](?:提供者?|貢獻者|贡献者)|" +
        @"번역(?:자)?|작사|작곡|편곡|제작|프로듀서|가사\s*제공|translator|translation|lyrics?|composer|arranger|producer|lyrics?\s+provider)\s*[:：]|" +
        @"(?:translat(?:ed|ion)|lyrics?(?:\s+provided)?|words|written|composed|arranged|produced|music|lrc)\s+by\b\s*[:：]?)\s*[^\]】)）\r\n]{1,120}";
    private static readonly Regex Byline = new Regex(@"^\s*" + Attribution + @"\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Only bracketed structure labels are treated as cues rather than singing.
    private const string SectionWords =
        @"(?:verse|chorus|pre-?chorus|post-?chorus|hook|bridge|intro|outro|refrain|interlude|" +
        @"instrumental|break(?:down)?|drop|spoken|rap|ad-?libs?|part|主歌|副歌|間奏|间奏|前奏|尾奏|橋段|桥段|導歌|导歌|" +
        @"說唱|说唱|合唱|獨白|独白|サビ|[A-C]メロ|イントロ|アウトロ|후렴|간주|전주|純音樂|纯音乐)(?![a-z])";
    // The section word must be followed by an optional number and then the closing
    // bracket or a colon, so sung asides like "(break it down)" are not tags.
    private const string Bracketed = @"[\[【(（]\s*(?:" + Attribution + "|" + SectionWords +
        @"\s*\d{0,2}(?:\s*[x×]\s*\d{1,2})?\s*(?:[:：\-–][^\]】)）]*)?)[\]】)）]";
    private static readonly Regex SectionTag = new Regex(@"^\s*" + Bracketed + @"\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LeadingTag = new Regex(@"^\s*" + Bracketed + @"\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingTag = new Regex(@"\s*" + Bracketed + @"\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // "(x2)", "×3", "[Repeat]", "(Repeat x2)", "(2x)", or a bare " x2" at the end.
    private static readonly Regex RepeatMark = new Regex(
        @"(?:\s*[\(\[（【]\s*(?:[x×]\s*\d{1,2}|\d{1,2}\s*[x×]|repeat(?:\s*[x×]?\s*\d{1,2})?|重複|重复)\s*[\)\]）】]|\s+[x×]\s?\d{1,2})\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsSectionTag(string text)
    {
        return SectionTag.IsMatch(text);
    }

    // A label must start a physical line or a bracketed aside. Ordinary dialogue,
    // timestamps, and unlabelled parenthetical vocals are not annotations.
    private static readonly Regex NoteStart = new Regex(
        @"(?:(?<open>[(（\[【])|^)[ \t　]*(?:[註注][釋释解]|[備备][註注]|[譯译][註注]|注釈|訳注|주석|" +
        @"translator['\u2019]s[ \t]+notes?)[ \t　]*(?:[:：]|[-–—][ \t　]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static int NoteEnd(string text, Match label)
    {
        int start = label.Index + label.Length;
        if (!label.Groups["open"].Success)
        {
            int end = text.IndexOfAny(new[] { '\r', '\n' }, start);
            return end < 0 ? text.Length : end;
        }
        // Balance nested parentheses without a greedy match into the next sung aside.
        const string open = "(（[【", close = ")）]】";
        var stack = new Stack<char>();
        stack.Push(close[open.IndexOf(text[label.Index])]);
        // Cap scans for malformed input with many unclosed labels.
        for (int i = start; i < text.Length && i - start < 2048; i++)
        {
            int kind = open.IndexOf(text[i]);
            if (kind >= 0) stack.Push(close[kind]);
            else if (text[i] == stack.Peek())
            {
                stack.Pop();
                if (stack.Count == 0) return i + 1;
            }
        }
        return -1;
    }

    private static string WithoutNotes(string text, Line timed = null)
    {
        Match label = NoteStart.Match(text);
        if (!label.Success) return text;
        int[] offsets = new int[text.Length + 1];
        var result = new System.Text.StringBuilder();
        int cursor = 0;
        while (label.Success)
        {
            int end = NoteEnd(text, label);
            if (end < 0) { label = label.NextMatch(); continue; }
            while (cursor < label.Index)
            {
                result.Append(text[cursor]);
                offsets[++cursor] = result.Length;
            }
            if (result.Length == 0 || char.IsWhiteSpace(result[result.Length - 1]))
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            while (cursor < end) offsets[++cursor] = result.Length;
            label = NoteStart.Match(text, end);
        }
        if (cursor == 0) return text;
        while (cursor < text.Length)
        {
            result.Append(text[cursor]);
            offsets[++cursor] = result.Length;
        }
        string cleaned = result.ToString().TrimEnd();
        if (timed != null && timed.Words != null)
        {
            var words = new List<Word>();
            int previous = 0;
            foreach (var word in timed.Words)
            {
                int until = Math.Min(cleaned.Length, offsets[Math.Min(text.Length, Math.Max(0, word.Until))]);
                if (until <= previous) continue;
                words.Add(new Word { Start = word.Start, End = word.End, Until = until });
                previous = until;
            }
            timed.Words = words.Count == 0 ? null : words.ToArray();
        }
        return cleaned;
    }

    private static string CleanExtra(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        value = WithoutNotes(value);
        while (true)
        {
            var lead = LeadingTag.Match(value);
            if (lead.Success) { value = value.Substring(lead.Length); continue; }
            var tail = TrailingTag.Match(value);
            if (!tail.Success) break;
            value = value.Substring(0, tail.Index);
        }
        return string.IsNullOrWhiteSpace(value) || Byline.IsMatch(value) || NoticeLine.IsMatch(value) || RightsMarker.IsMatch(value) ? null : value;
    }

    // Who sings the line, when it is one of this song's artists: "[Roy Blair] ..."
    // or "Roy Blair: ...". Member names that are not credited are left alone.
    private static int SingerPrefix(string text, Track track)
    {
        if (track == null || string.IsNullOrEmpty(track.Artist)) return 0;
        foreach (string raw in Regex.Split(track.Artist, @",\s*|;\s*|\s*&\s*|\s+(?:feat\.?|ft\.?|x|with)\s+|、",
            RegexOptions.IgnoreCase))
        {
            string name = raw.Trim();
            if (name.Length < 2) continue;
            var label = new Regex(@"^\s*(?:[\[(（【]\s*" + Regex.Escape(name) + @"\s*[\])）】]\s*|" +
                Regex.Escape(name) + @"\s*[:：]\s*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            Match match = label.Match(text);
            if (match.Success && match.Length < text.Length) return match.Length;
        }
        return 0;
    }

    // Remove annotations at the edges of a sung line and keep word timing on
    // the remaining characters. Text in between, such as "(oh yeah)", is sung.
    internal static void TrimAnnotations(Line line, Track track)
    {
        while (true)
        {
            string text = line.Text;
            int start = 0, end = text.Length;
            Match lead = LeadingTag.Match(text);
            if (lead.Success && lead.Length < text.Length) start = lead.Length;
            else start = SingerPrefix(text, track);
            Match tail = TrailingTag.Match(text, start);
            if (!tail.Success || tail.Index <= start) tail = RepeatMark.Match(text, start);
            if (tail.Success && tail.Index > start) end = tail.Index;
            if (start == 0 && end == text.Length) return;
            Keep(line, start, end - start);
        }
    }

    // Keep text[start, start + length) and move the word boundaries with it.
    private static void Keep(Line line, int start, int length)
    {
        string text = line.Text;
        while (length > 0 && char.IsWhiteSpace(text[start])) { start++; length--; }
        while (length > 0 && char.IsWhiteSpace(text[start + length - 1])) length--;
        if (line.Words != null)
        {
            var kept = new List<Word>();
            int previous = 0;
            foreach (Word word in line.Words)
            {
                int from = Math.Max(previous, start), to = Math.Min(word.Until, start + length);
                previous = word.Until;
                if (to > from) kept.Add(new Word { Start = word.Start, End = word.End, Until = to - start });
            }
            if (kept.Count > 0) kept[kept.Count - 1].Until = length;
            line.Words = kept.Count == 0 ? null : kept.ToArray();
        }
        line.Text = text.Substring(start, length);
    }

    // Lines such as "♫" or "* * *" carry no words; treat them as timed gaps.
    private static bool HasWords(string text)
    {
        foreach (char c in text) if (char.IsLetterOrDigit(c)) return true;
        return false;
    }

    // Compare whole fields, never a prefix of a sung sentence. Only a bounded,
    // trailing parenthesis can supply an alternate spelling or translated title.
    private static bool HeaderField(string field, string expected, bool artist)
    {
        string key = Compact(expected);
        if (key.Length == 0) return false;
        var pair = Regex.Match(field, @"^(.+?)\s*[（(]([^()（）]{1,80})[）)]$");
        foreach (string name in pair.Success ? new[] { field, pair.Groups[1].Value } : new[] { field })
        {
            string value = Compact(name);
            if (value == key) return true;
            if (!artist || value.Length == 0) continue;
            if (ArtistKey(name) == ArtistKey(expected)) return true;
            // Kana has a deterministic local reading. Do not guess kanji names.
            if (Regex.IsMatch(value, @"^[ぁ-ゖァ-ヶー]+$") && Compact(Romanization.ReadKana(value)) == key) return true;
            if (Regex.IsMatch(key, @"^[ぁ-ゖァ-ヶー]+$") && Compact(Romanization.ReadKana(key)) == value) return true;
        }
        return false;
    }

    private static bool IsTitleHeader(string text, Track track)
    {
        if (track == null || text.Length > 320) return false;
        string[] fields = Regex.Split(text.Trim(), @"\s+[-–—－]\s+");
        if (fields.Length != 2 || Compact(text) == Compact(track.Title)) return false;
        return (HeaderField(fields[0], track.Title, false) && HeaderField(fields[1], track.Artist, true)) ||
            (HeaderField(fields[1], track.Title, false) && HeaderField(fields[0], track.Artist, true));
    }

    // Require evidence of a title separator or a block of credits before dropping a header.
    private static bool IsHeaderBeforeCredits(List<Line> lines, int i)
    {
        bool first = true;
        for (int j = 0; j < i; j++)
            if (lines[j].Text.Trim().Length > 0) { first = false; break; }
        if (!first && lines[i].Text.IndexOf(" - ", StringComparison.Ordinal) < 0) return false;
        for (int j = i + 1; j < lines.Count; j++)
            if (lines[j].Text.Trim().Length > 0)
            {
                if (!IsCreditLine(lines[j].Text)) return false;
                // An isolated credit can follow a real sung first line.
                return lines[i].Text.Contains(" - ") || (j + 1 < lines.Count && IsCreditLine(lines[j + 1].Text) &&
                    (ExplicitNote(lines[j + 1].Text) || lines[i].Text.Contains(" -")));
            }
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

    // Inside a verse, preserve ambiguous role-like speech such as "作曲 : this is sung".
    private static bool ExplicitNote(string text)
    {
        if (IsSectionTag(text)) return true;
        if (!Byline.IsMatch(text)) return false;
        return !CreditLabel.IsMatch(text) || Regex.IsMatch(text, @"[:：]\s*[^\s:：]+$");
    }

    // Only infer ambiguous role lists at the edges. Preserve blank timing markers.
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
            line.Chinese = CleanExtra(line.Chinese);
            if (!line.ManualReading)
            {
                string reading = CleanExtra(line.Reading);
                if (reading != line.Reading) line.ReadingEnds = null;
                line.Reading = reading;
            }
        }
        var drop = new bool[lines.Count];
        // Dropped rather than blanked, so the previous line stays until the next one.
        for (int i = 0; i < lines.Count; i++)
        {
            var row = lines[i];
            string cleaned = WithoutNotes(row.Text, row);
            if (cleaned != row.Text)
            {
                row.Text = cleaned;
                row.ReadingEnds = null;
                if (cleaned.Length == 0) { drop[i] = true; continue; }
            }
            if (row.Words == null && ExplicitNote(row.Text)) drop[i] = true;
            else if (lines[i].Text.Trim().Length > 0) TrimAnnotations(lines[i], track);
        }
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
                if (lines[i].Words != null) break;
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
        var rights = RightsBlock(lines);
        for (int i = 0; i < lines.Count; i++) drop[i] |= rights[i];
        if (!drop.Any(x => x)) return lines;
        var kept = lines.Where((line, i) => !drop[i]).ToList();
        if (kept.Any(x => x.Text.Trim().Length > 0)) return kept;
        // A metadata-only response must not turn back into visible captions.
        if (lines.Select((x, i) => rights[i] || string.IsNullOrWhiteSpace(x.Text) || ExplicitNote(x.Text) || IsTitleHeader(x.Text, track)).All(x => x))
            foreach (var line in lines)
            {
                line.Text = "";
                line.Words = null;
                line.Chinese = line.Reading = null;
            }
        return lines;
    }

    private static bool NeighbourIsCredit(List<Line> lines, int i, int step, Func<int, bool> credit)
    {
        for (int j = i + step; j >= 0 && j < lines.Count; j += step)
            if (lines[j].Text.Trim().Length > 0) return credit(j);
        return false;
    }
}
