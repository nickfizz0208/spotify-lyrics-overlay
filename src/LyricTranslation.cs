using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal sealed partial class SyncedLyrics
{
    internal bool SmartLanguage;

    internal void RefreshLanguage()
    {
        readingTrack = null;
        DropPreload();
        if (Lines == null) return;
        bool chinese = !japaneseSong && !Lines.Any(row => Regex.IsMatch(row.Text, "[가-힣]"));
        foreach (var row in Lines) row.PrepareDisplay(chinese, SmartLanguage, japaneseSong);
        Notify();
    }
    private Line translationRow;
    private string translationInput, translationOutput, translationOriginal;
    private bool translationJapanese;

    internal static string CueLanguage(string text, bool japanese)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        bool kana = ContainsKana(text), korean = Regex.IsMatch(text, "[가-힣]");
        bool latin = Regex.IsMatch(text, "[A-Za-z]");
        if (kana || korean)
            return (kana && korean) || latin || (korean && ContainsHan(text)) ? "auto" : kana ? "ja" : "ko";
        if (ContainsHan(text))
        {
            if (latin) return "auto";
            return japanese && !StrongChinese(text) ? "ja" : null;
        }
        if (latin) return "auto";
        return Regex.IsMatch(text, @"\p{L}") ? "auto" : null;
    }

    internal static string UsefulTranslation(Line row, bool japanese)
    {
        if (string.IsNullOrWhiteSpace(row.Chinese) || CueLanguage(row.Text, japanese) == null ||
            !ContainsHan(row.Chinese) || ContainsKana(row.Chinese)) return null;
        string translated = TaiwanTranslation(row.Chinese);
        return Compact(TaiwanTranslation(row.Text)) == Compact(translated) ? null : translated;
    }

    internal static string SmartOriginal(string text, bool japanese)
    {
        if (!ContainsHan(text)) return text;
        if (!ContainsKana(text) && !japanese) return Traditional(text);
        // Keep ambiguous Japanese kanji intact. Convert only clearly Chinese spans.
        return Regex.Replace(text, @"[\u3400-\u9fff]+", m => StrongChinese(m.Value) ? Traditional(m.Value) : m.Value);
    }

    internal static string ReadingPart(string text, bool japanese)
    {
        // Keep boundaries between sung phrases. Latin words already appear in the original.
        var runs = Regex.Matches(text, @"[ぁ-ヺーｦ-ﾟ一-鿿々가-힣0-9]+").Cast<Match>()
            .Select(m => m.Value).Where(s => ContainsKana(s) || Regex.IsMatch(s, "[가-힣]") ||
                (japanese && ContainsHan(s) && !StrongChinese(s)))
            .Select(s => Regex.IsMatch(s, "[가-힣]") && !ContainsKana(s) ?
                Regex.Replace(s, "[一-鿿]+", " ") : s);
        return string.Join(" ", runs).Trim();
    }

    internal string CurrentTranslation
    {
        get
        {
            if (Translation == OriginalOnly || Lines == null || index < 0) return null;
            var row = Lines[index];
            if (!SmartLanguage) return row.Chinese;
            if (translationRow != row || translationInput != row.Chinese || translationOriginal != row.Text ||
                translationJapanese != japaneseSong)
            {
                translationRow = row;
                translationInput = row.Chinese;
                translationOriginal = row.Text;
                translationJapanese = japaneseSong;
                translationOutput = UsefulTranslation(row, japaneseSong);
            }
            return translationOutput;
        }
    }

    // A sparse translation must not be duplicated onto the next rapid cue.
    private static int ClosestCue(List<Line> rows, double at)
    {
        int i = FindLine(rows, at);
        if (i + 1 < rows.Count && (i < 0 || rows[i + 1].Seconds - at < at - rows[i].Seconds)) i++;
        return i;
    }

    private static int PairedCue(Line row, List<Line> original, List<Line> extras)
    {
        int i = ClosestCue(extras, row.Seconds);
        if (i < 0 || Math.Abs(extras[i].Seconds - row.Seconds) > 0.35) return -1;
        int back = ClosestCue(original, extras[i].Seconds);
        return back >= 0 && original[back] == row ? i : -1;
    }

    internal static void AttachTranslations(List<Line> lines, List<Line> translated)
    {
        if (translated == null) return;
        // Match by time, never by ordinal. A missing translation is local to that cue.
        foreach (var line in lines)
        {
            if (line.Text.Length == 0) continue;
            int i = PairedCue(line, lines, translated);
            if (i < 0) continue;
            string text = CleanExtra(translated[i].Text);
            if (!string.IsNullOrEmpty(text) && text != line.Text && ContainsHan(text) && !ContainsKana(text))
                line.Chinese = TaiwanTranslation(text);
        }
    }

    internal static bool StrongChinese(string text)
    {
        return !string.IsNullOrEmpty(text) && !ContainsKana(text) && !Regex.IsMatch(text, "[가-힣]") &&
            Regex.IsMatch(text, "我们|我們|你们|你們|他们|他們|這裡|这里|怎麼|怎么|什麼|什么|為什麼|为什么|[讓让說说還还愛爱著着]你|[你她它][是的在有说說]|[吗們这说爱让过没梦听]");
    }

    internal static bool ChineseLyrics(List<Line> rows)
    {
        var sung = rows.Where(r => r.Text.Trim().Length > 0).ToList();
        if (sung.Count == 0 || sung.Any(r => ContainsKana(r.Text))) return false;
        int chinese = sung.Count(r => ContainsHan(r.Text) && !ContainsKana(r.Text) && !Regex.IsMatch(r.Text, @"[\uac00-\ud7af]"));
        return chinese * 2 > sung.Count;
    }

    private static bool ContainsHan(string s) { return Regex.IsMatch(s, @"[\u3400-\u9fff]"); }
    private static bool ContainsKana(string s) { return Regex.IsMatch(s, @"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d]"); }

    // Mainland catalogs list Simplified names while players in Taiwan show
    // Traditional ones, e.g. 周杰倫 / 周杰伦. Compare and search in Simplified.
    internal static string Simplified(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsHan(text)) return text;
        const int ChinesePrc = 0x0804, ToSimplified = 0x02000000;
        var result = new StringBuilder(text.Length * 2 + 1);
        return LCMapString(ChinesePrc, ToSimplified, text, -1, result, result.Capacity) > 0 ?
            result.ToString() : text;
    }

    internal static string TaiwanTranslation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        return Traditional(text).Replace("互聯網", "網際網路").Replace("視頻", "影片")
            .Replace("出租車", "計程車").Replace("公交車", "公車").Replace("地鐵站", "捷運站")
            .Replace("信息技術", "資訊科技").Replace("智能手機", "智慧型手機")
            .Replace("塑料袋", "塑膠袋").Replace("計算機軟件", "電腦軟體")
            .Replace("發短信", "傳簡訊").Replace("短信", "簡訊").Replace("打的士", "搭計程車")
            .Replace("耳機線纜", "耳機線").Replace("軟件", "軟體").Replace("屏幕", "螢幕")
            .Replace("給我打電話", "打電話給我");
    }

    internal static string Traditional(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsHan(text)) return text;
        const int ChineseTaiwan = 0x0404, ToTraditional = 0x04000000;
        var result = new StringBuilder(text.Length * 2 + 1);
        if (LCMapString(ChineseTaiwan, ToTraditional, text, -1, result, result.Capacity) <= 0) return text;
        // Windows maps single characters. Disambiguate common phrases while
        // preserving UTF-16 positions for KRC/YRC highlighting.
        string value = result.ToString().Replace("里面", "裡面").Replace("頭發", "頭髮")
            .Replace("發型", "髮型").Replace("理發", "理髮").Replace("白發", "白髮")
            .Replace("什么", "什麼").Replace("這么", "這麼").Replace("那么", "那麼")
            .Replace("怎么", "怎麼").Replace("多么", "多麼").Replace("要么", "要麼")
            .Replace("干淨", "乾淨").Replace("干杯", "乾杯").Replace("干嘛", "幹嘛")
            .Replace("復制", "複製").Replace("重復", "重複").Replace("聯系", "聯繫")
            .Replace("短發", "短髮").Replace("發絲", "髮絲")
            .Replace("干涸", "乾涸").Replace("擦干", "擦乾").Replace("曬干", "曬乾")
            .Replace("眼眶里", "眼眶裡");
        value = Regex.Replace(value, "長發(?![展現表生布明揮])", "長髮");
        value = Regex.Replace(value, "(?<=[這那哪心手夢夜家眼水海懷嘴房屋雨風歌城山])里(?![程數長民])", "裡");
        value = Regex.Replace(value, "(?<=[以之最身背今往日午然從])后|(?<![皇太王])后(?=[來面退悔天方門])", "後");
        return value.Length == text.Length ? value : text;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int LCMapString(int locale, int flags, string input, int length, StringBuilder buffer, int size);

    // A Latin title or artist is not language evidence. Require repeated Japanese
    // grammar and kana-like syllables across cues before treating a file as readings.
    private static readonly Regex RomanMarker = new Regex(@"^(?:wa|ga|wo|ni|mo|kara|kedo|demo|iru|aru|desu|suru|kimi|boku|watashi|kono|sono|ano|nani|koto|dake|nara|sore|kore|koko|soko|zutto|mou|mada|shite|naru|nai)$");
    private static readonly Regex RomanSound = new Regex(@"^(?:(?>(?:[kstp]?(?:sh|ch|ts|[bdfghjkmnprstwyz]y?))?[aeiouāīūēō]|n))+$");

    private static bool ReadingOnly(List<Line> rows)
    {
        if (rows == null || rows.Count < 2) return false;
        int words = 0, sounds = 0, cues = 0;
        var markers = new HashSet<string>();
        foreach (var row in rows)
        {
            string text = row.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (ContainsKana(text) || ContainsHan(text) || Regex.IsMatch(text, "[가-힣]")) return false;
            if (words >= 160) continue;
            // More than 32 misses cannot meet 80% in a sample of at most 160 words.
            if (words - sounds > 32) return false;
            bool marker = false;
            foreach (string word in Regex.Split(text.ToLowerInvariant(), @"[^\p{L}]+"))
            {
                if (word.Length == 0) continue;
                if (words >= 160) break;
                words++;
                if (word.Length > 64 || !RomanSound.IsMatch(word)) continue;
                sounds++;
                if (RomanMarker.IsMatch(word)) { markers.Add(word); marker = true; }
            }
            if (marker) cues++;
        }
        return words >= 5 && sounds * 5 >= words * 4 && cues >= 2 && markers.Count >= 3;
    }

    private static string Language(string text, bool japaneseSong)
    {
        if (StrongChinese(text)) return null;
        if (ContainsKana(text)) return "ja";
        if (Regex.IsMatch(text, @"[\uac00-\ud7af]")) return "ko";
        if (ContainsHan(text)) return japaneseSong ? "ja" : null;
        return Regex.IsMatch(text, "[A-Za-z]") ? "en" : null;
    }

    internal static string[] TranslateBatch(string[] phrases, CancellationToken token, string language)
    {
        object obj = Json("https://translate.googleapis.com/translate_a/single?client=gtx&sl=" + language +
            "&tl=zh-TW&dt=t&dj=1&q=" + Escape(string.Join("\n", phrases)), token);
        var chunks = Items(obj, "sentences");
        var result = string.Concat(chunks.Select(x => Str(x, "trans"))).Trim().Split('\n');
        return result.Length == phrases.Length ? result : null;
    }

    // Publish each batch back on the UI thread. Keep both the timing list and current
    // line identity stable so an arriving translation cannot restart the transition.
    internal static bool FillRepeated(List<Line> rows)
    {
        bool changed = false;
        foreach (var group in rows.Where(x => x.Source > 0 && !string.IsNullOrWhiteSpace(x.Text))
            .GroupBy(x => PhraseIdentity(x.Text), StringComparer.Ordinal))
        {
            var known = group.Select(x => x.Chinese).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct().Take(2).ToArray();
            if (known.Length != 1) continue;
            foreach (var line in group)
                if (string.IsNullOrWhiteSpace(line.Chinese)) { line.Chinese = known[0]; changed = true; }
        }
        return changed;
    }

    // Preserve case, negation and sentence punctuation. Normalize only presentation
    // variants, so repeated refrains across sections share one approved translation.
    internal static string PhraseIdentity(string text)
    {
        return Regex.Replace(text.Normalize(NormalizationForm.FormKC).Trim()
            .Replace('’', '\'').Replace('‘', '\''), @"\s+", " ");
    }

    internal async Task TranslateMissing(List<Line> rows, CancellationToken token,
        Func<string[], CancellationToken, string, string[]> translate, Track recording = null)
    {
        if (ReadingOnly(rows) || (JapaneseOriginal(recording) && LatinSubstitute(rows))) return;
        bool japanese = (Lines == rows && japaneseSong && rows.All(row => row.Source != 0)) || rows.Any(row => row.Source != 0 && ContainsKana(row.Text));
        Func<string, string> languageFor = text => SmartLanguage ? CueLanguage(text, japanese) : Language(text, japanese);
        int start = index < 0 || index >= rows.Count ? 0 : index;
        var positions = new Dictionary<Line,int>();
        for (int n = 0; n < rows.Count; n++) positions[rows[n]] = n;
        // Start at the beginning of the current short sentence when possible.
        int contextLength = start < rows.Count ? rows[start].Text.Length : 0;
        int earliest = Math.Max(0, start - 3);
        while (start > earliest && rows[start-1].Source != 0 && rows[start-1].Chinese == null &&
            rows[start].Seconds - rows[start-1].Seconds <= 10 && rows[start-1].Text.Length > 0 &&
            !Regex.IsMatch(rows[start-1].Text, @"[。.!?！？]$") &&
            rows[start-1].Text.Length + contextLength < 300 &&
            languageFor(rows[start-1].Text) == languageFor(rows[start].Text)) contextLength += rows[--start].Text.Length + 1;
        var pending = rows.Skip(start).Concat(rows.Take(start))
            .Where(x => x.Source != 0 && x.Chinese == null && x.Text.Length > 0 && x.Text.Length <= 300)
            .GroupBy(x => PhraseIdentity(x.Text)).Where(group => group.Key.Length > 0 && group.Key.Length <= 300).Take(200)
            .GroupBy(group => languageFor(group.Key)).Where(batch => batch.Key != null);

        int requests = 0;
        foreach (var language in pending)
        {
            var groups = language.ToArray();
            for (int i = 0; i < groups.Length;)
            {
                int first = i;
                int length = 0;
                // Prefer a complete stanza within the same URL and request limits.
                // When a long stanza must split, end at a sentence boundary.
                int boundary = first;
                while (i < groups.Length && i - first < 16 && length + groups[i].Key.Length <= 320)
                {
                    if (i > first && (positions[groups[i].First()] != positions[groups[i-1].First()] + 1 ||
                        groups[i].First().Seconds - groups[i-1].First().Seconds > 10)) break;
                    length += groups[i++].Key.Length + 1;
                    if (Regex.IsMatch(groups[i-1].Key, @"[。.!?！？]$")) boundary = i;
                }
                if (boundary >= first + 4 && boundary < i && i < groups.Length &&
                    positions[groups[i].First()] == positions[groups[i-1].First()] + 1) i = boundary;
                var batch = groups.Skip(first).Take(i - first).Select(x => x.Key).ToArray();
                if (++requests > 30) return;
                token.ThrowIfCancellationRequested();
                string[] result;
                try
                {
                    result = await Task.Run(() => translate(batch, token, language.Key), token);
                    token.ThrowIfCancellationRequested();
                    // A collapsed response can still have the right number of lines.
                    // Recheck distinct sentences once, preserving the original indices.
                    if (result != null && batch.Length >= 3 && result.Length == batch.Length &&
                        result.All(x => !string.IsNullOrWhiteSpace(x)) &&
                        result.Select(x => x.Trim()).Distinct().Count() == 1 &&
                        batch.Select(x => Compact(x)).Distinct().Count() >= 3 && requests + batch.Length <= 30)
                    {
                        for (int j = 0; j < batch.Length; j++)
                        {
                            token.ThrowIfCancellationRequested();
                            requests++;
                            var one = new[] { batch[j] };
                            var retry = await Task.Run(() => translate(one, token, language.Key), token);
                            result[j] = retry != null && retry.Length == 1 ? retry[0] : null;
                        }
                    }
                    // Retry a merged stanza once in two independent halves. Each half
                    // owns its original indices, including when only one succeeds.
                    if ((result == null || result.Length != batch.Length) && batch.Length >= 4 && requests <= 28)
                    {
                        result = new string[batch.Length];
                        int mid = batch.Length / 2;
                        for (int half = 0; half < 2; half++)
                        {
                            int begin = half * mid;
                            int count = half == 0 ? mid : batch.Length - mid;
                            var part = batch.Skip(begin).Take(count).ToArray();
                            token.ThrowIfCancellationRequested();
                            requests++;
                            var retry = await Task.Run(() => translate(part, token, language.Key), token);
                            if (retry != null && retry.Length == count) Array.Copy(retry, 0, result, begin, count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ServiceError(ex)) throw;
                    return;
                }
                token.ThrowIfCancellationRequested();
                // Do not shift later translations when a service merged or dropped rows.
                if (result == null || result.Length != batch.Length) continue;
                for (int j = 0; j < batch.Length; j++)
                {
                    string text = (result[j] ?? "").Trim();
                    if (text == batch[j] || !ContainsHan(text)) continue;
                    foreach (var line in groups[first + j]) line.Chinese = CleanExtra(TaiwanTranslation(text));
                }
                Notify();
            }
        }
    }
}
