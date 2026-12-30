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

    private static string Korean(string text, Action<string> emit = null)
    {
        // Keep normal Korean spacing. Recover common joins in unspaced cues.
        text = Regex.Replace(text, "(?<![가-힣])(나는|너는|내가|네가|우리의|너를|나를|오늘은|지금은)(?=[가-힣]{2})", "$1 ");
        text = Regex.Replace(text, "(?<=[가-힣])(?=사랑해|보고싶어|괜찮아|기억해)", " ");
        text = Regex.Replace(text, "(?<=[가-힣]고)(?=싶[어다은었지])", " ");
        text = Regex.Replace(text, "(?<![가-힣])(우리는|우리도|그대를|그대는|당신을|너에게|나에게|언제나|다시)(?=[가-힣]{2})", "$1 ");
        text = Regex.Replace(text, "(?<=[가-힣])(?=할 수|할수있|할수없)", " ");
        text = Regex.Replace(text, "할수(?=있|없)", "할 수 ");
        text = Regex.Replace(text, "(?<=[가-힣]고)(?=있[어다지던는])", " ");
        text = Regex.Replace(text, "(?<=[가-힣]는)(?=거야|거지|거니|것도|것을|것이)", " ");
        text = Regex.Replace(text, "(?<=[가-힣]지)(?=않[아는고을았])", " ");
        text = Regex.Replace(text, "(?<=할 |될 |볼 |갈 |올 |줄 )수(?=[있없])", "수 ");
        var result = new StringBuilder();
        int carry = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (!Hangul(text[i])) { result.Append(text[i]); if (text[i] != ' ') carry = -1; continue; }
            int begin = result.Length;
            int syllable = text[i] - '가', onset = carry < 0 ? syllable / 588 : carry;
            int vowel = syllable / 28 % 21, tail = syllable % 28;
            carry = -1;
            string end = Final[tail];
            // Only join across one ordinary space at a predictable boundary.
            if (tail != 0 && i + 2 < text.Length && text[i+1] == ' ' && Hangul(text[i+2]))
            {
                int next = (text[i+2] - '가') / 588;
                if (next == 2 || next == 6)
                {
                    if (end == "k") end = "ng";
                    else if (end == "p") end = "m";
                    else if (end == "t") end = "n";
                    else if (end == "l" && next == 2) carry = 19;
                }
                else if (next == 5 && (end == "k" || end == "p" || end == "m" || end == "ng"))
                {
                    if (end == "k") end = "ng";
                    if (end == "p") end = "m";
                    carry = 2;
                }
                else if (next == 5 && end == "n") { end = "l"; carry = 19; }
                else if (tail == 8 && "수줄것거게때뿐".IndexOf(text[i+2]) >= 0 &&
                    "할될볼갈올줄알살낼들울".IndexOf(text[i]) >= 0) carry = next + 1;
                else if (next == 11 && (text[i+2] == '없' || text[i+2] == '있') &&
                    (tail == 4 || tail == 8 || tail == 16 || tail == 17))
                { carry = Link[tail]; end = "_"; }
            }
            else if (tail != 0 && i + 1 < text.Length && Hangul(text[i+1]))
            {
                int following = text[i+1] - '가', next = following / 588;
                if (tail == 11 && next != 11 &&
                    (text[i] == '밟' || text[i] == '넓' && "죽둥적".IndexOf(text[i+1]) >= 0)) end = "p";
                // Insert ㄴ only at known compound boundaries, never before ordinary vowel suffixes.
                if (next == 11 && ((text[i+1] == '역' && text[i] == '울' && i > 0 && text[i-1] == '서') ||
                    (text[i+1] == '일' && "막뒷앞옆".IndexOf(text[i]) >= 0) ||
                    (text[i+1] == '잎' && "꽃깻풀솔".IndexOf(text[i]) >= 0) ||
                    (text[i] == '색' && text.IndexOf("연필", i+1, StringComparison.Ordinal) == i+1) ||
                    (text[i] == '솜' && text.IndexOf("이불", i+1, StringComparison.Ordinal) == i+1) ||
                    (text[i] == '한' && text.IndexOf("여름", i+1, StringComparison.Ordinal) == i+1)))
                {
                    carry = end == "l" ? 19 : 2;
                    if (end == "k") end = "ng";
                    else if (end == "t") end = "n";
                    else if (end == "p") end = "m";
                }
                else if (next == 11)
                {
                    // ㄳ, ㄽ and ㅄ release a tense s before a vowel.
                    carry = tail == 3 || tail == 12 || tail == 18 ? 10 : Link[tail];
                    end = Final[Remain[tail]];
                    // Before a vowel, the h drops and the remaining consonant links.
                    if (tail == 6 || tail == 15) { carry = tail == 6 ? 2 : 5; end = "_"; }
                    if (following / 28 % 21 == 20 && (tail == 7 || tail == 25))
                        carry = tail == 7 ? 12 : 14;
                }
                else if (tail == 15 && next == 2) { end = "l"; carry = 19; }
                else if ((tail == 5 || tail == 10 || tail == 11 || tail == 13) && (next == 0 || next == 3 || next == 9 || next == 12))
                    carry = next + 1;
                else if (tail == 9 && next == 0) { end = "l"; carry = 1; }
                else if (tail == 5 && next == 18) { end = "n"; carry = 14; }
                else if (tail == 12 && next == 18) { end = "l"; carry = 16; }
                else if (tail == 6 && next == 2) end = "n";
                else if ((tail == 27 || tail == 6 || tail == 15) && next == 9)
                {
                    end = Final[Remain[tail]];
                    carry = 10;
                }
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
                else if ((end == "k" || end == "t" || end == "p") &&
                    (next == 0 || next == 3 || next == 7 || next == 9 || next == 12))
                    carry = next + 1;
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
            // Consonant-initial ㅢ is pronounced ㅣ. Keep initial 의 distinct.
            if (vowel == 19 && onset != 11) result.Append("i");
            else if (vowel == 19 && i > 0 && "나너저그리들".IndexOf(text[i-1]) >= 0 &&
                (i+1 == text.Length || !Hangul(text[i+1]))) result.Append("e");
            else result.Append(Vowel[vowel]);
            if (end != "_") result.Append(end);
            if (emit != null) emit(result.ToString(begin, result.Length - begin));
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
        foreach (string item in "ふぁfa ふぃfi ふぇfe ふぉfo てぃti でぃdi しぇshe じぇje ちぇche うぃwi うぇwe うぉwo とぅtu どぅdu ゔぁva ゔぃvi ゔぇve ゔぉvo つぁtsa つぃtsi つぇtse つぉtso ふゅfyu てゅtyu でゅdyu ゔゅvyu くぁkwa くぃkwi くぇkwe くぉkwo ぐぁgwa ぐぃgwi ぐぇgwe ぐぉgwo いぇye きぇkye ぎぇgye にぇnye ひぇhye びぇbye ぴぇpye みぇmye りぇrye すぃsi ずぃzi くゎkwa ぐゎgwa".Split())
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
        // Prefer independent words to counters and suffixes in song text.
        foreach (string pair in "風かぜ 星ほし 光ひかり 時とき 雨あめ 空そら 月つき 日ひ 手て 音おと 声こえ 道みち 花はな 色いろ 目め 生なま 夢ゆめ 誰だれ 何なに 歌うた 原はら 夜よる 朝あさ 愛あい 心こころ 海うみ 水みず 人ひと 今いま".Split())
            map[pair.Substring(0, 1)] = pair.Substring(1);
        // Standalone nouns and inflected stems absent from the compact lexicon.
        foreach (string pair in ("奈落:ならく 動悸:どうき 硝子:がらす 林檎:りんご 浪漫:ろまん 疲労困憊:ひろうこんぱい " +
            "困憊:こんぱい 喧騒:けんそう 哀:あい 燈:あかり 此処:ここ 萎れ:しおれ 萎び:しなび " +
            "褪せ:あせ 浮つ:うわつ 蔑み:さげすみ 紛い:まがい 戯け:おどけ 呷ろ:あおろ " +
            "漫然:まんぜん 漫画:まんが 救済:きゅうさい 闊歩:かっぽ 張り:はり " +
            "雨催い:あまもよい 雪催い:ゆきもよい 突風:とっぷう 暴発:ぼうはつ 呆気:あっけ 謳歌:おうか " +
            "潮騒:しおさい 感受性:かんじゅせい 救世主:きゅうせいしゅ 救世:きゅうせい").Split())
        {
            int colon = pair.IndexOf(':');
            map[pair.Substring(0, colon)] = pair.Substring(colon + 1);
        }
        return map;
    }

    private static readonly string[] ClockDigits = { "", "いち", "に", "さん", "よ", "ご", "ろく", "しち", "はち", "く" };

    private const string AloneBeforeVerb = "(?<![十百千万第])一人(?=行[くきっか]|歩[くきい]|眠[るりっ])";

    private static int CalendarNumber(string value)
    {
        int number;
        if (int.TryParse(value, out number)) return number;
        int tens = value.StartsWith("二十", StringComparison.Ordinal) ? 20 : value[0] == '十' ? 10 : 0;
        return tens + "十一二三四五六七八九".IndexOf(value[value.Length-1]);
    }

    private static string ResolveJapaneseTerms(string text)
    {
        // Some catalogues simplify Japanese kanji along with Chinese translations.
        // Normalize only the pronunciation input, never the displayed glyphs.
        const string variants = "谁张动蚁飞满风确梦搔饮见进师黑";
        const string standard = "誰張動蟻飛満風確夢掻飲見進師黒";
        for (int i = 0; i < variants.Length; i++)
            if (text.IndexOf(variants[i]) >= 0) text = text.Replace(variants[i], standard[i]);
        // In this verb context 一人 means alone, not the head count ichinin.
        text = Regex.Replace(text, AloneBeforeVerb, "ひとり");
        // Explicit ruby takes precedence for names and nonstandard sung readings.
        text = Regex.Replace(text, @"[|｜]?[一-鿿々]{1,12}《([ぁ-ゖァ-ヺー]{1,32})》", "$1");
        // Parenthesized furigana only when directly attached to an all-kanji token.
        text = Regex.Replace(text, @"(?<![一-鿿々])[一-鿿々]{1,5}\(([ぁ-ゖァ-ヺー]{2,14})\)", "$1");
        text = Regex.Replace(text, "何人(?=で|も|か|いる|居る)", "なんにん");
        text = Regex.Replace(text, "何日(?=も|間|目|前|後)", "なんにち");
        // Protect irregular dates from reanalysis as particles (e.g. hatsuka).
        text = Regex.Replace(text, @"(?<![0-9一二三四五六七八九十])([1-9]|1[012]|十[一二]?|[一二三四五六七八九])月(1[04]|2[04]|[1-9]|十[四]?|二十[四]?|[一二三四五六七八九])日(?!間)", m =>
        {
            string[] months = { "", "ichi", "ni", "san", "shi", "go", "roku", "shichi", "hachi", "ku", "juu", "juuichi", "juuni" };
            string[] days = { "", "tsuitachi", "futsuka", "mikka", "yokka", "itsuka", "muika",
                "nanoka", "youka", "kokonoka", "tooka" };
            int month = CalendarNumber(m.Groups[1].Value), day = CalendarNumber(m.Groups[2].Value);
            return months[month] + "gatsu " + (day <= 10 ? days[day] : day == 14 ? "juuyokka" : day == 20 ? "hatsuka" : "nijuuyokka");
        });
        // Distinguish the counter for people from ordinary numbers.
        text = Regex.Replace(text, @"(?<![0-9一二三四五六七八九十第])([12])人(?!前|称|月)", m =>
            m.Value[0] == '1' ? "ひとり" : "ふたり");
        // Minutes with gemination or a voiced nasal ending.
        text = Regex.Replace(text, @"(?<![0-9])([0-5]?\d)分(?=間|後|前|過ぎ|だけ|$)", m =>
        {
            int n;
            if (!int.TryParse(m.Groups[1].Value, out n) || n == 0) return m.Value;
            string[] minutes = { "じゅっぷん", "いっぷん", "にふん", "さんぷん", "よんぷん",
                "ごふん", "ろっぷん", "ななふん", "はっぷん", "きゅうふん" };
            string prefix = n < 20 ? "" : n < 30 ? "に" : n < 40 ? "さん" : n < 50 ? "よん" : "ご";
            return (m.Index > 0 && text[m.Index-1] == '時' ? " " : "") + prefix + (n >= 10 && n % 10 != 0 ? "じゅう" : "") + minutes[n % 10];
        });
        // Spoken clock hours use yo, shichi and ku, unlike ordinary counting.
        text = Regex.Replace(text, @"(?<![0-9一二三四五六七八九十])([01]?\d|2[0-4])時(?!間)", m =>
        {
            int hour;
            if (!int.TryParse(m.Groups[1].Value, out hour) || hour > 24) return m.Value;
            string tens = hour >= 20 ? "にじゅう" : hour >= 10 ? "じゅう" : "";
            return (hour == 0 ? "れい" : tens + ClockDigits[hour % 10]) + "じ";
        });
        text = Regex.Replace(text, "何時(?=から何時まで|から[0-9一二三四五六七八九十]+時)", "なんじ");
        text = Regex.Replace(text, "何時(?=も|か|までも|だって|の日か)", "いつ");
        text = Regex.Replace(text, "何時(?=に|まで|です|だろう|頃|半)", "なんじ");
        return text.Replace("一輪草", " いちりんそう ")
            .Replace("晴るる原", " ハルル ハラ ")
            .Replace("詠む歌や", " よむ うた や ").Trim();
    }

    // Provider readings can survive in the on-disk cache. Only repair known
    // misreadings when the corresponding Japanese context is present.
    internal static string CorrectReading(string text, string reading)
    {
        if (reading == null || string.IsNullOrEmpty(text)) return reading;
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (text.Contains("一輪草"))
            reading = Regex.Replace(reading, @"\bichirin\s*kusa\b", "ichirinsou", flags);
        if (text.Contains("晴るる原"))
            reading = Regex.Replace(reading, @"\bharuru\s*gen\b", "haruru hara", flags);
        if (text.Contains("詠む歌や"))
            reading = Regex.Replace(reading, @"\byomu\s*ka\s*ya\b", "yomu uta ya", flags);
        return reading;
    }

    // Minimize whole-line segmentation cost. Avoid taking a long prefix
    // when it strands an unknown kanji. Inflected entries absorb okurigana.
    private static int[] Segment(string text, Dictionary<string,string> map)
    {
        int[] cost = new int[text.Length + 1], length = new int[text.Length];
        for (int i = text.Length - 1; i >= 0; i--)
        {
            bool han = text[i] >= '㐀' && text[i] <= '鿿';
            cost[i] = cost[i + 1] + (han ? 40 : 1);
            if (!han) continue;
            for (int n = Math.Min(9, text.Length - i); n > 0; n--)
            {
                if (!map.ContainsKey(text.Substring(i, n))) continue;
                int candidate = cost[i + n] + (n == 1 ? 7 : 5);
                if (candidate >= cost[i]) continue;
                cost[i] = candidate;
                length[i] = n;
            }
        }
        return length;
    }

    private static string Context(string text)
    {
        text = Regex.Replace(text, "何(?=です|だ[ろっ]|の|とい[うっ])", "なん");
        text = Regex.Replace(text, "(?<![一-鿿])生(?=き[るたてなまれよ]|き$)", "い");
        text = Regex.Replace(text, "(?<![一-鿿])生(?=まれ|む|んだ)", "う");
        text = Regex.Replace(text, "(?<![一-鿿])開(?=け[るたてなま])", "あ");
        text = Regex.Replace(text, "(?<![一-鿿])行(?=っ[たて]|か[なず]|きたい|こう)", "い");
        text = Regex.Replace(text, "(?<![一-鿿])方(?=がいい|が良|へ|に向)", "ほう");
        return text;
    }

    internal static string OfflineJapanese(string text)
    {
        text = Context(ResolveJapaneseTerms(text.Normalize(NormalizationForm.FormKC)));
        // Apply productive counter, time and particle contexts before longest matching.
        text = Regex.Replace(text, @"(?<=[0-9一二三四五六七八九十])時(?=半|頃|間|に|から|まで|$)", "じ");
        text = text.Replace("何時", "なんじ").Replace("何度", "なんど").Replace("何回", "なんかい")
            .Replace("何年", "なんねん").Replace("何分", "なんぷん").Replace("何人", "なんにん");
        text = Regex.Replace(text, @"(?<![一-鿿])行(?=く|きたい|こう)", "い");
        text = text.Replace("人気者", "にんきもの").Replace("一日中", "いちにちじゅう")
            .Replace("大人", "おとな").Replace("明日も", "あした も");
        var map = Readings.Value;
        int[] tokens = Segment(text, map);
        var kana = new StringBuilder();
        bool afterWord = false;
        for (int i = 0; i < text.Length;)
        {
            // Keep okurigana in the match. A stem ending in small tsu must
            // stay attached to the next syllable for consonant doubling.
            char c = text[i];
            int length = tokens[i];
            if (length > 0)
            {
                if (kana.Length > 0 && char.IsLetterOrDigit(kana[kana.Length - 1]) &&
                    kana[kana.Length - 1] != 'っ') kana.Append(' ');
                kana.Append(map[text.Substring(i, length)]);
                afterWord = true;
                i += length;
                continue;
            }
            if (!afterWord && i > 0 && "はへ".IndexOf(c) >= 0 &&
                (text[i-1] >= 'ァ' && text[i-1] <= 'ー' ||
                 Regex.IsMatch(text.Substring(Math.Max(0, i-4), Math.Min(4, i)), "(わたし|ぼく|きみ|あなた|これ|それ|ここ|そこ|どこ|に|で|から|まで)$")))
                afterWord = true;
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
        string result = Regex.Replace(ReadKana(kana.ToString()), @"\s+", " ").Trim();
        return Regex.IsMatch(result, "[a-zA-Z]") && result != text ? result : null;
    }

    private static string AnalyzeJapanese(string input)
    {
        // Punctuation and Latin fragments are hard boundaries. Never let a
        // missing name invalidate the other phrases in a bilingual cue.
        return Regex.Replace(input, "[一-鿿々ぁ-ヺー]+", match =>
        {
            string run = match.Value;
            if (!Han(run) && !Regex.IsMatch(run, "[はへ]")) return ReadKana(run);
            string parsed = null;
            try { parsed = JapaneseAnalyzer.Read(run); }
            catch (System.IO.InvalidDataException) { }
            if (parsed != null) return parsed;
            try
            {
                string system = Japanese(run);
                if (!string.IsNullOrWhiteSpace(system) && !Han(system) &&
                    !Regex.IsMatch(system, "[ぁ-ヺ]")) return system;
            }
            catch (Exception e)
            {
                if (e is OutOfMemoryException) throw;
            }
            return OfflineJapanese(run) ?? ReadKana(run);
        });
    }

    private static string Japanese(string text)
    {
        // Only resolve ambiguous readings when the adjacent inflection is known.
        text = Context(text).Replace("明日も", "あしたも").Replace("今日も", "きょうも")
            .Replace("生きる", "いきる").Replace("生まれ", "うまれ")
            .Replace("人気者", "にんきもの");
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
            if (Han(reading))
            {
                string local = OfflineJapanese(word.DisplayText);
                if (local != null) reading = local;
            }
            if (word.DisplayText == "ー" && parts.Count > 0)
            {
                int last = parts.Count - 1;
                parts[last] = ReadKana(parts[last] + "ー");
            }
            else parts.Add(ReadKana(reading));
        }
        return Regex.Replace(string.Join(" ", parts), @"\s+", " ").Trim();
    }

    private static bool ConfirmedReading(string text, string local)
    {
        // Require independent agreement between the local result and a
        // dictionary compound, optionally followed by one grammatical particle.
        string term = text.Trim();
        if (term.Length > 2 && "はへをがもにと".IndexOf(term[term.Length - 1]) >= 0)
            term = term.Substring(0, term.Length - 1);
        if (term.Length < 2 || !Readings.Value.ContainsKey(term)) return false;
        string offline = OfflineJapanese(text);
        return offline != null && offline.Replace(" ", "") == local.Replace(" ", "");
    }

    // Exclusive UTF-16 ends in each script. Only accept a complete match,
    // allowing spaces and punctuation to differ between catalogue and local text.
    internal static int[] Align(string text, string reading)
    {
        if (string.IsNullOrEmpty(reading) || text.Length > 512 || reading.Length > 1024 ||
            !Regex.IsMatch(text, "[ぁ-ヺ一-鿿가-힣]")) return null;
        int[] ends = new int[text.Length+1];
        int pos = 0;
        bool valid = true;
        Action<int,string> consume = (end, sound) =>
        {
            foreach (char c in sound)
            {
                if (!char.IsLetterOrDigit(c)) continue;
                while (pos < reading.Length && !char.IsLetterOrDigit(reading[pos])) pos++;
                if (pos == reading.Length || char.ToLowerInvariant(c) != char.ToLowerInvariant(reading[pos++]))
                { valid = false; return; }
            }
            ends[end] = pos;
        };
        foreach (Match m in Regex.Matches(text, "[가-힣]+(?: [가-힣]+)*|[一-鿿々ぁ-ヺー]+|[A-Za-z0-9]+"))
        {
            if (Hangul(m.Value[0]))
            {
                int i = m.Index;
                Korean(m.Value, value =>
                {
                    while (i < text.Length && text[i] == ' ') i++;
                    consume(++i, value);
                });
            }
            else if (Regex.IsMatch(m.Value, "^[A-Za-z0-9]")) consume(m.Index+m.Length, m.Value);
            else if (Han(m.Value) || Regex.IsMatch(m.Value, "[はへ]"))
            {
                // Keep compounds intact when there is no reliable kanji split.
                int prev = 0;
                bool stop = false;
                if (JapaneseAnalyzer.Read(m.Value, (end, kana) =>
                {
                    string value = ReadKana((stop ? "ッ" : "") + kana);
                    stop = kana.EndsWith("ッ", StringComparison.Ordinal);
                    // A kana ending can take its own timestamp even when the
                    // analyzer groups it with an inflected kanji stem.
                    int suffix = end;
                    while (suffix > prev + 1 && m.Value[suffix-1] >= 'ぁ' && m.Value[suffix-1] <= 'ん' &&
                        "っゃゅょぁぃぅぇぉ".IndexOf(m.Value[suffix-1]) < 0) suffix--;
                    string ending = ReadKana(m.Value.Substring(suffix, end-suffix));
                    if (ending.Length > 0 && value.Length > ending.Length && value.EndsWith(ending, StringComparison.Ordinal))
                    {
                        consume(m.Index+suffix, value.Substring(0, value.Length-ending.Length));
                        for (int j = suffix; j < end; j++) consume(m.Index+j+1, ReadKana(m.Value[j].ToString()));
                    }
                    else consume(m.Index+end, value);
                    prev = end;
                }) == null) return null;
            }
            else
            {
                // Prefixes include gemination, moraic n and long vowel context.
                string all = ReadKana(m.Value);
                int used = 0;
                foreach (Match mora in Regex.Matches(m.Value, "[ぁ-ヺー][ゃゅょぁぃぅぇぉャュョァィゥェォ]?"))
                {
                    int n = mora.Index + mora.Length;
                    string prefix = ReadKana(m.Value.Substring(0, n));
                    if (prefix.Length <= used || !all.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    consume(m.Index+n, prefix.Substring(used));
                    used = prefix.Length;
                }
            }
            if (!valid) return null;
        }
        while (pos < reading.Length && !char.IsLetterOrDigit(reading[pos])) pos++;
        return pos == reading.Length ? ends : null;
    }

    private static string ComparisonKey(string reading)
    {
        string normalized = reading.ToLowerInvariant().Replace("ō", "ou").Replace("ū", "uu")
            .Replace("ā", "aa").Replace("ī", "ii").Replace("ē", "ee");
        return Regex.Replace(normalized, "[^a-z]", "");
    }

    internal static string Review(string text, string supplied, string local)
    {
        if (supplied == null) return local;
        if (string.IsNullOrWhiteSpace(supplied) || supplied.Length > 1024 ||
            Regex.IsMatch(supplied, @"[ぁ-ヺ가-힣一-鿿]|https?://|www\.", RegexOptions.IgnoreCase) ||
            !Regex.IsMatch(supplied, "[A-Za-z]")) return local;
        if (string.IsNullOrWhiteSpace(local) || Han(local)) return supplied;
        string original = CorrectReading(text, supplied);
        string a = ComparisonKey(original);
        string b = ComparisonKey(local);
        if ((a.Contains("ichinin") && b.Contains("hitori") && text.Contains("一人")) ||
            (a.Contains("ninin") && b.Contains("futari") && text.Contains("二人"))) return local;
        if (a == b)
        {
            // Some catalogs separate every mora. Change only spacing when all
            // letters agree, retaining macrons and intentional punctuation.
            if (Regex.IsMatch(original, @"^[A-Za-z ]+$") && Regex.IsMatch(local, @"^[A-Za-z ]+$") &&
                Regex.IsMatch(text, "[ぁ-ヺ가-힣一-鿿]") && !Regex.IsMatch(text, "[A-Za-z]"))
            {
                var parts = original.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int words = local.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
                if (parts.Length >= 4 && parts.Length >= 2 * words &&
                    parts.Count(p => p.Length <= 3) * 4 >= 3 * parts.Length) return local;
            }
            return original;
        }
        // Reject truncated/foreign rows. For ambiguous kanji retain plausible
        // artistic readings unless the surrounding grammar fixes the reading.
        if (a.Length * 2 < b.Length || b.Length * 2 < a.Length || !Han(text) ||
            Context(text) != text || Regex.IsMatch(text, AloneBeforeVerb) ||
            ConfirmedReading(text, local))
            return local;
        // Retain an alternative name unless two local analyses agree.
        string independent = OfflineJapanese(text);
        if (independent != null && !Han(independent) && ComparisonKey(independent) == b) return local;
        return original;
    }

    private static bool Han(string text) { return Regex.IsMatch(text, @"[\u3400-\u9fff]"); }
    internal static string ConvertLine(string text, bool japanese)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024) return null;
        string input = text.Normalize(NormalizationForm.FormKC);
        bool korean = input.Any(Hangul);
        bool kana = Regex.IsMatch(input, @"[ぁ-ヺ]");
        if (!korean && !kana && !(japanese && Han(input))) return null;
        // A Latin fragment is a hard word boundary even in unspaced mixed cues.
        if ((korean || kana || japanese) && Regex.IsMatch(input, "[A-Za-z]"))
            input = Regex.Replace(input, @"(?<=[A-Za-z])(?=[가-힣ぁ-ヺ一-鿿])|(?<=[가-힣ぁ-ヺ一-鿿])(?=[A-Za-z])", " ");
        string result = korean ? Korean(input) : input;
        if (kana || japanese && Han(input))
        {
            result = ResolveJapaneseTerms(result);
            string fallback = result;
            if (!Han(result) && !Regex.IsMatch(result, "[はへ]")) return ReadKana(result);
            try { result = AnalyzeJapanese(result); }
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
                return OfflineJapanese(fallback) ?? ReadKana(fallback);
        }
        return Han(result) || string.IsNullOrWhiteSpace(result) || result == input ? null : result;
    }
}

internal sealed partial class SyncedLyrics
{
    internal bool Romanize;
    private bool japaneseSong;
    private string readingTrack, readingText, readingSource, displayReading;
    internal int[] CurrentReadingEnds { get { return Romanize && HasPreviewLine &&
        (!SmartLanguage || !Lines[index].FilteredReading) ? Lines[index].ReadingEnds : null; } }
    internal string CurrentReading
    {
        get
        {
            if (!Romanize || !HasPreviewLine) return null;
            var row = Lines[index];
            if (row.ManualReading) return row.Reading;
            if (readingTrack != activeTrack || readingText != row.Text || readingSource != row.Reading)
            {
                readingText = row.Text;
                readingSource = row.Reading;
                readingTrack = activeTrack;
                displayReading = SavedReading(readingText) ?? (SmartLanguage && row.FilteredReading ?
                    row.SmartReading : Romanization.CorrectReading(readingText, readingSource));
            }
            return displayReading;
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

    private static Task<Tuple<string,int[]>> BackgroundReading(string text, bool japanese, string supplied)
    {
        var completion = new TaskCompletionSource<Tuple<string,int[]>>();
        if (!readingThread.Value.IsAlive || !readingQueue.TryAdd(() =>
        {
            try
            {
                string reading = Romanization.Review(text, supplied, Romanization.ConvertLine(text, japanese));
                completion.SetResult(Tuple.Create(reading, Romanization.Align(text, reading)));
            }
            catch (Exception e) { completion.SetException(e); }
        })) return null;
        return completion.Task;
    }

    // At most one request per overlay. Re-evaluate the live cue on completion
    // instead of processing stale look-ahead work after a seek or track change.
    private bool readingBusy;
    internal async void PrepareReading()
    {
        if (readingBusy || !Romanize || !HasPreviewLine || stopped) return;
        readingBusy = true;
        try
        {
            while (Romanize && HasPreviewLine && !stopped)
            {
                var rows = Lines;
                int i = index;
                while (i < rows.Count && i <= index + 5)
                {
                    var item = rows[i];
                    if (SmartLanguage && item.FilteredReading && !item.ManualReading)
                    {
                        if (!item.SmartReady) break;
                    }
                    else if (!item.ReadingChecked && (item.Reading == null || item.ReviewedSource != item.Reading)) break;
                    i++;
                }
                if (i >= rows.Count || i > index + 5) return;
                var row = rows[i];
                if (SmartLanguage && row.FilteredReading && !row.ManualReading)
                {
                    var input = row.ReadingInput;
                    if (input.Length > 0)
                    {
                        var task = BackgroundReading(input, japaneseSong, null);
                        if (task == null) { await Task.Delay(50); continue; }
                        try { row.SmartReading = (await task).Item1; }
                        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                    }
                    row.SmartReady = true;
                    readingTrack = null;
                    if (!stopped && Lines == rows && index == i && Changed != null) Changed();
                    continue;
                }
                if (StrongChinese(row.Text)) { row.ReadingChecked = true; continue; }
                string supplied = row.Reading;
                var pending = BackgroundReading(row.Text, japaneseSong, supplied);
                if (pending == null) { await Task.Delay(50); continue; }
                row.ReadingChecked = supplied == null;
                try
                {
                    var result = await pending;
                    string generated = result.Item1;
                    if (row.Reading != supplied) continue;
                    row.ReadingEnds = result.Item2;
                    row.Reading = generated;
                    row.ReadingChecked = supplied == null || supplied != generated;
                    row.ReviewedSource = generated;
                }
                catch (Exception e)
                {
                    row.ReviewedSource = supplied;
                    System.Diagnostics.Debug.WriteLine(e.GetType().Name);
                }
                if (!stopped && Romanize && Lines == rows && index == i && (supplied != row.Reading || row.ReadingEnds != null) && Changed != null)
                    Changed();
            }
        }
        finally { readingBusy = false; }
    }
}
