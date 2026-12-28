using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

// Per-song timing offsets, the chosen lyric version and a small on-disk copy of
// online lyrics. Everything stays under %LOCALAPPDATA%\SpotifyLyricsOverlay and is
// never uploaded. Imported LRCs live in the separate Lyrics folder and still win.
internal sealed partial class SyncedLyrics
{
    // Tests point this at a temporary folder before creating any engine.
    internal static string StoreRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpotifyLyricsOverlay");
    internal static int CacheLimit = 2000;
    internal static long CacheBytes = 64L * 1024 * 1024;
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(30);
    internal const double OffsetStep = 0.5, OffsetLimit = 30;
    private const int CacheFormat = 1;

    private Dictionary<string, double> offsets;
    private readonly Dictionary<string, int> variants = new Dictionary<string, int>();
    private readonly HashSet<string> skipDisk = new HashSet<string>();
    private double offset;
    internal bool UseDisk;

    private static string Hash(string text)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
    }

    // ---- Timing offset: positive shows lyrics earlier. ----

    private Dictionary<string,string> edits = new Dictionary<string,string>();
    private string editSong;
    private string EditPath(string song) { return Path.Combine(StoreRoot,"Corrections", Hash(song)+".json"); }
    private void LoadEdits(Track track)
    {
        string song = track == null ? null : track.Song;
        if (song == editSong) return;
        editSong = song;
        edits = new Dictionary<string,string>();
        if (song == null) return;
        try
        {
            var f = new FileInfo(EditPath(song));
            if (f.Exists && f.Length <= 1048576)
                edits = new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(File.ReadAllText(f.FullName)) ?? edits;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
    }

    internal string CueKey(int i)
    {
        var row = Lines[i];
        return Hash(row.Text + "\n" + row.Seconds.ToString("R", CultureInfo.InvariantCulture));
    }
    internal string EditValue(string key)
    {
        string value;
        return edits.TryGetValue(key,out value) ? value : null;
    }
    internal string Edited(string layer)
    {
        if (!HasPreviewLine || edits.Count == 0) return null;
        return EditValue(layer + CueKey(index));
    }
    internal bool ShowReading { get { return EditValue("display") == null ? Romanize : EditValue("display") == "1"; } }
    internal void SaveEdits(string trackKey, string cue, string sound, string translation, string display)
    {
        if (trackKey == null || trackKey != activeTrack || editSong == null)
            throw new InvalidOperationException("已切歌，請重新選擇。");
        var copy = new Dictionary<string,string>(edits);
        Action<string,string> put = (key,value) => {
            if (string.IsNullOrWhiteSpace(value)) copy.Remove(key);
            else copy[key] = value.Trim();
        };
        if (cue != null) { put("r"+cue,sound); put("t"+cue,translation); }
        put("display",display);
        string path = EditPath(editSong);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string data = new JavaScriptSerializer().Serialize(copy);
        if (Encoding.UTF8.GetByteCount(data)>1048570) throw new IOException("單曲修正資料過大。");
        string temp = path + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp,data);
        if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        edits = copy;
        PrepareReading();
        Notify();
    }

    internal string Diagnostics()
    {
        if (!HasLyrics) return Status;
        var row = Lines[HasPreviewLine ? index : 0];
        return Title + " · " + Artist + "\n" + (row.Source == 0 ? "本機 LRC" : Providers[row.Source]) + loadStatus +
            "\n同步偏移 " + Offset.ToString("+0.00;-0.00;0.00") + " 秒　版本 " + (VariantFor(activeTrack)+1) +
            "\n逐字 " + TimedShare(Lines).ToString("P0") + "　來源譯文覆蓋 " + TranslationShare(Lines).ToString("P0") +
            "\n讀音 " + (!ShowReading ? "關閉" : Edited("r") != null ? "手動修正" : row.Reading == null ? "未取得" :
            row.ReadingChecked ? "本機轉寫" : "來源或快取") + "\n" + Status;
    }

    internal double Offset { get { return offset; } }

    private string OffsetFile { get { return Path.Combine(StoreRoot, "Offsets.txt"); } }

    private double OffsetFor(Track track)
    {
        if (track == null) return 0;
        LoadOffsets();
        double value;
        return offsets.TryGetValue(Hash(track.Song), out value) ? value : 0;
    }

    private void LoadOffsets()
    {
        if (offsets != null) return;
        offsets = new Dictionary<string, double>();
        try
        {
            if (!File.Exists(OffsetFile)) return;
            foreach (string row in File.ReadAllLines(OffsetFile))
            {
                string[] parts = row.Split('\t');
                double value;
                if (parts.Length == 2 && parts[0].Length == 64 &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    Math.Abs(value) <= OffsetLimit)
                    offsets[parts[0]] = value;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SaveOffsets()
    {
        try
        {
            Directory.CreateDirectory(StoreRoot);
            string temporary = OffsetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temporary, offsets.Select(pair =>
                pair.Key + "\t" + pair.Value.ToString("0.0#", CultureInfo.InvariantCulture)));
            if (File.Exists(OffsetFile)) File.Replace(temporary, OffsetFile, null);
            else File.Move(temporary, OffsetFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Shift this song's lyrics; returns the new offset in seconds.
    internal double AdjustOffset(double delta)
    {
        if (latestTrack == null) return offset;
        LoadOffsets();
        double next = Math.Round(Math.Max(-OffsetLimit, Math.Min(OffsetLimit, offset + delta)) * 20, MidpointRounding.AwayFromZero) / 20;
        string key = Hash(latestTrack.Song);
        if (Math.Abs(next) < 0.05) offsets.Remove(key);
        else offsets[key] = next;
        offset = Math.Abs(next) < 0.05 ? 0 : next;
        SaveOffsets();
        Tick(DateTimeOffset.UtcNow);
        Notify();
        return offset;
    }

    internal double ResetOffset()
    {
        return AdjustOffset(-offset);
    }

    // Lyric decisions use the shifted position; the playback clock itself does not.
    private double LyricPosition(Track track, DateTimeOffset now)
    {
        return track.PositionAt(now) + offset;
    }

    // ---- Manual search terms, per song ----

    private Dictionary<string, string[]> searches;

    private string SearchFile { get { return Path.Combine(StoreRoot, "Searches.txt"); } }

    private static string CleanTerm(string text)
    {
        text = (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 200 ? text.Substring(0, 200) : text;
    }

    private void LoadSearches()
    {
        if (searches != null) return;
        searches = new Dictionary<string, string[]>();
        try
        {
            if (!File.Exists(SearchFile)) return;
            foreach (string row in File.ReadAllLines(SearchFile, Encoding.UTF8))
            {
                string[] parts = row.Split('\t');
                if (parts.Length == 3 && parts[0].Length == 64 && parts[1].Length > 0) searches[parts[0]] = new[] { parts[1], parts[2] };
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SaveSearches()
    {
        try
        {
            Directory.CreateDirectory(StoreRoot);
            string temporary = SearchFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temporary, searches.Select(pair => pair.Key + "\t" + pair.Value[0] + "\t" + pair.Value[1]), Encoding.UTF8);
            if (File.Exists(SearchFile)) File.Replace(temporary, SearchFile, null);
            else File.Move(temporary, SearchFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The title and artist used to look up the current song.
    internal string[] SearchTerms()
    {
        if (latestTrack == null) return new[] { "", "" };
        LoadSearches();
        string[] terms;
        return searches.TryGetValue(Hash(latestTrack.Song), out terms) ? terms : new[] { latestTrack.Title, latestTrack.Artist };
    }

    // A copy of the track with the user's search terms; the song's identity is kept.
    internal Track QueryFor(Track track)
    {
        if (track == null) return null;
        LoadSearches();
        string[] terms;
        if (!searches.TryGetValue(Hash(track.Song), out terms)) return track;
        return new Track
        {
            Title = terms[0], Artist = terms[1], Album = "", Duration = track.Duration, Position = track.Position,
            Updated = track.Updated, PositionTime = track.PositionTime, Playing = track.Playing, Estimated = track.Estimated,
            Rate = track.Rate, Anchor = track.Anchor, Player = track.Player, Identity = track.Key,
        };
    }

    // Empty terms or the player's own spelling remove the correction.
    internal bool SetSearch(string title, string artist)
    {
        if (latestTrack == null) return false;
        LoadSearches();
        title = CleanTerm(title);
        artist = CleanTerm(artist);
        string song = Hash(latestTrack.Song);
        if (title.Length == 0 || (title == latestTrack.Title && artist == latestTrack.Artist)) searches.Remove(song);
        else searches[song] = new[] { title, artist };
        SaveSearches();
        string key = latestTrack.Key;
        RememberVariant(key, 0);
        lock (skipDisk) skipDisk.Add(key);
        cache.Remove(key);
        CancelLookup();
        retryAfter = DateTime.MinValue;
        SetTrack(latestTrack, null);
        return true;
    }

    // ---- Lyric versions ----

    internal int VariantFor(string key)
    {
        int value;
        lock (variants) return key != null && variants.TryGetValue(key, out value) ? value : 0;
    }

    private void RememberVariant(string key, int value)
    {
        lock (variants)
        {
            if (value <= 0) variants.Remove(key);
            else variants[key] = value;
        }
    }

    // Ask for the next version of the current song. Imported LRCs always win, so
    // there is nothing to switch while one is shown.
    internal bool NextVersion()
    {
        if (latestTrack == null || (Lines != null && Lines.Count > 0 && Lines[0].Source == 0)) return false;
        string key = latestTrack.Key;
        RememberVariant(key, VariantFor(key) + 1);
        lock (skipDisk) skipDisk.Add(key);
        cache.Remove(key);
        CancelLookup();
        retryAfter = DateTime.MinValue;
        SetTrack(latestTrack, null);
        return true;
    }

    // ---- On-disk lyrics ----

    private string PinnedPath(Track track)
    {
        return Path.Combine(StoreRoot,"Pinned",Hash(track.Key+"\n"+Provider)+".lyrics.gz");
    }
    internal bool Pinned { get { return latestTrack!=null && File.Exists(PinnedPath(latestTrack)); } }
    internal void TogglePin()
    {
        if (latestTrack==null || !HasLyrics || Lines[0].Source==0) return;
        if (Pinned) File.Delete(PinnedPath(latestTrack));
        else
        {
            WriteStored(latestTrack,Lines,VariantFor(activeTrack),DateTime.UtcNow,true);
            if (!Pinned) throw new IOException("無法儲存固定版本。");
        }
    }

    private string CachePath(Track track, int? mode = null)
    {
        return Path.Combine(StoreRoot, "Cache", Hash(track.Key + "\n" + Provider + "\n" + (mode ?? Translation) +
            (Provider == Automatic && !SourceOrder.SequenceEqual(AutomaticOrder) ? "\n" + string.Join("", SourceOrder) : "")) + ".lyrics.gz");
    }

    private sealed class StoredLyrics
    {
        public int Format, Variant;
        public long Fetched;
        public List<StoredLine> Lines;
    }

    private sealed class StoredLine
    {
        public double S;
        public string T, C, R;
        public int O;
        public double[] W;
    }

    // Returns null when missing, unreadable or older than the lifetime. The chosen
    // version survives expiry so a refresh asks for the same one.
    internal List<Line> ReadStored(Track track, out int variant, bool stale = false, bool pinned = false)
    {
        variant = 0;
        lock (skipDisk) if (skipDisk.Contains(track.Key)) return null;
        string path = pinned ? PinnedPath(track) : CachePath(track);
        if (pinned && !File.Exists(path)) return null;
        try
        {
            bool preferenceOnly = !File.Exists(path);
            if (preferenceOnly)
            {
                path = Enumerable.Range(0, 3).Where(m => m != Translation).Select(m => CachePath(track, m))
                    .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (path == null) return null;
            }
            if (new FileInfo(path).Length > 1024 * 1024) return null;
            StoredLyrics stored;
            using (var file = File.OpenRead(path))
            using (var unzip = new GZipStream(file, CompressionMode.Decompress))
            using (var reader = new StreamReader(unzip, Encoding.UTF8))
            {
                const int limit = 4 * 1024 * 1024;
                var buffer = new char[8192];
                var json = new StringBuilder();
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) != 0)
                {
                    if (json.Length + read >= limit) return null;
                    json.Append(buffer, 0, read);
                }
                stored = new JavaScriptSerializer { MaxJsonLength = limit }
                    .Deserialize<StoredLyrics>(json.ToString());
            }
            if (stored == null || stored.Format != CacheFormat || stored.Lines == null || stored.Lines.Count == 0) return null;
            variant = Math.Max(0, stored.Variant);
            // Keep explicitly selected alternate versions across routine expiry.
            if (preferenceOnly || (!stale && DateTime.UtcNow - new DateTime(stored.Fetched, DateTimeKind.Utc) > CacheLifetime)) return null;
            var lines = new List<Line>();
            foreach (var row in stored.Lines)
            {
                if (row == null || row.T == null || row.O < 1 || row.O > Kugou ||
                    double.IsNaN(row.S) || double.IsInfinity(row.S) ||
                    (lines.Count > 0 && row.S < lines[lines.Count - 1].Seconds)) return null;
                var line = new Line { Seconds = row.S, Text = row.T, Chinese = row.C, Reading = row.R, Source = row.O };
                if (row.W != null && row.W.Length > 0 && row.W.Length % 3 == 0)
                {
                    line.Words = new Word[row.W.Length / 3];
                    for (int i = 0; i < line.Words.Length; i++)
                        line.Words[i] = new Word { Start = row.W[3 * i], End = row.W[3 * i + 1], Until = (int)row.W[3 * i + 2] };
                    int last = 0;
                    double start = double.NegativeInfinity;
                    foreach (var part in line.Words)
                    {
                        if (double.IsNaN(part.Start) || double.IsInfinity(part.Start) ||
                            double.IsNaN(part.End) || double.IsInfinity(part.End) ||
                            part.Start < start || part.Until <= last || part.Until > line.Text.Length) return null;
                        start = part.Start;
                        last = part.Until;
                    }
                    if (last != line.Text.Length) return null;
                }
                lines.Add(line);
            }
            // Most recently used files survive the size limit.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return lines;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (InvalidDataException) { return null; }
        catch (FormatException) { return null; }
        catch (OverflowException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    // Only online results are stored; imported LRCs are already on disk.
    internal void WriteStored(Track track, List<Line> lines, int variant)
    {
        WriteStored(track, lines, variant, DateTime.UtcNow);
    }

    internal void WriteStored(Track track, List<Line> lines, int variant, DateTime fetched, bool pinned = false)
    {
        if (lines == null || lines.Count == 0 || lines[0].Source == 0) return;
        string path = pinned ? PinnedPath(track) : CachePath(track);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var stored = new StoredLyrics
            {
                Format = CacheFormat, Variant = variant, Fetched = fetched.Ticks,
                Lines = lines.Select(line => new StoredLine
                {
                    S = line.Seconds, T = line.Text, C = line.Chinese, R = line.ReadingChecked ? null : line.Reading, O = line.Source,
                    W = line.Words == null ? null : line.Words.SelectMany(w => new[] { w.Start, w.End, w.Until }).ToArray(),
                }).ToList(),
            };
            string json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }.Serialize(stored);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = File.Create(temporary))
            using (var zip = new GZipStream(file, CompressionMode.Compress))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                zip.Write(bytes, 0, bytes.Length);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            lock (skipDisk) skipDisk.Remove(track.Key);
            if (!pinned) PruneStored(Path.GetDirectoryName(path));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidOperationException) { }
    }

    internal static void MaintainCache(string root)
    {
        try
        {
            var folder = Path.Combine(root, "Cache");
            if (Directory.Exists(folder)) PruneStored(folder);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void PruneStored(string folder)
    {
        // Never evict an unrelated file that happens to use the same extension.
        const string suffix = ".lyrics.gz";
        var files = new DirectoryInfo(folder).GetFiles("*" + suffix)
            .Where(f => f.Name.Length == 64 + suffix.Length &&
                f.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                f.Name.Take(64).All(Uri.IsHexDigit)).ToArray();
        long bytes = files.Sum(f => f.Length);
        int count = files.Length;
        DateTime cutoff = DateTime.UtcNow - CacheLifetime;
        foreach (var old in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (count <= CacheLimit && bytes <= CacheBytes && old.LastWriteTimeUtc >= cutoff) break;
            try
            {
                long size = old.Length;
                old.Delete();
                bytes -= size;
                count--;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
