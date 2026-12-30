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
        return Calibrated(track.PositionAt(now), Lines);
    }

    internal double Calibrated(double seconds, List<Line> rows)
    {
        double delta = EffectiveOffset(rows);
        if (offset == 0 && Provider == Automatic && rows != null && rows.Count > 0 && rows[0].Source != 0)
            delta = Math.Max(-1.5, Math.Min(1.5, delta + seconds * rows[0].AutomaticRate +
                Math.Max(0, seconds - rows[0].RatePivot) * rows[0].RateChange));
        return seconds + delta;
    }

    internal double EffectiveOffset(List<Line> rows)
    {
        return offset != 0 || Provider != Automatic || rows == null || rows.Count == 0 ||
            rows[0].Source == 0 ? offset : rows[0].AutomaticOffset;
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
        DropPreload();
        CancelLookup();
        RememberVariant(key, 0);
        lock (skipDisk) skipDisk.Add(key);
        cache.Remove(key);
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
        DropPreload();
        CancelLookup();
        RememberVariant(key, VariantFor(key) + 1);
        lock (skipDisk) skipDisk.Add(key);
        cache.Remove(key);
        retryAfter = DateTime.MinValue;
        SetTrack(latestTrack, null);
        return true;
    }

    // ---- On-disk lyrics ----

    private string CachePath(Track track, bool quality)
    {
        return Path.Combine(StoreRoot, "Cache", Hash(track.Key + "\n" + Provider + "\n" + Translation +
            (quality && Provider == Automatic && SourceOrder.SequenceEqual(AutomaticOrder) ? "\nquality" : "") +
            (Provider == Automatic && !SourceOrder.SequenceEqual(AutomaticOrder) ? "\n" + string.Join("", SourceOrder) : "")) + ".lyrics.gz");
    }

    private sealed class StoredLyrics
    {
        public int Format, Variant;
        public string Recording;
        public int? SavedTranslation;
        public double Auto, Rate, Pivot, Change;
        public long Fetched;
        public List<StoredLine> Lines;
    }

    private sealed class StoredLine
    {
        public double S;
        public string T, C, R;
        public int O;
        public bool Manual;
        public double[] W;
    }

    // Returns null when missing, unreadable or older than the lifetime. The chosen
    // version survives expiry so a refresh asks for the same one.
    internal List<Line> ReadStored(Track track, out int variant)
    {
        variant = 0;
        lock (skipDisk) if (skipDisk.Contains(track.Key)) return null;
        bool quality = QualitySelection;
        string path = CachePath(track, quality);
        long fetched = 0;
        var rows = ReadLyricsFile(path, false, out variant, timestamp: ticks => fetched = ticks);
        // Automatic results stay separate. A manual choice is shared in both directions,
        // including caches written by previews before the two modes shared a preference.
        if (Provider == Automatic && SourceOrder.SequenceEqual(AutomaticOrder))
        {
            string alternate = CachePath(track, !quality);
            int other;
            long otherFetched = 0;
            var previous = ReadLyricsFile(alternate, false, out other, timestamp: ticks => otherFetched = ticks, manualOnly: true);
            if (other > 0 && (variant == 0 || otherFetched > fetched || (otherFetched == fetched && quality)))
            {
                rows = previous;
                variant = other;
            }
        }
        // Bypass only suspect automatic entries. Keep manual choices and corrections intact.
        if (rows != null && variant == 0 && DefaultOriginal(track) &&
            (ReadingOnly(rows) || (JapaneseOriginal(track) && LatinSubstitute(rows))) && QueryFor(track) == track) return null;
        // Older caches may include a localized artist/title header. Never
        // modify the cache file or the original import.
        if (rows != null && track.Length > 0 && rows.Last().Seconds > track.Length + 3) return null;
        if (rows != null && rows.Count > 1) rows = StripCredits(rows, track);
        return rows;
    }

    // An explicitly saved correction is local data. It is never pruned, refreshed
    // from a provider, or reused for another album or recording length.
    internal static string CorrectionPath(Track track)
    {
        return Path.Combine(StoreRoot, "Corrections", Hash(track.Key) + ".lyrics.gz");
    }

    internal List<Line> ReadCorrection(Track track)
    {
        if (!UseDisk || track == null || track.Length <= 0 || VariantFor(track.Key) != 0) return null;
        lock (skipDisk) if (skipDisk.Contains(track.Key)) return null;
        int variant;
        var rows = ReadLyricsFile(CorrectionPath(track), true, out variant);
        if (rows == null || variant != 0 || rows.Last().Seconds > track.Length + 3 ||
            (Provider != Automatic && Provider != rows[0].Source)) return null;
        // Explicit edits, including deliberate title lines, take precedence over provider cleanup.
        return rows;
    }

    private static StoredLyrics DecodeStored(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return null;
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
        return stored;
    }

    private List<Line> ReadLyricsFile(string path, bool correction, out int variant, Action<string> identity = null, bool local = false,
        Action<long> timestamp = null, bool manualOnly = false)
    {
        variant = 0;
        try
        {
            if (!File.Exists(path))
            {
                if (!correction && File.Exists(path + ".choice") && new FileInfo(path + ".choice").Length <= 48)
                {
                    string[] saved = File.ReadAllText(path + ".choice").Split(':');
                    long ticks;
                    int number;
                    if (saved.Length == 2 && long.TryParse(saved[0], out ticks) && int.TryParse(saved[1], out number) && number > 0)
                    {
                        variant = number;
                        if (timestamp != null) timestamp(ticks);
                    }
                }
                return null;
            }
            var stored = DecodeStored(path);
            if (stored == null) return null;
            if (timestamp != null) timestamp(stored.Fetched);
            if (identity != null) identity(stored.Recording);
            variant = Math.Max(0, stored.Variant);
            if (manualOnly && variant == 0) return null;
            if (!correction && DateTime.UtcNow - new DateTime(stored.Fetched, DateTimeKind.Utc) > CacheLifetime) return null;
            var lines = new List<Line>();
            foreach (var row in stored.Lines)
            {
                if (row == null || row.T == null || (local ? row.O != 0 : row.O < 1 || row.O > Kugou) ||
                    double.IsNaN(row.S) || double.IsInfinity(row.S) ||
                    (lines.Count > 0 && row.S < lines[lines.Count - 1].Seconds)) return null;
                var line = new Line { Seconds = row.S, Text = row.T, Chinese = row.C, Reading = row.R, Source = row.O };
                if (correction && row.Manual && row.R != null)
                {
                    line.ManualReading = line.ReadingChecked = true;
                    line.ReviewedSource = row.R;
                }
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
                if (correction)
                {
                    if (Translation == OriginalOnly || (Translation == ExistingTranslation &&
                        stored.SavedTranslation != ExistingTranslation)) line.Chinese = null;
                }
                if (variant == 0 && Provider == Automatic && Math.Abs(stored.Auto) <= 1.5)
                {
                    line.AutomaticOffset = stored.Auto;
                    if (Math.Abs(stored.Rate) <= .010001)
                    {
                        line.AutomaticRate = stored.Rate;
                        if (stored.Pivot >= 45 && stored.Pivot <= 3600 && Math.Abs(stored.Rate + stored.Change) <= .010001)
                        {
                            line.RatePivot = stored.Pivot;
                            line.RateChange = stored.Change;
                        }
                    }
                }
                lines.Add(line);
            }
            if (!correction)
            {
                if (!lines.Any(r => !string.IsNullOrWhiteSpace(r.Text)) || lines.Count > 8000 ||
                    lines.Any(r => (Provider != Automatic && r.Source != lines[0].Source) || r.Text.Length > 16384)) return null;
                for (int i = lines.Count - 1; i > 0; i--)
                    if (lines[i].Seconds == lines[i-1].Seconds && lines[i].Text == lines[i-1].Text)
                    {
                        var kept = lines[i-1];
                        kept.Words = kept.Words ?? lines[i].Words;
                        kept.Chinese = kept.Chinese ?? lines[i].Chinese;
                        kept.Reading = kept.Reading ?? lines[i].Reading;
                        lines.RemoveAt(i);
                    }
            }
            // Most recently used files survive the size limit.
            if (!correction) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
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

    internal void WriteStored(Track track, List<Line> lines, int variant, DateTime fetched)
    {
        if (lines == null || lines.Count == 0 || lines[0].Source == 0) return;
        WriteLyricsFile(track, lines, variant, fetched, false);
    }

    internal bool KeepCorrection(string key, List<Line> expected)
    {
        if (!UseDisk || key == null || latestTrack == null || latestTrack.Key != key || activeTrack != key ||
            latestTrack.Length <= 0 || lookup != null || Lines != expected || Lines == null || Lines.Count == 0 ||
            Lines.Any(x => x.Source == 0) || QueryFor(latestTrack) != latestTrack) return false;
        if (!WriteLyricsFile(latestTrack, Lines, 0, DateTime.UtcNow, true)) return false;
        RememberVariant(key, 0);
        loadStatus = " · 本機校正";
        return true;
    }

    private bool WriteLyricsFile(Track track, List<Line> lines, int variant, DateTime fetched, bool correction, string localIdentity = null,
        System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken), bool? qualityMode = null)
    {
        bool quality = qualityMode ?? QualitySelection;
        string path = localIdentity != null ? LocalRevisionPath(track, localIdentity) :
            correction ? CorrectionPath(track) : CachePath(track, quality);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var stored = new StoredLyrics
            {
                Format = CacheFormat, Variant = variant, Fetched = fetched.Ticks,
                Recording = correction ? track.Key : null,
                SavedTranslation = correction ? (int?)Translation : null,
                Pivot = variant == 0 && Provider == Automatic ? lines[0].RatePivot : 0,
                Change = variant == 0 && Provider == Automatic ? lines[0].RateChange : 0,
                Rate = variant == 0 && Provider == Automatic ? lines[0].AutomaticRate : 0,
                Auto = variant == 0 && Provider == Automatic ? lines[0].AutomaticOffset : 0,
                Lines = lines.Select(line => new StoredLine
                {
                    S = line.Seconds, T = line.Text, C = line.Chinese, R = line.ReadingChecked && !line.ManualReading ? null : line.Reading,
                    Manual = correction && line.ManualReading, O = line.Source,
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
            if (correction && new FileInfo(temporary).Length > 1024 * 1024)
            {
                File.Delete(temporary);
                return false;
            }
            lock (skipDisk)
            {
                if (cancellation.IsCancellationRequested || (!correction && variant == 0 && quality != QualitySelection))
                {
                    File.Delete(temporary);
                    return false;
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                bool reset = skipDisk.Remove(track.Key);
                if (!correction)
                {
                    File.Delete(path + ".choice");
                    if (reset && Provider == Automatic && SourceOrder.SequenceEqual(AutomaticOrder))
                    {
                        // Explicit re-search or cycling past the last version supersedes both caches.
                        string alternate = CachePath(track, !quality);
                        File.Delete(alternate);
                        File.Delete(alternate + ".choice");
                    }
                }
            }
            if (!correction) PruneStored(Path.GetDirectoryName(path));
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (InvalidOperationException) { return false; }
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
                // Evict the lyrics, not the explicit version. Keep only the timestamp
                // and ordinal in Cache so clearing the cache also clears the preference.
                try
                {
                    var item = DecodeStored(old.FullName);
                    if (item != null && item.Variant > 0)
                        File.WriteAllText(old.FullName + ".choice", item.Fetched + ":" + item.Variant);
                }
                catch (InvalidDataException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (FormatException) { }
                catch (OverflowException) { }
                old.Delete();
                bytes -= size;
                count--;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
