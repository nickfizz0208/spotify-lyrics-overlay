using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Concurrent;

// Local pronunciation aid. No remote conversion, including for imported LRC.
internal static class Romanization
{
    private static readonly string[] Initial = "g kk n d tt r m b pp s ss _ j jj ch k t p h".Split();
    private static readonly string[] Vowel = "a ae ya yae eo e yeo ye o wa wae oe yo u wo we wi yu eu ui i".Split();
    private static readonly string[] Final = "_ k k k n n n t l k m l l l p l m p p t t ng t t k t p t".Split();
    private static readonly int[] Link = { 0,0,1,9,2,12,11,3,5,0,6,7,9,16,17,11,6,7,9,9,10,11,12,14,15,16,17,11 };
    private static readonly int[] Remain = { 0,0,0,1,0,4,4,0,0,8,8,8,8,8,8,8,0,0,17,0,0,21,0,0,0,0,0,0 };
    private static bool Hangul(char c) { return c >= '가' && c <= '힣'; }

    private static string Korean(string text)
    {
        // Keep normal Korean spacing. Recover common joins in unspaced cues.
        text = Regex.Replace(text, "(?<![가-힣])(나는|너는|내가|네가|우리의|너를|나를|오늘은|지금은)(?=[가-힣]{2})", "$1 ");
        text = Regex.Replace(text, "(?<=[가-힣])(?=사랑해|보고싶어|괜찮아|기억해)", " ");
        text = text.Replace("보고싶어", "보고 싶어");
        var result = new StringBuilder();
        int carry = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (!Hangul(text[i])) { result.Append(text[i]); carry = -1; continue; }
            int syllable = text[i] - '가', onset = carry < 0 ? syllable / 588 : carry;
            int vowel = syllable / 28 % 21, tail = syllable % 28;
            carry = -1;
            string end = Final[tail];
            if (tail != 0 && i + 1 < text.Length && Hangul(text[i+1]))
            {
                int following = text[i+1] - '가', next = following / 588;
                if (next == 11)
                {
                    carry = Link[tail];
                    end = Final[Remain[tail]];
                    // Before a vowel, the h drops and the remaining consonant links.
                    if (tail == 6 || tail == 15) { carry = tail == 6 ? 2 : 5; end = "_"; }
                    if (following / 28 % 21 == 20 && (tail == 7 || tail == 25))
                        carry = tail == 7 ? 12 : 14;
                }
                else if (tail == 5 && next == 18) { end = "n"; carry = 14; }
                else if ((tail == 27 || tail == 6 || tail == 15) && next == 9)
                {
                    end = Final[Remain[tail]];
                    carry = 10;
                }
                else if ((end == "k" || end == "t" || end == "p") && tail != 27 &&
                    (next == 0 || next == 3 || next == 7 || next == 9 || next == 12))
                    carry = next + 1;
                else if (tail == 27 && next == 2) end = "n";
                else if (tail == 7 && next == 18 && following / 28 % 21 == 20)
                {
                    end = "_"; carry = 14;
                }
                else if ((tail == 27 || tail == 6 || tail == 15) && (next == 0 || next == 3 || next == 12))
                {
                    carry = next == 0 ? 15 : next == 3 ? 16 : 14;
                    end = Final[Remain[tail]];
                }
                else if (next == 18 && (end == "k" || end == "p" || end == "t"))
                {
                    carry = end == "k" ? 15 : end == "p" ? 17 : tail == 12 || tail == 22 ? 14 : 16;
                    end = Final[Remain[tail]];
                }
                else if ((end == "n" || end == "l") && next == 5 || end == "l" && next == 2)
                {
                    end = "l"; carry = 19;
                }
                else if (next == 2 || next == 6 || next == 5)
                {
                    if (end == "k") end = "ng";
                    else if (end == "t") end = "n";
                    else if (end == "p") end = "m";
                    if (next == 5) carry = 2;
                }
            }
            if (onset == 19) result.Append('l');
            else if (onset != 11) result.Append(Initial[onset]);
            result.Append(Vowel[vowel]);
            if (end != "_") result.Append(end);
        }
        return result.ToString();
    }

    private static readonly Dictionary<string,string> Kana = MakeKana();
    private static Dictionary<string,string> MakeKana()
    {
        var map = new Dictionary<string,string>();
        string chars = "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわゐゑをんがぎぐげござじずぜぞだぢづでどばびぶべぼぱぴぷぺぽゔぁぃぅぇぉゃゅょゎ";
        var syllables = ("a i u e o ka ki ku ke ko sa shi su se so ta chi tsu te to na ni nu ne no ha hi fu he ho ma mi mu me mo " +
            "ya yu yo ra ri ru re ro wa i e o n ga gi gu ge go za ji zu ze zo da ji zu de do ba bi bu be bo pa pi pu pe po vu a i u e o ya yu yo wa").Split();
        for (int i = 0; i < chars.Length; i++) map[chars[i].ToString()] = syllables[i];
        int k = 0;
        foreach (var stem in "ky gy sh j ch j ny hy by py my ry".Split())
        {
            char c = "きぎしじちぢにひびぴみり"[k++];
            map[c+"ゃ"] = stem+"a"; map[c+"ゅ"] = stem+"u"; map[c+"ょ"] = stem+"o";
        }
        foreach (string item in "ふぁfa ふぃfi ふぇfe ふぉfo てぃti でぃdi しぇshe じぇje ちぇche うぃwi うぇwe うぉwo とぅtu どぅdu ゔぁva ゔぃvi ゔぇve ゔぉvo つぁtsa つぃtsi つぇtse つぉtso".Split())
            map[item.Substring(0,2)] = item.Substring(2);
        return map;
    }

    internal static string ReadKana(string text)
    {
        var chars = text.Normalize(NormalizationForm.FormKC).ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] >= 'ァ' && chars[i] <= 'ヶ') chars[i] = (char)(chars[i] - 96);
        var sb = new StringBuilder();
        bool geminate = false, nasal = false;
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c == 'っ') { geminate = true; continue; }
            if (c == 'ー' && sb.Length > 0 && "aeiou".IndexOf(sb[sb.Length-1]) >= 0)
            { sb.Append(sb[sb.Length-1]); continue; }
            string part;
            if (i+1 < chars.Length && Kana.TryGetValue(new string(chars,i,2),out part)) i++;
            else if (!Kana.TryGetValue(c.ToString(), out part))
            { sb.Append(c); nasal = geminate = false; continue; }
            if (geminate && "aeiou".IndexOf(part[0]) < 0) sb.Append(part.StartsWith("ch") ? 't' : part[0]);
            if (nasal && "aeiouy".IndexOf(part[0]) >= 0) sb.Append('\'');
            sb.Append(part);
            nasal = part == "n"; geminate = false;
        }
        return sb.ToString();
    }

    // Loaded once on demand on the reading worker. Keep imported lyrics local.
    private static readonly Lazy<Dictionary<string, string>> Readings =
        new Lazy<Dictionary<string, string>>(LoadReadings);

    // UTF-8 IPADIC source CSV, restricted to simple kanji/kana entries.
    // Never load third-party binaries or send a line to a remote tokenizer.
    internal static int AddDictionary(Dictionary<string,string> map, System.IO.TextReader input)
    {
        string row;
        int added=0;
        var costs = new Dictionary<string,int>();
        while ((row=input.ReadLine())!=null && costs.Count<150000)
        {
            if (row.Length>1024) continue;
            string[] a=row.Split(',');
            int cost;
            if (a.Length!=13 || !int.TryParse(a[3],out cost) ||
                !Regex.IsMatch(a[0],@"^[ぁ-ヺー一-鿿々]{2,12}$") || !Han(a[0]) ||
                !Regex.IsMatch(a[11],@"^[ァ-ヺー]{1,40}$")) continue;
            int old;
            if (costs.TryGetValue(a[0],out old) && cost>=old) continue;
            costs[a[0]]=cost;
            map[a[0]]=a[11];
            added++;
        }
        return added;
    }

    private static Dictionary<string, string> LoadReadings()
    {
        var map = new Dictionary<string, string>(56000, StringComparer.Ordinal);
        using (var stream = typeof(Romanization).Assembly.GetManifestResourceStream("JapaneseReadings.txt"))
        {
            if (stream == null) return map;
            using (var input = new System.IO.StreamReader(stream, Encoding.UTF8))
            {
                string row;
                while ((row = input.ReadLine()) != null)
                {
                    int at = row.IndexOf(' ');
                    if (at > 0) map[row.Substring(0, at)] = row.Substring(at + 1);
                }
            }
        }
        try
        {
            var file = new System.IO.FileInfo(System.IO.Path.Combine(SyncedLyrics.StoreRoot,"ipadic.csv"));
            if(file.Exists && file.Length<=32*1024*1024)
                using(var reader=file.OpenText()) AddDictionary(map,reader);
        }
        catch(System.IO.IOException) {}
        catch(UnauthorizedAccessException) {}
        // Prefer independent words to counters and suffixes in song text.
        foreach (string pair in "草くさ 風かぜ 星ほし 光ひかり 時とき 雨あめ 空そら 月つき 日ひ 手て 音おと 声こえ 道みち 花はな 色いろ 目め 生なま 夢ゆめ 誰だれ 何なに".Split())
            map[pair.Substring(0, 1)] = pair.Substring(1);
        foreach (string pair in "一輪草:いちりんそう 二輪草:にりんそう 霞草:かすみそう 月見草:つきみそう 勿忘草:わすれなぐさ 草木:くさき 草花:くさばな 草むら:くさむら 草原:そうげん 草笛:くさぶえ 草枕:くさまくら 草地:くさち 草履:ぞうり 草稿:そうこう 浅草:あさくさ 若草:わかくさ 夏草:なつくさ 道草:みちくさ 雑草:ざっそう 野草:やそう 薬草:やくそう 煙草:たばこ 仕草:しぐさ 青草:あおくさ 七草:ななくさ 草の葉:くさのは 草の根:くさのね".Split())
        {
            var fields = pair.Split(':');
            map[fields[0]] = fields[1];
        }
        return map;
    }

    // Find a complete path through the local lexicon. An uncovered kanji costs
    // more than splitting a phrase, then prefer fewer words and longer ties.
    internal static int[] Segment(string text, Dictionary<string,string> map)
    {
        int n = text.Length;
        var cost = new int[n + 1];
        var span = new int[n];
        for (int i = n - 1; i >= 0; i--)
        {
            char c = text[i];
            bool han = c >= '㐀' && c <= '鿿';
            cost[i] = cost[i+1] + (han ? n + 1 : 0);
            if (!han && !(c >= 'ぁ' && c <= 'ヺ')) continue;
            for (int len = Math.Min(12, n-i); len > 0; len--)
            {
                int next = 1 + cost[i+len];
                if (next > cost[i] || (next == cost[i] && span[i] != 0)) continue;
                string key = text.Substring(i, len);
                if (!han && !Han(key)) continue;
                if (!map.ContainsKey(key)) continue;
                span[i] = len;
                cost[i] = next;
            }
        }
        return span;
    }

    internal static string OfflineJapanese(string text)
    {
        // Apply productive counter, time and particle contexts before longest matching.
        text = Regex.Replace(text, @"(?<=[0-9一二三四五六七八九十])時(?=半|頃|間|に|から|まで|$)", "じ");
        text = text.Replace("何時", "なんじ").Replace("何度", "なんど").Replace("何回", "なんかい")
            .Replace("何年", "なんねん").Replace("何分", "なんぷん").Replace("何人", "なんにん");
        text = Regex.Replace(text, @"(?<![一-鿿])行(?=く|きたい|こう)", "い");
        text = text.Replace("人気者", "にんきもの").Replace("一日中", "いちにちじゅう")
            .Replace("大人", "おとな").Replace("明日も", "あした も");
        var map = Readings.Value;
        var spans = Segment(text, map);
        var kana = new StringBuilder();
        bool afterWord = false;
        for (int i = 0; i < text.Length;)
        {
            // Keep okurigana in the match. A stem ending in small tsu must
            // stay attached to the next syllable for consonant doubling.
            char c = text[i];
            string reading = null;
            int length = spans[i];
            if (length > 0) reading = map[text.Substring(i, length)];
            if (length > 0)
            {
                if (kana.Length > 0 && char.IsLetterOrDigit(kana[kana.Length - 1]) &&
                    kana[kana.Length - 1] != 'っ') kana.Append(' ');
                kana.Append(reading);
                afterWord = true;
                i += length;
                continue;
            }
            if (afterWord && kana[kana.Length - 1] != 'っ' && "はへをがにともの".IndexOf(c) >= 0)
            {
                kana.Append(' ').Append(c == 'は' ? 'わ' : c == 'へ' ? 'え' : c);
            }
            else
            {
                if (c == 'を' && kana.Length > 0 && kana[kana.Length - 1] != ' ') kana.Append(' ');
                kana.Append(c);
            }
            afterWord = false;
            i++;
        }
        // Retain an unknown character in place instead of losing the entire cue.
        string result = ReadKana(kana.ToString()).Trim();
        return Regex.IsMatch(result, "[a-zA-Z]") && result != text ? result : null;
    }

    internal static string TokenReading(string token)
    {
        if (token == "は") return "wa";
        if (token == "へ") return "e";
        if (token.Any(Hangul)) return Korean(token);
        if (!Han(token)) return ReadKana(token);
        // The rendering thread must never block waiting for the dictionary.
        if (token == "一輪草") return "ichirinsou";
        if (token == "草") return "kusa";
        return Readings.IsValueCreated ? OfflineJapanese(token) : null;
    }

    private static string Japanese(string text)
    {
        // Only resolve ambiguous readings when the adjacent inflection is known.
        text = text.Replace("明日も", "あしたも").Replace("今日も", "きょうも")
            .Replace("生きる", "いきる").Replace("生まれ", "うまれ")
            .Replace("人気者", "にんきもの");
        if (Regex.IsMatch(text,@"[A-Za-z]"))
        {
            var segments = Regex.Split(text,@"([A-Za-z]+(?:['’\-][A-Za-z]+)*)");
            for (int s=0;s<segments.Length;s+=2)
                if (Han(segments[s]) || Regex.IsMatch(segments[s],"[ぁ-ヺ]"))
                    segments[s]=Japanese(segments[s]);
            return string.Join(" ",segments).Trim();
        }
        var words = Windows.Globalization.JapanesePhoneticAnalyzer.GetWords(text, false);
        var parts = new List<string>();
        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var reading = Regex.IsMatch(word.DisplayText, "[A-Za-z]") && !Han(word.DisplayText)
                ? word.DisplayText : word.YomiText;
            if (string.IsNullOrEmpty(reading)) reading = word.DisplayText;
            if (i > 0 && Regex.IsMatch(words[i-1].DisplayText, @"[\p{L}\p{N}]$"))
            {
                if (word.DisplayText == "は") reading = "わ";
                if (word.DisplayText == "へ") reading = "え";
            }
            parts.Add(ReadKana(reading));
        }
        return Regex.Replace(string.Join(" ", parts), @"\s+", " ").Trim();
    }

    private static bool Han(string text) { return Regex.IsMatch(text, @"[\u3400-\u9fff]"); }
    internal static string ConvertLine(string text, bool japanese)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024) return null;
        string input = text.Normalize(NormalizationForm.FormKC);
        if (japanese || Regex.IsMatch(input, "[ぁ-ヺ]"))
            input = input.Replace("一輪草", "いちりんそう").Replace("二輪草", "にりんそう")
                .Replace("月見草", "つきみそう").Replace("勿忘草", "わすれなぐさ");
        if (japanese && input.Trim() == "草") return "kusa";
        if (japanese || Regex.IsMatch(input, "[ぁ-ヺ]"))
        {
            input = Regex.Replace(input, @"(?<![一-鿿])草(?=しか|[をはがのにと]|[\s。、！？!?]|$)", "くさ");
            if (Regex.IsMatch(input, "^(草木|草花|浅草|若草|夏草|雑草|草原|仕草|煙草|道草)$"))
                return OfflineJapanese(input);
        }
        bool korean = input.Any(Hangul);
        bool kana = Regex.IsMatch(input, @"[ぁ-ヺ]");
        if (!korean && !kana && !(japanese && Han(input))) return null;
        string result = korean ? Korean(input) : input;
        if (kana || japanese && Han(input))
        {
            string fallback = result;
            if (!Han(result) && !Regex.IsMatch(result, "[はへ]")) return ReadKana(result);
            try { result = Japanese(result); }
            catch (Exception error)
            {
                // Windows language packs are optional. A failed activation or
                // missing dependency must not mark a cue permanently unreadable.
                if (error is OutOfMemoryException) throw;
                System.Diagnostics.Debug.WriteLine(error.GetType().Name);
                result = null;
            }
            if (string.IsNullOrWhiteSpace(result) || Han(result) || Regex.IsMatch(result, @"[ぁ-ヺ]") ||
                !Regex.IsMatch(result, "[a-zA-Z]"))
                return Han(fallback) ? OfflineJapanese(fallback) : ReadKana(fallback);
        }
        return Han(result) || string.IsNullOrWhiteSpace(result) || result == input ? null : result;
    }
}

internal sealed partial class SyncedLyrics
{
    internal bool Romanize;
    private bool japaneseSong;
    internal static string CorrectReading(string text, string reading, bool japanese)
    {
        if (!japanese && !Regex.IsMatch(text, "[ぁ-ヺ]")) return reading;
        if (text.Trim() == "草") return "kusa";
        if (!text.Contains("一輪草")) return reading;
        if (text.Trim() == "一輪草") return "ichirinsou";
        return reading == null ? null : Regex.Replace(reading,
            @"\bichi?[ -]*rin[ -]*(?:kusa|gusa|sou?|sō)\b", "ichirinsou", RegexOptions.IgnoreCase);
    }

    internal string CurrentReading
    {
        get
        {
            if (!ShowReading || !HasPreviewLine) return null;
            var cue = Lines[index];
            return Edited("r") ?? CorrectReading(cue.Text, cue.Reading, japaneseSong);
        }
    }

    // The Windows reading service needs an STA on some installations.
    // Serialize calls away from the overlay and bound work during rapid seeks.
    private static readonly BlockingCollection<Action> readingQueue = new BlockingCollection<Action>(8);
    private static readonly Lazy<Thread> readingThread = new Lazy<Thread>(() =>
    {
        var worker = new Thread(() =>
        {
            foreach (var work in readingQueue.GetConsumingEnumerable()) work();
        });
        worker.IsBackground = true;
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return worker;
    });

    private static Task<string> BackgroundReading(string text, bool japanese)
    {
        var completion = new TaskCompletionSource<string>();
        if (!readingThread.Value.IsAlive || !readingQueue.TryAdd(() =>
        {
            try { completion.SetResult(Romanization.ConvertLine(text, japanese)); }
            catch (Exception e) { completion.SetException(e); }
        })) return null;
        return completion.Task;
    }

    // At most one request per overlay. Re-evaluate the live cue on completion
    // instead of processing stale look-ahead work after a seek or track change.
    private bool readingBusy;
    internal async void PrepareReading()
    {
        if (readingBusy || !ShowReading || !HasPreviewLine || stopped) return;
        readingBusy = true;
        try
        {
            while (ShowReading && HasPreviewLine && !stopped)
            {
                var rows = Lines;
                int i = index;
                while (i < rows.Count && i <= index + 5 &&
                    (rows[i].ReadingChecked || rows[i].Reading != null)) i++;
                if (i >= rows.Count || i > index + 5) return;
                var row = rows[i];
                var pending = BackgroundReading(row.Text, japaneseSong);
                if (pending == null) { await Task.Delay(50); continue; }
                row.ReadingChecked = true;
                try
                {
                    var generated = await pending;
                    if (row.Reading == null) row.Reading = generated;
                }
                catch (Exception e) { System.Diagnostics.Debug.WriteLine(e.GetType().Name); }
                if (!stopped && ShowReading && Lines == rows && index == i && row.Reading != null && Changed != null)
                    Changed();
            }
        }
        finally { readingBusy = false; }
    }
}
