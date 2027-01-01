using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed partial class SyncedLyrics
{
    // Persisted indices. Zero on a loaded row means the user imported an LRC.
    internal const int Automatic = 0, Lrclib = 1, NetEase = 2, QQMusic = 3, Kugou = 4;
    internal static readonly string[] Providers = { "自動", "LRCLIB", "網易雲音樂", "QQ 音樂", "酷狗音樂" };
    internal const int OriginalOnly = 0, ExistingTranslation = 1, OnlineTranslation = 2;
    internal int Provider, Translation;
    // Visible lyric rows: 1, 3 or 5, always centred on the current line.
    internal static readonly int[] RowChoices = { 1, 3, 5 };
    private int rowCount = 3;
    internal int RowCount
    {
        get { return rowCount; }
        set { rowCount = value == 1 || value == 5 ? value : 3; }
    }
    internal bool Single
    {
        get { return rowCount == 1; }
        set { rowCount = value ? 1 : 3; }
    }

    internal void ReloadLyrics()
    {
        cache.Clear();
        Resync();
        SetTrack(latestTrack, null);
    }

    private static object Field(object item, params string[] keys)
    {
        foreach (string key in keys)
        {
            var map = item as Dictionary<string, object>;
            if (map == null || !map.TryGetValue(key, out item)) return null;
        }
        return item;
    }

    private static string Str(object item, params string[] keys)
    {
        return Convert.ToString(Field(item, keys), CultureInfo.InvariantCulture) ?? "";
    }

    private static object[] Items(object item, params string[] keys)
    {
        return Field(item, keys) as object[] ?? new object[0];
    }

    private static string Escape(string value) { return Uri.EscapeDataString(value); }

    internal delegate object Request(string url, CancellationToken token, string referer = null, object post = null);

    private static object Json(string url, CancellationToken token, string referer = null, object post = null)
    {
        token.ThrowIfCancellationRequested();
        var serializer = new JavaScriptSerializer { MaxJsonLength = 2097152 };
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.AllowAutoRedirect = false;
        req.UserAgent = "SpotifyLyricsOverlay/" + OverlayRelease.CurrentVersion;
        req.Timeout = req.ReadWriteTimeout = 4500;
        req.Referer = referer;
        req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        using (token.Register(req.Abort))
        {
            if (post != null)
            {
                bool form = post is string;
                var data = Encoding.UTF8.GetBytes(form ? (string)post : serializer.Serialize(post));
                req.Method = "POST";
                req.ContentType = form ? "application/x-www-form-urlencoded" : "application/json";
                req.ContentLength = data.Length;
                using (var output = req.GetRequestStream()) output.Write(data, 0, data.Length);
            }
            using (var response = (HttpWebResponse)req.GetResponse())
            using (var input = response.GetResponseStream())
            using (var buffer = new MemoryStream())
            {
                if (response.StatusCode != HttpStatusCode.OK || input == null)
                    throw new InvalidDataException("無法取得歌詞服務回應。");
                byte[] bytes = new byte[8192];
                int count;
                while ((count = input.Read(bytes, 0, bytes.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (buffer.Length + count > serializer.MaxJsonLength) throw new InvalidDataException();
                    buffer.Write(bytes, 0, count);
                }
                return serializer.DeserializeObject(Encoding.UTF8.GetString(buffer.ToArray()));
            }
        }
    }

    private static object QQ(Request send, string module, string method, object args, CancellationToken token)
    {
        var data = send("https://u.y.qq.com/cgi-bin/musicu.fcg", token, "https://y.qq.com/",
            new { comm = new { ct = 19, cv = 1845 }, req = new { module, method, param = args } });
        return Field(data, "req", "data");
    }

    // "[language:BASE64]" holds JSON: content[] with type 1 = translation, whose
    // lyricContent has one entry per timed "[start,length]" line, in order. If the
    // counts differ the translation is dropped instead of being shifted.
    internal static List<Line> KrcTranslation(string krc)
    {
        if (string.IsNullOrEmpty(krc)) return null;
        var starts = new List<double>();
        string language = null;
        foreach (string raw in krc.Split('\n'))
        {
            string entry = raw.Trim();
            if (entry.StartsWith("[language:", StringComparison.OrdinalIgnoreCase) && entry.EndsWith("]"))
                language = entry.Substring(10, entry.Length - 11);
            Match head = YrcLine.Match(entry);
            if (head.Success && head.Length < entry.Length)
                starts.Add(int.Parse(head.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0);
        }
        if (language == null || language.Length > 1024 * 1024) return null;
        object data;
        try { data = new JavaScriptSerializer { MaxJsonLength = 2097152 }.DeserializeObject(Decode64(language)); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (FormatException) { return null; }
        foreach (object part in Items(data, "content"))
        {
            if (Str(part, "type") != "1") continue;
            object[] rows = Items(part, "lyricContent");
            if (rows.Length != starts.Count) return null;
            var result = new List<Line>();
            for (int i = 0; i < rows.Length; i++)
            {
                var words = rows[i] as object[];
                string text = words == null ? "" : string.Concat(words.Select(w => Convert.ToString(w, CultureInfo.InvariantCulture))).Trim();
                if (text.Length > 0 && text != "//") result.Add(new Line { Seconds = starts[i], Text = text });
            }
            return result;
        }
        return null;
    }

    private static string Decode64(string value)
    {
        return value.StartsWith("[", StringComparison.Ordinal) ? value :
            Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private static object[] SearchCatalog(int source, string query, CancellationToken token, Request send)
    {
        if (source == NetEase)
            return Items(send("https://music.163.com/api/cloudsearch/pc", token, "https://music.163.com/",
                "type=1&limit=12&offset=0&s=" + Escape(query)), "result", "songs");
        if (source == QQMusic)
            return Items(QQ(send, "music.search.SearchCgiService", "DoSearchForQQMusicDesktop",
                new { num_per_page = 12, page_num = 1, query, search_type = 0 }, token), "body", "song", "list");
        return Items(send("https://mobiles.kugou.com/api/v3/search/song?format=json&page=1&pagesize=12&keyword=" +
            Escape(query), token), "data", "info");
    }

    private static double Duration(int source, object song)
    {
        string key = source == NetEase ? "dt" : source == QQMusic ? "interval" : "duration";
        double duration;
        if (!double.TryParse(Str(song, key), NumberStyles.Float, CultureInfo.InvariantCulture, out duration) ||
            !(duration > 0) || double.IsInfinity(duration)) return 0;
        return source == NetEase ? duration / 1000 : duration;
    }

    private static IEnumerable<string> CatalogArtists(int source, object song)
    {
        return source == Kugou ? Str(song, "singername").Split('、', '&') :
            Items(song, source == NetEase ? "ar" : "singer").Select(a => Str(a, "name"));
    }

    private static bool SameTitle(int source, object song, Track track)
    {
        string title = Str(song, source == Kugou ? "songname" : "name");
        return SameRecordingTitle(track.Title, title, track.Artist, track.Length);
    }

    internal static double RecordingDistance(int source, object song, Track track)
    {
        string album = source == Kugou ? Str(song, "album_name") :
            Str(song, source == NetEase ? "al" : "album", "name");
        double distance = Math.Abs(Duration(source, song) - track.Length);
        // Album agreement may break a near tie, never override a materially different duration.
        if (!string.IsNullOrWhiteSpace(track.Album) && !string.IsNullOrWhiteSpace(album) &&
            NormalizeMetadata(album) == NormalizeMetadata(track.Album)) distance -= .8;
        return distance;
    }

    private static bool Matches(int source, object song, Track track, string artist)
    {
        if (!SameTitle(source, song, track)) return false;
        // A manual search may leave the artist empty; then the title and length decide.
        if (ArtistKey(artist).Length > 0 && !CatalogArtists(source, song).Any(a => ArtistKey(a) == ArtistKey(artist) ||
            ArtistKey(ArtistSeparator.Split(a ?? "")[0]) == ArtistKey(artist)))
            return false;
        return track.Length <= 0 || Math.Abs(track.Length - Duration(source, song)) <= 3;
    }

    // Players may romanise a name the catalog writes in its own script, e.g.
    // "Fujii Kaze" / 藤井風. Accept such a result only with the same title, a length
    // within two seconds, a name in a different script, and a single such artist
    // among the results; anything ambiguous is left alone.
    internal static List<object> CrossScriptMatches(int source, IEnumerable<object> found, Track track, string artist)
    {
        var none = new List<object>();
        string script = NameScript(NormalizeMetadata(artist));
        if (track.Length <= 0 || script == null) return none;
        var close = found.Where(song => SameTitle(source, song, track) &&
            Math.Abs(Duration(source, song) - track.Length) <= 2 &&
            CatalogArtists(source, song).Any() &&
            CatalogArtists(source, song).All(a => NameScript(NormalizeMetadata(a)) != null &&
                NameScript(NormalizeMetadata(a)) != script)).ToList();
        var names = close.Select(song => string.Join("/", CatalogArtists(source, song).Select(ArtistKey).OrderBy(a => a)))
            .Distinct().ToList();
        if (LocalArtist(ArtistKey(artist)) != null &&
            !close.Any(song => CatalogArtists(source, song).Any(a => ArtistKey(a) == ArtistKey(artist)))) return none;
        return names.Count == 1 ? close.OrderBy(song => Math.Abs(Duration(source, song) - track.Length)).ToList() : none;
    }

    private static List<Line> ReadSong(int source, object song, string query, CancellationToken token, Request send,
        Action<List<Line>> preview)
    {
        string original, translation = "", timed = "", reading = "", krc = null, download = null;
        if (source == NetEase)
        {
            object data = send("https://music.163.com/api/song/lyric?lv=1&tv=1&yv=1&rv=1&id=" + Escape(Str(song, "id")),
                token, "https://music.163.com/");
            original = Str(data, "lrc", "lyric");
            timed = Str(data, "yrc", "lyric");
            translation = Str(data, "tlyric", "lyric");
            reading = Str(data, "romalrc", "lyric");
        }
        else if (source == QQMusic)
        {
            const string module = "music.musichallSong.PlayLyricInfo";
            const string method = "GetPlayLyricInfo";
            string mid = Str(song, "mid");
            if (mid.Length == 0) return null;
            object data = QQ(send, module, method,
                new { songMID = mid, songID = 0, trans = 1, qrc = 0, roma = 1 }, token);
            if (Str(data, "lyric").Length == 0 && data != null)
                data = QQ(send, module, method, new { songMID = mid, songID = 0 }, token);
            original = Decode64(Str(data, "lyric"));
            try { reading = Decode64(Str(data, "roma")); }
            catch (FormatException) { reading = ""; }
            try { translation = Decode64(Str(data, "trans")); }
            catch (FormatException) { } // A broken translation should not suppress the original.
        }
        else
        {
            string hash = Str(song, "hash");
            if (hash.Length == 0) return null;
            object candidate = Items(send("https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword=" +
                Escape(query) + "&hash=" + Escape(hash), token), "candidates").FirstOrDefault();
            if (candidate == null) return null;
            download = "https://lyrics.kugou.com/download?ver=1&client=pc&charset=utf8&id=" +
                Escape(Str(candidate, "id")) + "&accesskey=" + Escape(Str(candidate, "accesskey"));
            original = Decode64(Str(send(download + "&fmt=lrc", token), "content"));
        }
        var lines = Parse(original);
        if (lines == null) return null;
        lines.RemoveAll(x => x.Seconds < 12 && Regex.IsMatch(x.Text,
            @"^(作词|作詞|作曲|编曲|編曲|翻译|翻譯|制作人|製作人|混音)\s*[:：]"));
        if (!lines.Any(x => x.Text.Length > 0)) return null;
        AttachTranslations(lines, Parse(translation));
        if (!string.IsNullOrWhiteSpace(reading)) AttachReadings(lines, Parse(reading));
        if (timed.Length > 0) AttachYrc(lines, timed);
        if (download != null)
        {
            if (preview != null) preview(lines);
            // KRC carries per-word timing from the same recording. It is optional.
            try { krc = DecodeKrc(Convert.FromBase64String(Str(send(download + "&fmt=krc", token), "content"))); }
            catch (FormatException) { krc = null; }
            catch (WebException) { krc = null; }
            catch (InvalidDataException) { krc = null; }
            catch (IOException) { krc = null; }
            token.ThrowIfCancellationRequested();
        }
        if (krc != null)
        {
            AttachKrc(lines, krc);
            // Kugou ships its translation inside the KRC file, one entry per timed line.
            if (!lines.Any(x => x.Chinese != null)) AttachTranslations(lines, KrcTranslation(krc));
        }
        return lines;
    }

    // skip > 0 asks for a later search result of the same catalog ("換一個歌詞版本").
    internal static List<Line> ProviderLyrics(int source, Track track, CancellationToken token, Request send = null,
        int skip = 0, Action<List<Line>> preview = null, bool japaneseOriginal = false, Action rejected = null)
    {
        token.ThrowIfCancellationRequested();
        if (source == Lrclib) return skip > 0 ? null : Download(track, token);
        if (send == null) send = Json;
        string artist = ArtistSeparator.Split(track.Artist)[0].Trim();
        string lead = ArtistKey(artist);
        string title = CatalogTitle(track.Title, artist);
        string query = title + " " + (lead == "sakanaction" ? "サカナクション" : artist);
        // Japanese titles keep their kanji; Chinese ones are searched in Simplified.
        bool japaneseTitle = japaneseOriginal || JapaneseArtist(artist) || (lead == "eve" && title == "廻廻奇譚");
        if (!ContainsKana(query) && !japaneseTitle) query = Simplified(query);
        var found = SearchCatalog(source, query, token, send).ToList();
        bool retried = false;
        string alternate = LocalArtist(lead);
        if (!found.Any(x => Matches(source, x, track, artist)) &&
            (alternate != null || (title != track.Title && japaneseTitle) ||
                Regex.IsMatch(track.Title, @"(Korean|Japanese|English|Chinese) Ver", RegexOptions.IgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            string retryTitle = Regex.Replace(track.Title, @"\s*[-(]?\s*(Korean|Japanese|English|Chinese) Ver(?:sion)?\.?\)?$", "", RegexOptions.IgnoreCase);
            string retry = retryTitle + " " + (alternate == artist ? lead : alternate ?? artist);
            if (lead == "taeyeon" && SongKey(track.Title, artist) == "사계") retry = "Four Seasons TAEYEON";
            if (lead == "taeyeon" && SongKey(track.Title, artist) == "불티") retry = "Spark TAEYEON";
            if (retry != query)
            {
                retried = true;
                var extra = SearchCatalog(source, retry, token, send);
                if (extra.Any(x => Matches(source, x, track, artist)))
                {
                    query = retry;
                    found = extra.ToList();
                }
            }
        }
        var matched = found.Where(song => Matches(source, song, track, artist))
            .OrderBy(song => RecordingDistance(source, song, track)).ToList();
        if (matched.Count == 0) matched = CrossScriptMatches(source, found, track, artist);
        // One extra catalog request at most. A title-only result cannot
        // use the looser unique-cross-script heuristic of an artist query.
        if (matched.Count == 0 && skip == 0 && !retried && track.Length > 0 && lead.Length > 0)
        {
            string relaxed = DiscoveryTitle(title);
            if (relaxed != null)
            {
                token.ThrowIfCancellationRequested();
                query = relaxed;
                var extra = SearchCatalog(source, query, token, send).ToList();
                token.ThrowIfCancellationRequested();
                var eligible = extra.Where(song => SameTitle(source, song, track) &&
                    Math.Abs(Duration(source, song) - track.Length) <= 2 &&
                    CatalogArtists(source, song).Any(a => DiscoveryArtist(artist, a))).ToList();
                if (eligible.Select(song => string.Join("/", CatalogArtists(source, song).Select(ArtistKey).OrderBy(a => a)))
                    .Distinct().Count() == 1)
                    matched = eligible.OrderBy(song => RecordingDistance(source, song, track)).ToList();
                if (extra.Count > 0 && matched.Count == 0 && rejected != null) rejected();
            }
        }
        if (matched.Count == 0 && found.Count > 0 && rejected != null) rejected();
        var candidates = matched.Skip(skip).Take(2);
        foreach (var song in candidates)
        {
            token.ThrowIfCancellationRequested();
            var rows = ReadSong(source, song, query, token, send, lines =>
            {
                if (preview != null && (track.Length <= 0 || lines.Last().Seconds <= track.Length + 3))
                {
                    foreach (var line in lines) line.RecordingLength = Duration(source, song);
                    preview(lines);
                }
            });
            if (rows != null && (track.Length <= 0 || rows.Last().Seconds <= track.Length + 3))
            {
                if (japaneseOriginal && LatinSubstitute(rows)) continue;
                double length = Duration(source, song);
                foreach (var row in rows) row.RecordingLength = length;
                return rows;
            }
        }
        return null;
    }

    internal static void AttachReadings(List<Line> lines, List<Line> readings)
    {
        if (readings == null || !lines.Any(x => ContainsKana(x.Text) || Regex.IsMatch(x.Text, "[가-힣]"))) return;
        foreach (var line in lines)
        {
            int i = PairedCue(line, lines, readings);
            if (i < 0) continue;
            string value = CleanExtra(readings[i].Text.Trim());
            if (!string.IsNullOrEmpty(value) && value.Length <= 1024 && Regex.IsMatch(value, "[a-zA-Z]") &&
                !ContainsHan(value) && !ContainsKana(value) && !Regex.IsMatch(value, "[가-힣]") &&
                (ContainsHan(line.Text) || ContainsKana(line.Text) || Regex.IsMatch(line.Text, "[가-힣]")))
                line.Reading = value;
        }
    }

    private static string Compact(string text)
    {
        return NormalizeMetadata(text).Replace(" ", "");
    }

    // Only split a cue when an independently timed pair matches the original words in order.
    // Keep the anchor of the first and the exact timestamp of the second from the same recording.
    internal static List<Line> Refine(List<Line> primary, List<Line> alternate)
    {
        if (alternate == null) return primary;
        var result = new List<Line>();
        for (int i = 0; i < primary.Count; i++)
        {
            var row = primary[i];
            double end = i + 1 < primary.Count ? primary[i + 1].Seconds : row.Seconds + 18;
            int start = FindLine(alternate, row.Seconds + 0.65);
            if (start >= 0 && start + 1 < alternate.Count && Math.Abs(alternate[start].Seconds - row.Seconds) <= 0.65)
            {
                Line first = alternate[start], second = alternate[start + 1];
                if ((result.Count == 0 || first.Seconds > result.Last().Seconds) &&
                    second.Seconds < end - 0.2 && second.Seconds - first.Seconds >= 0.6 &&
                    Compact(first.Text).Length > 0 && Compact(second.Text).Length > 0 &&
                    Compact(first.Text + second.Text) == Compact(row.Text))
                {
                    result.Add(first);
                    result.Add(second);
                    continue;
                }
            }
            result.Add(row);
        }
        return result.Count == primary.Count ? primary : result;
    }

    private static List<Line> ImproveTiming(List<Line> rows, Track track, CancellationToken token, CatalogBatch batch)
    {
        if (rows[0].Source == Kugou || !rows.Where((row, i) => row.Text.Length >= 8 &&
            (i + 1 < rows.Count ? rows[i + 1].Seconds : track.Length) - row.Seconds >= 7).Any()) return rows;
        try { return Refine(rows, batch.Read(Kugou, token)); }
        catch (IOException) { return rows; }
    }

    internal static readonly int[] AutomaticOrder = { Kugou, NetEase, QQMusic, Lrclib };
    internal int[] SourceOrder = AutomaticOrder;
    internal static int[] ParseOrder(string value)
    {
        if (value == null || value.Length != 4) return AutomaticOrder;
        int[] order = value.Select(c => c - '0').ToArray();
        return order.Distinct().Count() == 4 && order.All(i => i >= 1 && i <= 4) ? order : AutomaticOrder;
    }

    internal void ChangeOrder(int[] order)
    {
        SourceOrder = ParseOrder(string.Join("", order));
        if (Provider != Automatic) return;
        lock (variants) variants.Clear();
        ReloadLyrics();
    }

    // Version 0 is the usual choice. Later versions are the other catalogs that
    // returned lyrics, in the automatic order; null once they run out.
    internal static List<Line> SelectVariant(int provider, int translation, Func<int, List<Line>> fetch, int variant, int[] priority = null)
    {
        if (variant <= 0) return SelectLyrics(provider, translation, fetch, priority);
        var seen = new Dictionary<int, List<Line>>();
        Func<int, List<Line>> once = id =>
        {
            List<Line> rows;
            if (!seen.TryGetValue(id, out rows)) { rows = fetch(id); seen[id] = rows; }
            return rows;
        };
        var first = SelectLyrics(provider, translation, once, priority);
        if (first == null) return null;
        var others = new List<List<Line>>();
        foreach (int id in priority ?? AutomaticOrder)
        {
            List<Line> rows;
            try { rows = once(id); }
            catch (WebException) { continue; }
            catch (IOException) { continue; }
            if (rows != null && rows != first) others.Add(rows);
        }
        return variant - 1 < others.Count ? others[variant - 1] : null;
    }

    internal static List<Line> SelectLyrics(int provider, int translation, Func<int, List<Line>> fetch, int[] priority = null, double duration = 0)
    {
        if (provider != Automatic) return fetch(provider);
        // Measured on 2026-12-25: Kugou had word timing for every sampled song and the
        // most translations, NetEase the next most translations, LRCLIB the least.
        var order = priority ?? AutomaticOrder;
        List<Line> original = null;
        double bestCoverage = -1;
        Exception failure = null;
        foreach (int source in order)
        {
            try
            {
                var rows = fetch(source);
                if (rows == null) continue;
                // Chinese lyrics need no translation, so they never wait for another catalog.
                if (Preferred(rows, translation)) return rows;
                double coverage = TranslationShare(rows);
                if (coverage > bestCoverage || (coverage == bestCoverage && RecordingScore(rows, duration) > RecordingScore(original, duration)))
                {
                    original = rows;
                    bestCoverage = coverage;
                }
            }
            catch (WebException ex) { failure = ex; }
            catch (IOException ex) { failure = ex; }
        }
        if (original == null && failure != null) throw failure;
        return original;
    }

    internal static double TranslationShare(List<Line> rows)
    {
        int sung = 0, translated = 0;
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            sung++;
            if (!string.IsNullOrWhiteSpace(row.Chinese)) translated++;
        }
        return sung == 0 ? 0 : (double)translated / sung;
    }

    private static bool Preferred(List<Line> rows, int translation)
    {
        return translation == OriginalOnly || ChineseLyrics(rows) ||
            TranslationShare(rows) >= (rows.Count <= 2 ? 0.5 : 0.9);
    }

    // Launch LRCLIB for a quick first frame. Final selection still uses
    // AutomaticOrder and QQ fills a free slot only when a fallback is needed.
    internal static List<Line> FastSelection(int translation, CancellationToken token,
        Func<int, CancellationToken, List<Line>> fetch, Action<int, List<Line>> preview,
        bool readings = false, bool timing = false, int[] priority = null, double duration = 0,
        bool quality = false, bool japanese = false, bool preferOriginal = false)
    {
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var ct = stop.Token;
            Func<int, Task<List<Line>>> start = id => Task.Run(() =>
            {
                var rows = fetch(id, ct);
                if (rows != null && !ct.IsCancellationRequested) preview(id, rows);
                return rows;
            }, ct);
            var jobs = new Dictionary<int, Task<List<Line>>>();
            try
            {
                bool custom = priority != null && !priority.SequenceEqual(AutomaticOrder);
                var initial = custom ? priority.Take(3).ToArray() : new[] { Kugou, NetEase, Lrclib };
                foreach (int source in initial) jobs[source] = start(source);
                var selected = SelectLyrics(Automatic, translation, id =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!custom && id == Kugou)
                    {
                        // A slow Kugou request must not block QQ after a NetEase miss.
                        var other = jobs[NetEase];
                        var quick = jobs[Lrclib];
                        int first = Task.WaitAny(new Task[] { jobs[Kugou], other, quick }, ct);
                        // Hedge only after a slot is free and both primary sources are slow.
                        if (first == 2 && quick.Status == TaskStatus.RanToCompletion && quick.Result == null &&
                            Task.WaitAny(new Task[] { jobs[Kugou], other }, 90, ct) == -1)
                            jobs[QQMusic] = start(QQMusic);
                        else if (first == 2) Task.WaitAny(new Task[] { jobs[Kugou], other }, ct);
                        // A Kugou miss also frees a slot. Allow NetEase a short head start.
                        if (!jobs.ContainsKey(QQMusic) && jobs[Kugou].Status == TaskStatus.RanToCompletion &&
                            jobs[Kugou].Result == null && !other.IsCompleted &&
                            Task.WaitAny(new Task[] { other }, 90, ct) == -1)
                            jobs[QQMusic] = start(QQMusic);
                        if (!jobs.ContainsKey(QQMusic) && !jobs[Kugou].IsCompleted && (other.Status != TaskStatus.RanToCompletion ||
                            other.Result == null || !Preferred(other.Result, translation)))
                            jobs[QQMusic] = start(QQMusic);
                    }
                    if (!jobs.ContainsKey(id)) jobs[id] = start(id);
                    var job = jobs[id];
                    if (!job.IsCompleted) Task.WaitAny(new Task[] { job }, ct);
                    return job.GetAwaiter().GetResult();
                }, priority, duration);
                token.ThrowIfCancellationRequested();
                // First frame already published. Allow a bounded grace period for
                // matching extras, never a second round of network requests.
                if (selected != null && ((timing && TimedShare(selected) < 0.9) ||
                    (readings && selected.Any(x => x.Reading == null && (ContainsKana(x.Text) || Regex.IsMatch(x.Text, "[가-힣]")))) ||
                    (translation != OriginalOnly && !ChineseLyrics(selected) && TranslationShare(selected) < 1)))
                {
                    var pending = jobs.Where(pair => pair.Key != Lrclib && !pair.Value.IsCompleted)
                        .Select(pair => (Task)pair.Value).ToList();
                    var budget = System.Diagnostics.Stopwatch.StartNew();
                    while (pending.Count > 0 && budget.ElapsedMilliseconds < 350)
                    {
                        int done = Task.WaitAny(pending.ToArray(), Math.Max(0, 350 - (int)budget.ElapsedMilliseconds), ct);
                        if (done < 0) break;
                        pending.RemoveAt(done);
                    }
                }
                // Use only finished results from this request. Do not wait for more providers.
                var completed = (priority ?? AutomaticOrder).Where(id => jobs.ContainsKey(id) &&
                    jobs[id].Status == TaskStatus.RanToCompletion).ToArray();
                if (quality && !custom && selected != null)
                {
                    var candidates = completed.Select(id => jobs[id].Result).Where(x => x != null && x.Count > 0).ToList();
                    selected = ChooseQuality(selected, candidates, duration, translation, japanese);
                    token.ThrowIfCancellationRequested();
                }
                if (preferOriginal && !custom && selected != null)
                {
                    foreach (int id in completed)
                    {
                        var other = jobs[id].Result;
                        if (!MatchesSideField(selected, other, duration)) continue;
                        selected = other;
                        break;
                    }
                }
                double correction = ConsensusOffset(selected, completed.Select(id => jobs[id].Result));
                foreach (int id in completed)
                    if (jobs.ContainsKey(id) && jobs[id].Status == TaskStatus.RanToCompletion)
                    {
                        var other = jobs[id].Result;
                        MatchTiming(selected, other);
                        FillExtras(selected, other, translation != OriginalOnly);
                    }
                if (!custom && completed.Length >= 3 && FitSegments(selected, completed.Select(id => jobs[id].Result), duration))
                    return selected;
                if (correction != 0 && !selected.Any(x => x.Words != null))
                    foreach (var row in selected) row.AutomaticOffset = correction;
                else if (correction == 0 && !custom && completed.Length >= 3)
                    FitDrift(selected, completed.Select(id => jobs[id].Result), duration);
                return selected;
            }
            finally
            {
                stop.Cancel();
                // WinHTTP may still be in a blocking read. Its provider slot
                // stays occupied, but the next song can use the other catalogs.
                foreach (var job in jobs.Values)
                    job.ContinueWith(t => { t.Exception.Handle(e => true); },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    // Only recording-level evidence can exclude a fluent Latin-only candidate.
    // An unrelated album, an artist's origin and a title's script are not evidence.
    private static bool RequiresNativeScript(Track track)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Title)) return false;
        string title = SongKey(track.Title, track.Artist);
        const string version = @" (?:japanese|korean|chinese) version$";
        if (Regex.IsMatch(title, version)) return true;
        if (title.EndsWith(" english version", StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(track.Album) && track.Length > 0)
        {
            string album = SongKey(track.Album, track.Artist);
            if (Regex.IsMatch(album, version) && Regex.Replace(album, version, "") == title) return true;
        }
        return JapaneseOriginal(track);
    }

    private static bool Substitute(List<Line> rows, bool native)
    {
        return rows != null && ((native && LatinSubstitute(rows)) || ReadingOnly(rows));
    }

    // Use only already completed, metadata-matched recordings. A different script
    // alone says nothing: the selected text must match the other provider's side field.
    internal static bool MatchesSideField(List<Line> selected, List<Line> original, double duration)
    {
        if (duration <= 0 || original == null || selected == null || selected == original || original.Count < 3 ||
            selected.Count < 3 || !(original[0].RecordingLength > 0 && selected[0].RecordingLength > 0) ||
            Math.Abs(original[0].RecordingLength - duration) > 1 ||
            Math.Abs(selected[0].RecordingLength - duration) > 1 ||
            Math.Abs(original[0].RecordingLength - selected[0].RecordingLength) > 0.5) return false;
        var evidence = new HashSet<string>();
        int checkedRows = 0, paired = 0;
        foreach (var row in selected.Take(16))
        {
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            checkedRows++;
            int i = PairedCue(row, selected, original);
            if (i < 0) continue;
            var main = original[i];
            if (string.IsNullOrEmpty(main.Reading) && string.IsNullOrEmpty(main.Chinese)) continue;
            string text = Compact(row.Text);
            if (text.Length < 3 || text == Compact(main.Text)) continue;
            if (text != Compact(main.Reading) && text != Compact(main.Chinese)) continue;
            evidence.Add(text);
            paired++;
        }
        return evidence.Count >= 3 && paired * 5 >= checkedRows * 4;
    }

    private bool DefaultOriginal(Track track)
    {
        return Provider == Automatic && track.Identity == null && SourceOrder.SequenceEqual(AutomaticOrder);
    }

    internal List<Line> Fetch(Track track, CancellationToken token, Action<List<Line>> publish, CatalogBatch batch)
    {
        string key = track.Identity ?? track.Key;
        int variant = VariantFor(key);
        if (Provider == Automatic && variant == 0)
        {
            bool preferOriginal = DefaultOriginal(track);
            bool native = preferOriginal && RequiresNativeScript(track);
            Func<List<Line>, List<Line>> qualify = lines =>
            {
                var clean = StripCredits(lines, track);
                if (clean == null || !clean.Any(row => !string.IsNullOrWhiteSpace(row.Text))) return null;
                return preferOriginal && Substitute(clean, native) ? null : clean;
            };
            int shown = 0;
            Action<int, List<Line>> preview = (source, lines) =>
            {
                if (lines == null || token.IsCancellationRequested || Volatile.Read(ref shown) != 0) return;
                // KRC and MatchTiming can still mutate the provider's rows.
                var snapshot = lines.Select(x => new Line { Source = source, Text = x.Text,
                    Seconds = x.Seconds, Chinese = x.Chinese, Reading = x.Reading, RecordingLength = x.RecordingLength, Words = x.Words }).ToList();
                var clean = qualify(snapshot);
                if (clean != null && clean.Count > 0 && Interlocked.CompareExchange(ref shown, 1, 0) == 0)
                    publish(clean);
            };
            var best = FastSelection(Translation, token, (id, ct) =>
            {
                var candidate = batch.Read(id, ct, lines => preview(id, lines));
                return qualify(candidate);
            }, preview, Romanize, Karaoke, SourceOrder, track.Length,
                QualitySelection && track.Identity == null && offset == 0, JapaneseArtist(track.Artist), preferOriginal);
            return best;
        }
        // Manual Kugou can publish its validated LRC before the optional KRC.
        if (Provider == Kugou && variant == 0)
        {
            var manual = batch.Read(Kugou, token, lines =>
            {
                token.ThrowIfCancellationRequested();
                var copy = lines.Select(x => new Line { Source = Kugou, Text = x.Text,
                    Seconds = x.Seconds, Chinese = x.Chinese, Reading = x.Reading, RecordingLength = x.RecordingLength, Words = x.Words }).ToList();
                var clean = StripCredits(copy, track);
                if (clean != null && clean.Count > 0) publish(clean);
            });
            return StripCredits(manual, track);
        }
        var rows = FetchVariant(batch, token, variant);
        if (rows == null && variant > 0)
        {
            // A late miss must not clear a more recent user choice.
            token.ThrowIfCancellationRequested();
            lock (variants)
            {
                if (VariantFor(key) != variant) return null;
                RememberVariant(key, 0);
            }
            rows = FetchVariant(batch, token, 0);
        }
        return StripCredits(rows, track);
    }

    // A manual source only ever offers its own later search results.
    private List<Line> FetchVariant(CatalogBatch batch, CancellationToken token, int variant)
    {
        if (Provider != Automatic) return batch.Read(Provider, token, null, variant);
        List<Line> netease = null;
        var rows = SelectVariant(Provider, Translation, id =>
        {
            var result = batch.Read(id, token);
            if (id == NetEase) netease = result;
            return result;
        }, variant, SourceOrder);
        // The translation search may already have visited NetEase.
        MatchTiming(rows, netease);
        FillExtras(rows, netease, Translation != OriginalOnly);
        return rows;
    }

    // One batch per song request, never shared across edits, skips or imports.
    // Lazy also coalesces parallel word timing and line refinement lookups.
    internal sealed class CatalogBatch
    {
        private readonly Dictionary<int, Lazy<List<Line>>> results = new Dictionary<int, Lazy<List<Line>>>();
        private readonly Func<int, CancellationToken, Action<List<Line>>, int, List<Line>> fetch;

        internal CatalogBatch(Func<int, CancellationToken, Action<List<Line>>, int, List<Line>> fetch)
        {
            this.fetch = fetch;
        }

        internal List<Line> Read(int id, CancellationToken token, Action<List<Line>> preview = null, int skip = 0)
        {
            token.ThrowIfCancellationRequested();
            if (skip != 0) return fetch(id, token, preview, skip);
            Lazy<List<Line>> entry;
            lock (results)
            {
                if (!results.TryGetValue(id, out entry))
                    results[id] = entry = new Lazy<List<Line>>(() => fetch(id, token, preview, 0));
            }
            try { return entry.Value; }
            catch (OperationCanceledException)
            {
                // Optional timing may still need a canceled speculative result.
                if (token.IsCancellationRequested) throw;
                lock (results)
                {
                    Lazy<List<Line>> current;
                    if (results.TryGetValue(id, out current) && current == entry) results.Remove(id);
                }
                return Read(id, token, preview);
            }
        }
    }

    private int[] outageCount = new int[Providers.Length];
    private double[] serviceCosts = new double[Providers.Length];
    private DateTime[] cooldowns = new DateTime[Providers.Length];
    private SemaphoreSlim[] slots = Providers.Select(x => new SemaphoreSlim(2, 2)).ToArray();

    internal DateTime BlockedUntil(int id)
    {
        lock (cooldowns)
        {
            if (id != Automatic || download != null) return cooldowns[id];
            return AutomaticOrder.Min(source => cooldowns[source]);
        }
    }

    internal void RecordFailure(int id, WebException error)
    {
        var status = error as RequestStatusException;
        var response = error.Response as HttpWebResponse;
        int code = status != null ? (int)status.StatusCode : response == null ? 0 : (int)response.StatusCode;
        string after = status != null ? status.RetryAfter : response == null ? null : response.Headers["Retry-After"];
        DateTime now = DateTime.UtcNow;
        DateTime until;
        if (code == 429 || !string.IsNullOrEmpty(after)) until = RetryUntil(after, now);
        else if (error.Status == WebExceptionStatus.Timeout || error.Status == WebExceptionStatus.ConnectFailure ||
            error.Status == WebExceptionStatus.NameResolutionFailure || code >= 500)
        {
            lock (cooldowns)
            {
                int failures = outageCount[id] = Math.Min(5, outageCount[id] + 1);
                until = now.AddSeconds(Math.Min(60, 5 << (failures - 1)));
            }
        }
        else return;
        lock (cooldowns) if (until > cooldowns[id]) cooldowns[id] = until;
    }

    internal void RecordSuccess(int id, double elapsed, double quality)
    {
        lock (cooldowns)
        {
            outageCount[id] = 0;
            double cost = Math.Max(1, elapsed) / Math.Max(.25, Math.Min(1, quality));
            serviceCosts[id] = serviceCosts[id] == 0 ? cost : .7 * serviceCosts[id] + .3 * cost;
        }
    }

    // Optimize the manual comparison order only. Automatic and custom priorities remain authoritative.
    internal int[] ComparisonOrder()
    {
        lock (cooldowns) return SourceOrder.OrderBy(id => cooldowns[id] > DateTime.UtcNow)
            .ThenBy(id => serviceCosts[id] == 0 ? 1500 : serviceCosts[id]).ToArray();
    }

    private static bool ServiceError(Exception ex)
    {
        return ex is WebException || ex is IOException || ex is InvalidDataException || ex is FormatException ||
            ex is ArgumentException || ex is InvalidOperationException || ex is TimeoutException || ex is OverflowException;
    }

    private List<Line> FromSource(int id, Track track, CancellationToken token, int skip = 0,
        Action<List<Line>> preview = null, Action instrumental = null, Action rejected = null)
    {
#if HOSTED_ACCEPTANCE
        if (FixtureCatalog != null) return FixtureCatalog(id, skip);
#endif
        slots[id].Wait(token);
        try
        {
            if (DateTime.UtcNow < BlockedUntil(id)) throw new IOException("歌詞來源暫停查詢");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            bool failed = false;
            // Observe HTTP status even when optional KRC keeps the original LRC.
            Request send = (url, ct, referer, body) =>
            {
                try { return Json(url, ct, referer, body); }
                catch (WebException error)
                {
                    failed = true;
                    if (!ct.IsCancellationRequested) RecordFailure(id, error);
                    if (error.Response != null) error.Response.Close();
                    throw;
                }
            };
            bool automatic = skip == 0 && DefaultOriginal(track) && VariantFor(track.Key) == 0;
            var rows = id == Lrclib && skip == 0
                ? FindLyrics(track, token, Get<Record>, Get<List<Record>>, instrumental,
                    automatic, rejected)
                : ProviderLyrics(id, track, token, send, skip, preview, automatic && JapaneseOriginal(track), rejected);
            token.ThrowIfCancellationRequested();
            if (rows != null) foreach (var row in rows) row.Source = id;
            if (!failed) RecordSuccess(id, elapsed.Elapsed.TotalMilliseconds,
                rows == null || rows.Count == 0 ? .25 : .5 + .3 * TimedShare(rows) + .2 * TranslationShare(rows));
            return rows;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && id == Lrclib && ex is WebException) RecordFailure(id, (WebException)ex);
            token.ThrowIfCancellationRequested();
            if (!ServiceError(ex) || (id == Lrclib && ex is WebException)) throw;
            throw new IOException("歌詞服務回應異常", ex);
        }
        finally { slots[id].Release(); }
    }
}
