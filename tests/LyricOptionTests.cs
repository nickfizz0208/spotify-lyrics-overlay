using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class OverlayUpdateTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetGuiResources")]
    private static extern uint CountGdiObjects(IntPtr handle, uint kind);

    // Accelerate two hours of playback, sampling one rendered cue every 15 seconds.
    private static void CheckLongPlayback(SyncedLyrics source, DateTimeOffset start)
    {
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            uint gdi = CountGdiObjects(process.Handle, 0);
            long managed = GC.GetTotalMemory(true);
            process.Refresh();
            long native = process.PrivateMemorySize64;
            for (int second = 0; second < 7200; second++)
            {
                var now = start.AddSeconds(second % 9);
                source.Tick(now);
                if (second % 15 != 0) continue;
                using (var bmp = source.Render(new Size(640, 320), 1))
                    if (bmp != null) source.AdvanceHighlight(bmp, now.AddMilliseconds(100));
            }
            long retained = GC.GetTotalMemory(true) - managed;
            process.Refresh();
            long privateGrowth = process.PrivateMemorySize64 - native;
            long change = (long)CountGdiObjects(process.Handle, 0) - gdi;
            Console.WriteLine("Playback simulation 7200 ticks 480 renders: GDI delta={0}, managed delta={1}, private delta={2}",
                change, retained, privateGrowth);
            Assert(change < 16 && retained < 8 * 1024 * 1024 && privateGrowth < 64 * 1024 * 1024,
                "bounded resource use during repeated seeks and rendering");
        }
    }

    private static object Payload(object value)
    {
        var json = new JavaScriptSerializer();
        return json.DeserializeObject(json.Serialize(value));
    }

    private static string Encoded(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static void CheckLookupIsolation()
    {
        var source = new SyncedLyrics();
        var now = DateTime.UtcNow;
        var piece = Sample("Piano", 1, DateTimeOffset.UtcNow);
        bool instrumental = false;
        var info = new SyncedLyrics.Record { trackName = piece.Title, artistName = piece.Artist,
            duration = piece.Duration, albumName = piece.Album, instrumental = true };
        var missing = SyncedLyrics.FindLyrics(piece, CancellationToken.None, path => info,
            path => new List<SyncedLyrics.Record>(), () => instrumental = true);
        Assert(missing == null && instrumental, "require an explicit matching instrumental record");
        source.Remember(piece.Key, null, now, instrumental);
        List<SyncedLyrics.Line> cached;
        Assert(source.TryGetCachedLyrics(piece.Key, now.AddMinutes(29), out cached) &&
            !source.TryGetCachedLyrics(piece.Key, now.AddMinutes(30), out cached),
            "a confirmed instrumental miss expires after thirty minutes");
        info.duration += 20;
        instrumental = false;
        SyncedLyrics.FindLyrics(piece, CancellationToken.None, path => info,
            path => new List<SyncedLyrics.Record>(), () => instrumental = true);
        Assert(!instrumental, "do not classify a different recording as instrumental");
        var health = new SyncedLyrics();
        health.RecordSuccess(SyncedLyrics.NetEase, 100, 1);
        Assert(health.ComparisonOrder()[0] == SyncedLyrics.NetEase, "healthy provider leads comparison only");
        health.RecordFailure(SyncedLyrics.NetEase, new WebException("timeout", WebExceptionStatus.Timeout));
        health.RecordFailure(SyncedLyrics.NetEase, new WebException("timeout", WebExceptionStatus.Timeout));
        Assert(health.ComparisonOrder().Last() == SyncedLyrics.NetEase && health.BlockedUntil(SyncedLyrics.NetEase) > DateTime.UtcNow.AddSeconds(8),
            "escalate consecutive outages without changing automatic source priority");
        source.RecordFailure(SyncedLyrics.Kugou, new RequestStatusException((HttpStatusCode)429, "120"));
        source.RecordFailure(SyncedLyrics.Kugou, new RequestStatusException((HttpStatusCode)429, "30"));
        Assert(source.BlockedUntil(SyncedLyrics.Kugou) >= now.AddSeconds(119) &&
            source.BlockedUntil(SyncedLyrics.NetEase) <= now && source.BlockedUntil(SyncedLyrics.Automatic) <= now,
            "a shorter throttle cannot reset a provider or block other catalogs");
        foreach (int id in SyncedLyrics.AutomaticOrder)
            source.RecordFailure(id, new WebException("timeout", WebExceptionStatus.Timeout));
        Assert(source.BlockedUntil(SyncedLyrics.Automatic) > now &&
            source.BlockedUntil(SyncedLyrics.Automatic) < source.BlockedUntil(SyncedLyrics.Kugou),
            "automatic mode resumes at the earliest provider recovery");

        int calls = 0;
        var batch = new SyncedLyrics.CatalogBatch((id, ct, preview, skip) =>
        {
            Interlocked.Increment(ref calls);
            return id == SyncedLyrics.NetEase ? null : SyncedLyrics.Parse("[00:00]test");
        });
        Parallel.For(0, 12, i => batch.Read(SyncedLyrics.Kugou, CancellationToken.None));
        batch.Read(SyncedLyrics.NetEase, CancellationToken.None);
        batch.Read(SyncedLyrics.NetEase, CancellationToken.None);
        Assert(calls == 2, "parallel refinements share hits and misses per source");
        batch.Read(SyncedLyrics.Kugou, CancellationToken.None, null, 1);
        Assert(calls == 3, "a manually requested later recording is independent");

        using (var release = new ManualResetEventSlim())
        using (var entered = new ManualResetEventSlim())
        using (var exited = new ManualResetEventSlim())
        using (var cancel = new CancellationTokenSource())
        {
            var work = Task.Run(() =>
            {
                try
                {
                    SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, cancel.Token, (id, ct) =>
                    {
                        if (id == SyncedLyrics.Kugou)
                        {
                            entered.Set();
                            release.Wait(5000);
                            exited.Set();
                        }
                        return null;
                    }, (id, rows) => { });
                    return false;
                }
                catch (OperationCanceledException) { return true; }
            });
            try
            {
                Assert(entered.Wait(4000), "background provider started");
                cancel.Cancel();
                Assert(work.Wait(1500) && work.Result && !exited.IsSet,
                    "skipping a track releases selection before a noncancelable read returns");
            }
            finally { release.Set(); exited.Wait(3000); }
        }

        var clock = DateTimeOffset.UtcNow;
        var sample = Sample("Switch source", 1, clock);
        var original = SyncedLyrics.Parse("[00:00]first\n[00:05]second");
        var final = SyncedLyrics.Parse("[00:00]different split\n[00:04]replacement");
        foreach (var row in original) row.Source = SyncedLyrics.Lrclib;
        foreach (var row in final) row.Source = SyncedLyrics.Kugou;
        source.Remember(sample.Key, original, now);
        source.ApplyTrack(sample).GetAwaiter().GetResult();
        source.Remember(sample.Key, final, now);
        source.ApplyTrack(Sample("Switch source", 1, clock)).GetAwaiter().GetResult();
        source.Tick(clock.AddSeconds(2));
        Assert(source.Lines == original && source.LineIndex == 0, "a provider switch holds the sung cue");
        final[0].Chinese = "不同句子";
        source.ApplyTrack(Sample("Switch source", 1, clock)).GetAwaiter().GetResult();
        Assert(original[0].Chinese == null, "never transfer translations between different words");
        final[0].Text = "first!";
        final[0].Chinese = "第一句";
        source.ApplyTrack(Sample("Switch source", 1, clock)).GetAwaiter().GetResult();
        Assert(original[0].Chinese == "第一句" && source.Lines == original,
            "aligned punctuation-only edits can carry a translation without replacing glyphs");
        source.Tick(clock.AddSeconds(4.1));
        Assert(source.Lines == final && source.LineIndex == 1, "switch by playback time at the next boundary");
    }

    private static void CheckCandidatePolicy()
    {
        Assert(SyncedLyrics.SameRecordingTitle("Signal (신호)", "신호 (Signal)", "Unit", 100) &&
            !SyncedLyrics.SameRecordingTitle("Signal (신호)", "신호 (Signal Live)", "Unit", 100), "reciprocal aliases only");
        var track = new SyncedLyrics.Track { Title = "Signal", Artist = "Unit", Album = "Signal (Korean Ver.)", Duration = 100 };
        var engine = new SyncedLyrics { Translation = SyncedLyrics.OriginalOnly };
        Func<List<SyncedLyrics.Line>> english = () => {
            var rows = SyncedLyrics.Parse("[00:00]Unit - Signal (신호)\n[00:02]The latch is silver\n[00:06]The mirror is blue\n[00:10]My window is green");
            foreach (var line in rows) line.Source = SyncedLyrics.Lrclib;
            return rows;
        };
        var original = SyncedLyrics.Parse("[00:02]가나 blue（註釋：測試）\n[00:06]다라 green\n[00:10]마바 red");
        int bad = 0;
        var batch = new SyncedLyrics.CatalogBatch((id, ct, early, skip) => {
            if (id == SyncedLyrics.NetEase) return original;
            if (id != SyncedLyrics.Lrclib) return null;
            if (early != null) early(english());
            return english();
        });
        var chosen = engine.Fetch(track, CancellationToken.None, lines => {
            if (lines.Any(x => x.Text.Contains("silver"))) Interlocked.Increment(ref bad);
        }, batch);
        Assert(bad == 0 && chosen != null && chosen.Any(x => x.Text == original[1].Text), "versioned album and clean preview");
        Assert(chosen[0].Text == "가나 blue" && chosen[0].Seconds == 2, "annotation removed without moving cue");
        int v;
        engine.WriteStored(track, english(), 0);
        Assert(engine.ReadStored(track, out v) == null, "automatic header cannot hide translated cache");
        engine.WriteStored(track, english(), 2);
        Assert(engine.ReadStored(track, out v).Any(x => x.Text.Contains("silver")) && v == 2, "manual cache retained");
        var clean = english().Skip(1).ToList();
        int calls = 0;
        engine.TranslateMissing(clean, CancellationToken.None, (input, ct, lang) => { calls++; return null; }, track).GetAwaiter().GetResult();
        Assert(calls == 0, "substitute cannot trigger translation");
        foreach (var row in original.Concat(clean)) row.RecordingLength = 100;
        foreach (var row in original) row.Words = new[] {
            new SyncedLyrics.Word { Start = row.Seconds, End = row.Seconds + 1, Until = 1 },
            new SyncedLyrics.Word { Start = row.Seconds + 1, End = row.Seconds + 2, Until = row.Text.Length } };
        Assert(SyncedLyrics.PreferTimed(clean, original) == clean, "timing and script alone cannot replace English");
        for (int i = 0; i < 3; i++) original[i].Reading = clean[i].Text;
        Assert(SyncedLyrics.MatchesSideField(clean, original, 100), "paired side fields");
        original[0].RecordingLength = 102;
        Assert(!SyncedLyrics.MatchesSideField(clean, original, 100), "different recording");
        original[0].RecordingLength = 100;
        original[1].Seconds += 2;
        Assert(!SyncedLyrics.MatchesSideField(clean, original, 100), "unmatched timeline");
    }

    private static void CheckOriginalLanguage()
    {
        var track = new SyncedLyrics.Track { Title = "Comedy", Artist = "Gen Hoshino", Album = "Fixture", Duration = 100 };
        const string english = "[00:02]The red box is ready\n[00:04]Open the door\n[00:09]Turn the switch";
        const string mixed = "[00:02]あかいはこ\n[00:04]Open the door";
        Func<string,string,string,SyncedLyrics.Record> make = (title,artist,text) => new SyncedLyrics.Record {
            trackName = title, artistName = artist, albumName = track.Album, duration = 100, syncedLyrics = text };
        var wrong = make(track.Title, track.Artist, english);
        var right = make("喜劇", "星野源", mixed);
        var cut = make("喜劇 (Live)", "星野源", mixed);
        var mismatch = make("喜劇", "星野源", mixed);
        mismatch.duration = 130;
        int searches = 0;
        var pick = SyncedLyrics.FindLyrics(track, CancellationToken.None, path => wrong, path => {
            searches++;
            return new List<SyncedLyrics.Record> { wrong, cut, mismatch, right };
        });
        Assert(searches == 1 && pick != null && pick[0].Text == "あかいはこ" && pick[1].Text == "Open the door",
            "matched mixed original beats longer translated exact hit");
        Assert(SyncedLyrics.FindLyrics(track, CancellationToken.None, path => wrong,
            path => new List<SyncedLyrics.Record> { wrong, cut, mismatch }) == null, "no substitute from other cuts");
        Func<string,List<SyncedLyrics.Record>> unexpected = path => { throw new Exception("extra search"); };
        Assert(SyncedLyrics.FindLyrics(track, CancellationToken.None, path => wrong, unexpected,
            preferOriginal: false)[0].Text == "The red box is ready", "manual exact result retained");
        foreach (var song in new[] {
            new SyncedLyrics.Track { Title = "Comedy", Artist = "Other", Duration = 100 },
            new SyncedLyrics.Track { Title = "Test track", Artist = "星野源", Duration = 100 },
            new SyncedLyrics.Track { Title = "Comedy (English Version)", Artist = "Gen Hoshino", Duration = 100 } })
            Assert(SyncedLyrics.FindLyrics(song, CancellationToken.None,
                path => make(song.Title, song.Artist, english), unexpected) != null, "native English keeps fast path " + song.Title);
        Func<string,int,List<SyncedLyrics.Line>> cues = (body,id) => {
            var rows = SyncedLyrics.Parse(body);
            foreach (var row in rows) { row.Source = id; row.RecordingLength = 100; }
            return rows;
        };
        var engine = new SyncedLyrics();
        var latin = cues(english, SyncedLyrics.Kugou);
        var native = cues(mixed, SyncedLyrics.NetEase);
        int calls = 0;
        Func<string[], CancellationToken, string, string[]> translate = (texts, token, lang) => {
            Interlocked.Increment(ref calls);
            return null;
        };
        engine.TranslateMissing(latin, CancellationToken.None, translate, track).GetAwaiter().GetResult();
        Assert(calls == 0, "never translate the English substitute");
        Task.Run(() => engine.TranslateMissing(cues("[00:01]あかいはこ", SyncedLyrics.NetEase),
            CancellationToken.None, translate, track)).GetAwaiter().GetResult();
        Assert(calls == 1, "translation remains available for Japanese original");
        var localized = new SyncedLyrics.Track { Title = "喜劇", Artist = "星野源", Duration = 100 };
        Assert(SyncedLyrics.FindLyrics(localized, CancellationToken.None, path => right, unexpected) != null,
            "localized original keeps immediate exact hit");
        Func<SyncedLyrics.CatalogBatch> sources = () => new SyncedLyrics.CatalogBatch((id, ct, preview, skip) => {
            if (id == SyncedLyrics.Kugou) { if (preview != null) preview(latin); return latin; }
            return id == SyncedLyrics.NetEase ? native : null;
        });
        int leaked = 0;
        Action<List<SyncedLyrics.Line>> show = rows => { if (rows[0].Text != native[0].Text) Interlocked.Increment(ref leaked); };
        foreach (var song in new[] { track, new SyncedLyrics.Track { Title = "Test (Japanese Ver.)", Artist = "Fixture", Duration = 100 } })
            Assert(engine.Fetch(song, CancellationToken.None, show, sources())[0].Text == native[0].Text && leaked == 0,
                "preview and final selection respect original language " + song.Title);
        engine.SourceOrder = new[] { SyncedLyrics.Kugou, SyncedLyrics.QQMusic, SyncedLyrics.NetEase, SyncedLyrics.Lrclib };
        Assert(engine.Fetch(track, CancellationToken.None, delegate {}, sources())[0].Text == latin[0].Text, "custom order retained");
        engine.SourceOrder = SyncedLyrics.AutomaticOrder;
        int variant;
        engine.WriteStored(track, latin, 0);
        Assert(engine.ReadStored(track, out variant) == null, "old automatic translation bypassed");
        engine.WriteStored(track, native, 0);
        Assert(engine.ReadStored(track, out variant)[0].Text == native[0].Text, "correct mixed cache retained");
        engine.WriteStored(track, latin, 1);
        Assert(engine.ReadStored(track, out variant) != null && variant == 1, "manual version retained");
    }

    private static void CheckJapaneseOriginal()
    {
        var song = new SyncedLyrics.Track { Artist = "Eve", Title = "Kaikai Kitan", Album = "Fixture", Duration = 120 };
        Func<string, string, SyncedLyrics.Record> record = (title, text) => new SyncedLyrics.Record {
            artistName = song.Artist, trackName = title, albumName = song.Album, duration = song.Length, syncedLyrics = text };
        var latin = record(song.Title, "[00:01]neko ga iru\n[00:04]inu mo iru\n[00:09]sora wa aoi");
        var original = record("廻廻奇譚", "[00:01]ねこがいる\n[00:04]いぬもいる\n[00:09]そらはあおい");
        Assert(SyncedLyrics.CatalogTitle(song.Title, song.Artist) == original.trackName &&
            !SyncedLyrics.SameRecordingTitle(song.Title, original.trackName + " (TV Size)", song.Artist, song.Length) &&
            !SyncedLyrics.SameRecordingTitle(song.Title, original.trackName, "Other", song.Length),
            "localized alias is artist-specific and preserves edits");
        int searches = 0;
        var rows = SyncedLyrics.FindLyrics(song, CancellationToken.None, path => latin, path => {
            searches++;
            return new List<SyncedLyrics.Record> { latin, original };
        });
        Assert(searches == 1 && rows != null && rows[0].Text == "ねこがいる" &&
            rows[0].Reading == "neko ga iru" && rows[0].Chinese == null, "reading-only exact hit yields to aligned original");
        var shifted = record(original.trackName, "[00:02]ねこがいる\n[00:04]ほしがみえる");
        var mismatch = SyncedLyrics.FindLyrics(song, CancellationToken.None, path => latin,
            path => new List<SyncedLyrics.Record> { shifted });
        Assert(mismatch.All(line => line.Reading == null), "reject unrelated or shifted readings");
        foreach (var line in rows) line.Source = SyncedLyrics.Lrclib;
        var engine = new SyncedLyrics { Translation = SyncedLyrics.OnlineTranslation };
        var roman = SyncedLyrics.Parse(latin.syncedLyrics);
        foreach (var line in roman) line.Source = SyncedLyrics.Lrclib;
        int calls = 0;
        engine.TranslateMissing(roman, CancellationToken.None, (input, token, language) => { calls++; return null; }).GetAwaiter().GetResult();
        Assert(calls == 0, "no English translation request for romaji");
        foreach (bool quality in new[] { false, true })
        {
            var auto = new SyncedLyrics { QualitySelection = quality };
            Func<bool, SyncedLyrics.CatalogBatch> create = haveOriginal => new SyncedLyrics.CatalogBatch((id, token, preview, skip) =>
            {
                if (id == SyncedLyrics.NetEase && haveOriginal)
                {
                    var native = SyncedLyrics.Parse(original.syncedLyrics);
                    foreach (var line in native) { line.Source = id; line.RecordingLength = song.Length; }
                    return native;
                }
                if (id != SyncedLyrics.Lrclib) return null;
                if (preview != null) preview(roman);
                return roman;
            });
            int invalid = 0;
            Action<List<SyncedLyrics.Line>> show = lines => {
                if (lines[0].Text != "ねこがいる") Interlocked.Increment(ref invalid);
            };
            Assert(auto.Fetch(song, CancellationToken.None, show, create(false)) == null && invalid == 0,
                "no false original or preview when only readings exist");
            var picked = auto.Fetch(song, CancellationToken.None, show, create(true));
            Assert(picked != null && picked[0].Text == "ねこがいる" && invalid == 0,
                "automatic Japanese across providers, quality=" + quality);
        }
        var manual = SyncedLyrics.FindLyrics(song, CancellationToken.None, path => latin,
            path => { throw new Exception("manual lookup replaced"); }, preferOriginal: false);
        Assert(manual[0].Text == roman[0].Text, "explicit source keeps its exact result");
        var local = SyncedLyrics.Parse("[00:01]Local test");
        var imported = new SyncedLyrics((track, token) => { throw new Exception("unexpected fetch"); }, key => local);
        Task.Run(() => imported.ApplyTrack(song)).GetAwaiter().GetResult();
        Assert(imported.Lines == local, "local LRC wins");

        int variant;
        engine.WriteStored(song, roman, 0);
        Assert(engine.ReadStored(song, out variant) == null, "quarantine only automatic reading cache");
        engine.WriteStored(song, rows, 0);
        Assert(engine.ReadStored(song, out variant)[0].Text == "ねこがいる", "replacement survives cache reload");
        engine.WriteStored(song, roman, 2);
        Assert(engine.ReadStored(song, out variant) != null && variant == 2, "keep explicit variant");
        engine.Provider = SyncedLyrics.Lrclib;
        engine.WriteStored(song, roman, 0);
        Assert(engine.ReadStored(song, out variant) != null, "keep manual provider");
        foreach (var text in new[] { "[00:01]the cat is here\n[00:04]we see a blue sky", "[00:01]고양이가 있어요\n[00:04]하늘이 파래요" })
        {
            var plain = record(song.Title, text);
            var kept = SyncedLyrics.FindLyrics(song, CancellationToken.None, path => plain, path => { throw new Exception("unexpected lookup"); });
            Assert(kept != null && kept[0].Text == text.Split('\n')[0].Substring(7), "native English or Korean exact hit");
        }
    }

    private static void CheckQualityCache()
    {
        var now = DateTimeOffset.UtcNow;
        Func<bool, SyncedLyrics> engine = mode => new SyncedLyrics { QualitySelection = mode };
        Func<string, List<SyncedLyrics.Line>> make = label => new List<SyncedLyrics.Line> {
            new SyncedLyrics.Line { Text = label, Seconds = 1, Source = SyncedLyrics.NetEase } };
        var failures = new List<string>();
        foreach (bool quality in new[] { false, true })
        foreach (bool existing in new[] { false, true })
        foreach (bool expired in new[] { false, true })
        {
            var key = Sample("quality-cache-" + quality + existing + expired, 2, now, 120);
            if (existing) engine(!quality).WriteStored(key, make("auto candidate"), 0);
            engine(quality).WriteStored(key, make("user choice"), 2, DateTime.UtcNow.AddDays(expired ? -31 : 0));
            int chosen;
            var rows = engine(!quality).ReadStored(key, out chosen);
            string condition = "quality=" + quality + " existing=" + existing + " expired=" + expired;
            if (chosen != 2 || (expired ? rows != null : rows == null || rows[0].Text != "user choice"))
                failures.Add(condition + " got " + chosen);
            else Assert(true, "manual version across restart and mode switch " + condition);
        }
        Assert(failures.Count == 0, "manual cache matrix " + string.Join(", ", failures));
        // Use the real request, version-cycle and preload entry points with controlled sources.
        Task.Run((Func<Task>)CheckQualityRequests).GetAwaiter().GetResult();
    }

    private static async Task CheckQualityRequests()
    {
        var now = DateTimeOffset.UtcNow;
        Func<string, List<SyncedLyrics.Line>> make = label => new List<SyncedLyrics.Line> {
            new SyncedLyrics.Line { Text = label, Seconds = 1, Source = SyncedLyrics.Kugou, RecordingLength = 180 } };
        foreach (bool initial in new[] { false, true })
        {
            var song = Sample("quality-cycle-" + initial, 2, now);
            int calls = 0, version;
            var live = new SyncedLyrics((track, token) => make("take " + (++calls)), key => null)
                { QualitySelection = initial, UseDisk = true, Karaoke = false };
            await live.ApplyTrack(song);
            Assert(live.NextVersion(), "request another recording from the playing song");
            await live.ApplyTrack(song);
            var restarted = new SyncedLyrics { QualitySelection = !initial };
            var restored = restarted.ReadStored(song, out version);
            Assert(version == 1 && restored != null && restored[0].Text == "take 2" && calls == 2,
                "NextVersion persists through opposite-mode restart " + initial);
            live.QualitySelection = !initial;
            live.ResetSelectionCache();
            await live.ApplyTrack(Sample("away " + initial, 14, now.AddSeconds(1), 212));
            await live.ApplyTrack(song);
            Assert(live.VariantFor(song.Key) == 1 && calls == 3, "switching away and back reuses manual result");
            Assert(live.SetSearch("new search", "Artist"), "explicit re-search resets choice");
            await live.ApplyTrack(song);
            var other = new SyncedLyrics { QualitySelection = initial };
            Assert(other.ReadStored(song, out version) == null && version == 0 && calls == 4,
                "explicit search cannot resurrect a previous mode's manual result");

            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                int fetches = 0;
                var pick = Sample("pending manual " + initial, 1, now);
                var manual = new SyncedLyrics((track, token) =>
                {
                    Interlocked.Increment(ref fetches);
                    started.Set();
                    if (!release.Wait(10000)) throw new TimeoutException();
                    return make("explicit");
                }, key => null) { UseDisk = true, QualitySelection = initial, Karaoke = false };
                manual.Remember(pick.Key, make("before"), DateTime.UtcNow);
                await manual.ApplyTrack(pick);
                Assert(manual.NextVersion(), "begin hand-picked lookup");
                var waiting = manual.ApplyTrack(pick);
                try
                {
                    Assert(started.Wait(5000), "manual fetch held across mode change");
                    manual.QualitySelection = !initial;
                    manual.ResetSelectionCache();
                }
                finally { release.Set(); }
                await waiting;
                var saved = restarted.ReadStored(pick, out version);
                Assert(fetches == 1 && saved != null && version == 1 && saved[0].Text == "explicit",
                    "user-requested version completes once across a mode switch");
            }

            foreach (bool preload in new[] { false, true })
            using (var entered = new ManualResetEventSlim())
            using (var resume = new ManualResetEventSlim())
            {
                var next = Sample("late quality " + initial + preload, 2, now);
                int hits = 0;
                var pending = new SyncedLyrics((track, token) =>
                {
                    Interlocked.Increment(ref hits);
                    entered.Set();
                    if (!resume.Wait(10000)) throw new TimeoutException();
                    return make("stale");
                }, key => null) { UseDisk = true, QualitySelection = initial, Karaoke = false };
                var old = preload ? pending.WarmQueue(song, next) : pending.ApplyTrack(next);
                try
                {
                    Assert(entered.Wait(5000), "controlled lookup or preload started");
                    pending.QualitySelection = !initial;
                    pending.ResetSelectionCache();
                    restarted.WriteStored(next, make("manual"), 3);
                }
                finally { resume.Set(); }
                await old;
                await pending.ApplyTrack(next);
                Assert(pending.Lines != null && pending.Lines[0].Text == "manual" && hits == 1 &&
                    pending.VariantFor(next.Key) == 3 && restarted.ReadStored(next, out version)[0].Text == "manual" &&
                    version == 3, "late result cannot overwrite a manual choice or refetch after mode change " + initial + preload);
            }
        }

        var oldTrack = Sample("pruned manual cache", 2, now);
        var writer = new SyncedLyrics { QualitySelection = true };
        var dir = Path.Combine(SyncedLyrics.StoreRoot, "Cache");
        var existingFiles = Directory.GetFiles(dir, "*.lyrics.gz");
        writer.WriteStored(oldTrack, make("aged"), 4, DateTime.UtcNow.AddDays(-31));
        var file = Directory.GetFiles(dir, "*.lyrics.gz").Except(existingFiles).Single();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-31));
        SyncedLyrics.MaintainCache(SyncedLyrics.StoreRoot);
        int chosen;
        Assert(!File.Exists(file) && new SyncedLyrics().ReadStored(oldTrack, out chosen) == null && chosen == 4,
            "pruning expired payload retains only the manual ordinal for refresh");
        var marker = file + ".choice";
        var clearTrack = Sample("clear marker", 2, now);
        writer.WriteStored(clearTrack, make("manual"), 2);
        var justAdded = Directory.GetFiles(dir, "*.lyrics.gz").Except(existingFiles).Single();
        File.SetLastWriteTimeUtc(justAdded, DateTime.UtcNow.AddDays(-31));
        SyncedLyrics.MaintainCache(SyncedLyrics.StoreRoot);
        File.Delete(justAdded + ".choice");
        Assert(File.Exists(marker) && new SyncedLyrics().ReadStored(clearTrack, out chosen) == null && chosen == 0,
            "clearing cached payload and choice removes preference only for that recording");
        int refresh = 0;
        var reader = new SyncedLyrics((track, token) => { refresh++; return make("renewed"); }, key => null)
            { UseDisk = true, Karaoke = false };
        await reader.WarmQueue(Sample("before", 1, now), oldTrack);
        Assert(refresh == 0, "expired manual choice cannot be speculatively replaced by an automatic preload");
        await reader.ApplyTrack(oldTrack);
        Assert(refresh == 1 && reader.VariantFor(oldTrack.Key) == 4 &&
            writer.ReadStored(oldTrack, out chosen)[0].Text == "renewed" && chosen == 4,
            "refresh keeps the expired ordinal across a mode switch");
    }

    private static void CheckSmartLanguageAndQuality()
    {
        Task.Run((Action)CheckOriginalLanguage).GetAwaiter().GetResult();
        CheckJapaneseOriginal();
        CheckCandidatePolicy();
        CheckQualityCache();
        var zh = new SyncedLyrics.Line { Text = "我们在这里", Chinese = "我們在這裡" };
        zh.PrepareDisplay(false, true, true);
        Assert(zh.Display == "我們在這裡" && zh.Text == "我们在这里" &&
            SyncedLyrics.UsefulTranslation(zh, true) == null, "smart Chinese keeps source intact without duplicate translation");
        Assert(SyncedLyrics.SmartOriginal("音楽の時間", true) == "音楽の時間" &&
            SyncedLyrics.CueLanguage("東京", true) == "ja", "preserve Japanese kanji and use song context");
        Assert(SyncedLyrics.ReadingPart("hello 夜の空 world", true) == "夜の空" &&
            SyncedLyrics.ReadingPart("우리 我们 today", false) == "우리" &&
            SyncedLyrics.ReadingPart("English only", true) == "", "only Japanese and Korean segments enter the reading row");
        Assert(SyncedLyrics.SmartOriginal("하늘 我们", false) == "하늘 我們" &&
            SyncedLyrics.CueLanguage("我們 go", false) == "auto" &&
            SyncedLyrics.CueLanguage("hello", false) == "auto", "mixed language translation and traditional display");
        var duplicate = new SyncedLyrics.Line { Text = "東京", Chinese = "東京！" };
        Assert(SyncedLyrics.UsefulTranslation(duplicate, true) == null, "ignore punctuation-only translation differences");
        var source = new SyncedLyrics(null, key => new List<SyncedLyrics.Line> { zh });
        Assert(!source.SmartLanguage && !source.QualitySelection, "existing settings keep manual behavior by default");
        source.Translation = SyncedLyrics.ExistingTranslation;
        source.ApplyTrack(Sample("Display", 1, DateTimeOffset.UtcNow)).GetAwaiter().GetResult();
        source.SmartLanguage = true;
        source.RefreshLanguage();
        Assert(source.CurrentTranslation == null && zh.Chinese != null, "smart mode hides but does not delete supplied translation");
        source.SmartLanguage = false;
        source.RefreshLanguage();
        Assert(source.CurrentTranslation == zh.Chinese, "manual translation restored in place");

        Func<int, double, bool, List<SyncedLyrics.Line>> create = (id, shift, timed) =>
            Enumerable.Range(0, 8).Select(i => new SyncedLyrics.Line {
                Text = "sample " + i, Source = id, RecordingLength = 100, Seconds = 2 + i * 10 + shift,
                Words = timed ? new[] { new SyncedLyrics.Word { Start = 2 + i * 10 + shift,
                    End = 3 + i * 10 + shift, Until = 8 } } : null
            }).ToList();
        var plain = create(SyncedLyrics.Kugou, 0, false);
        var rich = create(SyncedLyrics.NetEase, 0, true);
        var options = new List<List<SyncedLyrics.Line>> { plain, rich };
        var single = SyncedLyrics.RateVersion(plain, 100, new[] { plain });
        var rated = SyncedLyrics.RateVersion(rich, 100, options);
        Assert(single.References == 0 && single.Words == 0 && single.Summary.Contains("證據不足") &&
            rated.References == 1 && rated.Words == 15 && rated.Sync == 30 && rated.Total == 90,
            "score only source timing, with independent clock evidence and explicit unknowns");
        Assert(SyncedLyrics.ChooseQuality(plain, options, 100, 1, false) == rich,
            "quality can prefer a corroborated, fully timed recording");
        var automatic = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, CancellationToken.None,
            (id, ct) => id == SyncedLyrics.Kugou ? create(id, 0, false) :
                id == SyncedLyrics.NetEase ? create(id, 0, true) : null, (id, rows) => {},
                timing: true, duration: 100, quality: true);
        Assert(automatic[0].Source == SyncedLyrics.NetEase, "automatic selection ranks completed corroborated results");
        var custom = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, CancellationToken.None,
            (id, ct) => id == SyncedLyrics.QQMusic ? create(id, 0, false) :
                id == SyncedLyrics.NetEase ? create(id, 0, true) : null, (id, rows) => {},
                timing: true, priority: new[] { 3, 2, 4, 1 }, duration: 100, quality: true);
        Assert(custom[0].Source == SyncedLyrics.QQMusic, "custom source priority wins over quality scoring");
        var shifted = create(SyncedLyrics.NetEase, 3, true);
        Assert(SyncedLyrics.ChooseQuality(plain, new List<List<SyncedLyrics.Line>> { plain, shifted }, 100, 1, false) == plain,
            "do not replace lyrics with a conflicting clock");
        foreach (var row in rich) row.Text = "我們這裡" + row.Seconds;
        var native = SyncedLyrics.RateVersion(rich, 100, options);
        Assert(!native.NeedsTranslation && native.Total == 83, "Chinese scores exclude the translation denominator");
        Assert(SyncedLyrics.ChooseQuality(plain, options, 100, 1, false) == plain,
            "unmatched text cannot replace the selected recording");
    }

    private static void CheckDiscoveryFallback()
    {
        const string timed = "[00:01]紙の星\n[00:04]青い窓";
        var token = CancellationToken.None;
        var track = new SyncedLyrics.Track { Title = "「紙の星…」", Artist = "Aotori", Duration = 180 };
        Func<string,string,int,SyncedLyrics.Record> row = (title, artist, seconds) =>
            new SyncedLyrics.Record { trackName = title, artistName = artist, duration = seconds, syncedLyrics = timed };
        int searches = 0, rejected = 0;
        var wrong = new List<SyncedLyrics.Record> { row("紙の星 TV Edit","アオトリ",180),
            row("紙の星 Remix","アオトリ",180), row("紙の星","別人",180), row("紙の星","アオトリ",190) };
        var result = SyncedLyrics.FindLyrics(track, token, url => null, url =>
        {
            if (++searches == 1) return null;
            Assert(Uri.UnescapeDataString(url) == "/search?track_name=紙の星", "unquoted discovery without artist filter");
            return wrong.Concat(new[]{row("紙の星","アオトリ",180)}).ToList();
        });
        Assert(searches == 2 && result != null && result.Count == 2, "kana identity and bounded retry");
        searches = 0;
        result = SyncedLyrics.FindLyrics(track, token, url => null, url => ++searches == 1 ? null : wrong,
            rejected: () => rejected++);
        Assert(result == null && rejected == 1, "reject other singer, edit, remix and duration");
        searches = 0;
        result = SyncedLyrics.FindLyrics(track, token, url => null, url => ++searches == 1 ? null :
            new List<SyncedLyrics.Record>{ row("紙の星","アオトリ",180), row("紙の星","あおとり",180) });
        Assert(result == null, "ambiguous artist spellings are not combined");
        foreach (string title in new[]{"『紙の星・・・』", "“Paper Window”", "「종이별」", "《星光 Mix》", "A.P.T.", "Simple"})
        {
            track.Title = title;
            searches = rejected = 0;
            result = SyncedLyrics.FindLyrics(track, token, url => null, url => { searches++; return null; },
                rejected: () => rejected++);
            Assert(result == null && rejected == 0 && searches == (title == "Simple" || title == "A.P.T." ? 1 : 2),
                "empty catalog bounded for " + title);
        }
        track.Title = "「Paper Window Japanese Version」";
        foreach (string body in new[]{"[00:01]kami no hoshi\n[00:04]aoi mado", "[00:01]Blue paper\n[00:04]Tiny window"})
        {
            searches = 0;
            var substitute = row("Paper Window Japanese Version", "Aotori", 180);
            substitute.syncedLyrics = body;
            result = SyncedLyrics.FindLyrics(track, token, url => null,
                url => ++searches == 1 ? null : new List<SyncedLyrics.Record>{ substitute });
            Assert(result == null && searches == 2, "no Latin substitute for explicit Japanese version");
        }
        track.Title = "「紙の星…」";
        searches = 0;
        result = SyncedLyrics.FindLyrics(track, token, url => row("紙の星", "Aotori", 180), url => { searches++; return null; });
        Assert(result != null && searches == 0, "exact match has no discovery cost");
        searches = 0;
        using (var cts = new CancellationTokenSource())
        {
            bool cancelled = false;
            try { SyncedLyrics.FindLyrics(track, cts.Token, url => null, url => { searches++; cts.Cancel(); return null; }); }
            catch (OperationCanceledException) { cancelled = true; }
            Assert(cancelled && searches == 1, "cancel before discovery");
        }
        searches = 0;
        bool unavailable = false;
        try { SyncedLyrics.FindLyrics(track, token, url => null, url => { searches++; throw new WebException(); }); }
        catch (WebException) { unavailable = true; }
        Assert(unavailable && searches == 1, "no discovery on service failure");
        searches = 0;
        result = SyncedLyrics.ProviderLyrics(SyncedLyrics.NetEase, track, token, (url, ct, referer, body) =>
        {
            if (++searches == 1) return Payload(new { result = new { songs = new object[0] } });
            if (searches == 2) return Payload(new { result = new { songs = new[]{
                new { id = 7, name = "紙の星", ar = new[]{ new { name = "アオトリ" } }, dt = 180000 },
                new { id = 8, name = "紙の星", ar = new[]{ new { name = "サクラ" } }, dt = 180000 }
            } } });
            Assert(url.EndsWith("id=7"), "discovery downloads only verified identity");
            return Payload(new { lrc = new { lyric = timed } });
        });
        Assert(result != null && result.Count == 2 && searches == 3, "two catalog calls plus one timed payload");
    }

    private static void CheckSourceAdapters()
    {
        CheckDiscoveryFallback();
        CheckSmartLanguageAndQuality();
        CheckLookupIsolation();
        const string original = "[00:01]Hello\n[00:05]World";
        const string translated = "[00:01.12]你好\n[00:03]錯位\n[00:05]世界";
        var track = Sample("Demo", 0, DateTimeOffset.UtcNow);
        var people = new[] { new { name = "Artist" } };
        var token = CancellationToken.None;
        int calls = 0;
        var netease = SyncedLyrics.ProviderLyrics(SyncedLyrics.NetEase, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1)
                return Payload(new { result = new { songs = new[] {
                    new { id = 1, name = "Demo", ar = people, dt = 175000 },
                    new { id = 2, name = "Demo", ar = people, dt = 180000 }
                } } });
            Assert(url.EndsWith("id=2"), "NetEase uses milliseconds and rejects a different recording");
            return Payload(new { lrc = new { lyric = original }, tlyric = new { lyric = translated } });
        });
        Assert(netease.Count == 2 && netease[0].Chinese == "你好" && netease[1].Chinese == "世界",
            "attach NetEase translations by time instead of ordinal");
        calls = 0;
        var qq = SyncedLyrics.ProviderLyrics(SyncedLyrics.QQMusic, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1)
                return Payload(new { req = new { data = new { body = new { song = new { list = new[] {
                    new { mid = "x", name = "Demo", singer = people, interval = 180 }
                } } } } } });
            return Payload(new { req = new { data = new { lyric = Encoded(original), trans = Encoded("[00:05]音乐") } } });
        });
        Assert(qq[0].Chinese == null && qq[1].Chinese == "音樂",
            "QQ lyrics decode and convert unambiguous characters to Traditional Chinese (" + qq[1].Chinese + ")");
        calls = 0;
        bool early = false;
        var kugou = SyncedLyrics.ProviderLyrics(SyncedLyrics.Kugou, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1) return Payload(new { data = new { info = new[] {
                new { songname = "Demo", singername = "Artist", hash = "test", duration = 180 }
            } } });
            if (calls == 2) return Payload(new { candidates = new[] { new { id = "2", accesskey = "fixture" } } });
            if (url.Contains("fmt=krc"))
            {
                Assert(early, "validated Kugou originals appear before the KRC request");
                return Payload(new { content = Convert.ToBase64String(EncodeKrc("[5000,1000]<0,400,0>Wor<400,600,0>ld")) });
            }
            return Payload(new { content = Encoded(original) });
        }, 0, lines => early = lines.Count == 2 && lines[1].Text == "World" && lines[1].Words == null);
        Assert(kugou.Count == 2 && kugou[1].Text == "World" && kugou[1].Chinese == null, "Kugou returns timed originals");
        Assert(kugou[1].Words != null && kugou[1].Words.Length == 2 && Math.Abs(kugou[1].Words[1].Start - 5.4) < 0.001 &&
            kugou[0].Words == null, "Kugou KRC adds word timing from the same recording");
        using (var ready = new ManualResetEventSlim())
        {
            int requests = 0;
            bool sawBackup = false;
            var result = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, token, (id, ct) =>
            {
                if (id == SyncedLyrics.Lrclib) return null;
                Interlocked.Increment(ref requests);
                if (id == SyncedLyrics.Kugou)
                {
                    sawBackup = ready.Wait(5000);
                    return kugou;
                }
                return netease;
            }, (id, rows) => { if (id == SyncedLyrics.NetEase && rows == netease) ready.Set(); });
            Assert(sawBackup && requests == 2 && result == kugou,
                "slow Kugou allows an early NetEase frame without changing final priority");
        }
        int hits = 0;
        bool originalShown = false;
        var translatedChoice = SyncedLyrics.FastSelection(SyncedLyrics.ExistingTranslation, token, (id, ct) =>
        {
            if (id == SyncedLyrics.Lrclib) return null;
            Interlocked.Increment(ref hits);
            if (id == SyncedLyrics.Kugou) return kugou;
            return SpinWait.SpinUntil(() => Volatile.Read(ref originalShown), 3000) ? qq : null;
        }, (id, rows) => { if (rows == kugou) Volatile.Write(ref originalShown, true); });
        Assert(translatedChoice == qq && hits == 2, "original preview does not wait for translation and the first pair suffices");
        using (var quick = new ManualResetEventSlim())
        {
            int earlyCount = 0, slowCount = 0, fallbackCount = 0;
            var winner = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, token, (id, ct) =>
            {
                if (id == SyncedLyrics.Lrclib) return qq;
                if (id == SyncedLyrics.QQMusic) { Interlocked.Increment(ref fallbackCount); return null; }
                if (quick.Wait(5000)) Interlocked.Increment(ref slowCount);
                return id == SyncedLyrics.Kugou ? kugou : netease;
            }, (id, lines) =>
            {
                if (id == SyncedLyrics.Lrclib && lines == qq)
                {
                    Interlocked.Increment(ref earlyCount);
                    quick.Set();
                }
            });
            Assert(winner == kugou && earlyCount == 1 && slowCount >= 1 && fallbackCount == 0,
                "LRCLIB previews before blocked providers without displacing Kugou or querying QQ");
        }
        using (var fallback = new ManualResetEventSlim())
        {
            int active = 0, excess = 0, callsMade = 0;
            bool earlyFallback = false;
            var chosen = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, token, (id, ct) =>
            {
                if (id != SyncedLyrics.Lrclib) Interlocked.Increment(ref callsMade);
                if (Interlocked.Increment(ref active) > 3) Interlocked.Increment(ref excess);
                try
                {
                    if (id == SyncedLyrics.Kugou) earlyFallback = fallback.Wait(4000);
                    return id == SyncedLyrics.QQMusic ? qq : null;
                }
                finally { Interlocked.Decrement(ref active); }
            }, (id, rows) => { if (id == SyncedLyrics.QQMusic) fallback.Set(); });
            Assert(earlyFallback && chosen == qq && callsMade == 3 && excess == 0,
                "a NetEase miss frees a slot for QQ before slow Kugou finishes");
        }
        using (var fallback = new ManualResetEventSlim())
        {
            int active = 0, excess = 0, callsMade = 0;
            bool earlyFallback = false;
            var chosen = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, token, (id, ct) =>
            {
                if (id != SyncedLyrics.Lrclib) Interlocked.Increment(ref callsMade);
                if (Interlocked.Increment(ref active) > 3) Interlocked.Increment(ref excess);
                try
                {
                    if (id == SyncedLyrics.NetEase) earlyFallback = fallback.Wait(4000);
                    return id == SyncedLyrics.QQMusic ? qq : null;
                }
                finally { Interlocked.Decrement(ref active); }
            }, (id, rows) => { if (id == SyncedLyrics.QQMusic) fallback.Set(); });
            Assert(earlyFallback && chosen == qq && callsMade == 3 && excess == 0,
                "a Kugou miss frees a slot for QQ before slow NetEase finishes");
        }
        var log = new List<int>();
        var choice = SyncedLyrics.SelectLyrics(0, SyncedLyrics.OriginalOnly, id =>
        {
            log.Add(id);
            if (id == SyncedLyrics.Kugou) throw new WebException();
            return id == SyncedLyrics.NetEase ? null : qq;
        });
        Assert(choice == qq && log.SequenceEqual(new[] { 4, 2, 3 }),
            "automatic order is Kugou, NetEase, QQ, LRCLIB, and a miss or an offline service moves on");
        log.Clear();
        Assert(SyncedLyrics.SelectLyrics(SyncedLyrics.Kugou, SyncedLyrics.OnlineTranslation,
            id => { log.Add(id); return null; }) == null && log.SequenceEqual(new[] { 4 }),
            "manual selection confines requests to one catalog");
        Assert(SyncedLyrics.SelectLyrics(0, SyncedLyrics.ExistingTranslation, id =>
            id == SyncedLyrics.Kugou ? kugou : qq) == qq, "prefer an existing translation in automatic mode");
        var chinese = SyncedLyrics.Parse("[00:01]故事的小黃花\n[00:05]從出生那年就飄著");
        log.Clear();
        Assert(SyncedLyrics.SelectLyrics(0, SyncedLyrics.ExistingTranslation, id => { log.Add(id); return id == SyncedLyrics.Kugou ? chinese : qq; }) == chinese &&
            log.SequenceEqual(new[] { 4 }), "Chinese lyrics need no translation and are used from the first catalog");
        log.Clear();
        Assert(SyncedLyrics.SelectLyrics(0, SyncedLyrics.ExistingTranslation, id => { log.Add(id); return id == SyncedLyrics.Lrclib ? qq : id == SyncedLyrics.Kugou ? kugou : null; }) == qq &&
            log.SequenceEqual(new[] { 4, 2, 3, 1 }), "LRCLIB is the last resort");
    }

    private static void CheckPhraseBoundaries()
    {
        // The recording has a slow, evenly spaced first verse. Text is synthetic.
        var slow = SyncedLyrics.Parse("[00:13.94]A\n[00:26.87]B\n[00:38.20]C\n[00:50.31]D\n[01:02.43]\n[01:02.51]E");
        Assert(SyncedLyrics.DisplayIndex(slow, 44.21, 210) == 2 && SyncedLyrics.DisplayIndex(slow, 50.309, 210) == 2 &&
            SyncedLyrics.DisplayIndex(slow, 50.31, 210) == 3, "keep a 12.11-second vocal through the next cue");
        Assert(SyncedLyrics.DisplayIndex(slow, 62.45, 210) == SyncedLyrics.Hidden, "keep an explicit break in a slow song");
        var verySlow = SyncedLyrics.Parse("[00:00]A\n[00:14]B\n[00:32]C\n[00:46]D");
        Assert(SyncedLyrics.DisplayIndex(verySlow, 31.9, 180) == 1,
            "a slow surrounding tempo supports longer lines");
        var joined = SyncedLyrics.Parse("[01:26.75]First first second\n[01:55.54]Next");
        var split = SyncedLyrics.Parse("[01:27.08]First first\n[01:34.02]second\n[01:55.73]Next");
        var corrected = SyncedLyrics.Refine(joined, split);
        Assert(corrected.Count == 3 && SyncedLyrics.DisplayIndex(corrected, 94.01, 302) == 0 &&
            SyncedLyrics.DisplayIndex(corrected, 94.02, 302) == 1 &&
            SyncedLyrics.DisplayIndex(corrected, 105, 302) == SyncedLyrics.Hidden,
            "recover the second phrase and preserve the following instrumental");
        split[0].Seconds = 88;
        Assert(SyncedLyrics.Refine(joined, split) == joined, "ignore a different performance of the same words");
        split[0].Seconds = 87.08;
        split[1].Text = "different";
        Assert(SyncedLyrics.Refine(joined, split) == joined, "do not borrow unrelated timings");
    }

    private static async Task CheckCardSave()
    {
        const string id = "1234567890123456789012";
        var track = new SyncedLyrics.Track { Player = SyncedLyrics.SpotifyPlayer, Title = "Sample", Artist = "Test",
            Album = "Demo", Duration = 180, Anchor = 15 };
        var item = new Dictionary<string,object> {
            { "type", "track" }, { "duration_ms", 180000 }, { "name", track.Title }, { "id", id },
            { "uri", "spotify:track:" + id }, { "album", new Dictionary<string,object> { { "name", track.Album } } },
            { "artists", new object[] { new Dictionary<string,object> { { "name", track.Artist } } } } };
        var response = new Dictionary<string,object> { { "item", item }, { "progress_ms", 15000 } };
        var token = new Dictionary<string,object> { { "scope", "user-read-currently-playing" },
            { "access_token", "fixture" }, { "expires_in", 3600 } };
        int reads = 0, writes = 0;
        bool current = true, saved = true, stale = false, fail = false, bad = false;
        string last = "";
        const string root = "https://api.spotify.com/v1/me/";
        const string query = "?uris=spotify%3Atrack%3A" + id;
        Func<string,string,string,object> request = (url, bearer, method) =>
        {
            if (bearer != "fixture") throw new InvalidDataException();
            if (method == "GET" && url == root + "player/currently-playing") { reads++; return response; }
            if (method == "GET" && url == root + "library/contains" + query)
            {
                if (stale) current = false;
                return bad ? new object[] { "false" } : new object[] { saved };
            }
            if (url != root + "library" + query || (method != "PUT" && method != "DELETE")) throw new InvalidDataException();
            if (fail) throw new IOException();
            last = method;
            writes++;
            saved = method == "PUT";
            return null;
        };
        Func<SyncedLyrics.SpotifyQueueApi.LibraryState, Task<SyncedLyrics.SpotifyQueueApi.LibraryState>> check =
            state => SyncedLyrics.SpotifyQueueApi.CheckLibrary(track, () => current, state, request);
        try
        {
            token["scope"] += " user-library-modify";
            try { SyncedLyrics.SpotifyQueueApi.AcceptLibraryToken(token); }
            catch (InvalidDataException) { }
            Assert(await check(null) == null && reads == 0, "old consent without library read makes no request");
            token["scope"] += " user-library-read";
            SyncedLyrics.SpotifyQueueApi.AcceptLibraryToken(token);
            track.Player = SyncedLyrics.BrowserPlayer;
            Assert(await check(null) == null && reads == 0, "other players cannot access Spotify library");
            track.Player = SyncedLyrics.SpotifyPlayer;
            item["id"] = "other";
            Assert(await check(null) == null && writes == 0, "reject invalid ID");
            item["id"] = id;
            track.Album = "Alternate";
            Assert(await check(null) == null && writes == 0, "reject different album");
            track.Album = "Demo";
            var state = await check(null);
            Assert(state.Saved && writes == 0, "read existing single favorite without writing");
            stale = true;
            Assert(await check(state) == null && writes == 0, "skip during contains blocks delete");
            stale = false;
            current = true;
            bad = true;
            Assert(await check(state) == null && writes == 0, "malformed contains is unknown");
            bad = false;
            saved = false;
            state = await check(state);
            Assert(!state.Saved && writes == 0, "external removal refreshes UI only");
            state = await check(state);
            Assert(state.Saved && writes == 1 && last == "PUT", "explicit add");
            fail = true;
            bool error = false;
            try { await check(state); } catch (IOException) { error = true; }
            Assert(error && writes == 1 && saved, "failed delete does not report success");
            fail = false;
            state = await check(state);
            Assert(!state.Saved && writes == 2 && last == "DELETE", "explicit removal");
            Assert(!(await check(null)).Saved && writes == 2, "returning to song reads current state");
            SyncedLyrics.SpotifyQueueApi.AcceptLibraryToken(token);
            Assert(await check(state) == null && writes == 2, "old account state invalid after reauthorization");
        }
        finally { SyncedLyrics.SpotifyQueueApi.ForgetLibrary(); }
    }

    private static async Task CheckLanguageBatches()
    {
        await CheckCardSave();
        var before = Sample("Before", 10, DateTimeOffset.UtcNow);
        var queued = Sample("Queued", 0, DateTimeOffset.UtcNow);
        var replacement = Sample("Replacement", 0, DateTimeOffset.UtcNow);
        Assert(Romanization.ConvertLine("4時", true) == "yoji" && Romanization.ConvertLine("19時", true) == "juukuji",
            "irregular Japanese clock hours");
        Assert(Romanization.ConvertLine("막일", false) == "mangnil" && Romanization.ConvertLine("뒷일", false) == "dwinnil",
            "compound work nouns insert n and assimilate the preceding coda");
        int cursor = 0;
        var snapshot = new List<SyncedLyrics.Track> { before, queued, replacement };
        Assert(SyncedLyrics.NextInOrder(snapshot, before, ref cursor) == queued &&
            SyncedLyrics.NextInOrder(snapshot, queued, ref cursor) == replacement &&
            SyncedLyrics.NextInOrder(snapshot, before, ref cursor) == null, "closed sidebar follows only an observed queue sequence");
        Func<string,object> apiSong = name => new Dictionary<string,object> {
            { "type", "track" }, { "duration_ms", 180000 }, { "name", name },
            { "artists", new object[] { new Dictionary<string,object> { { "name", "Artist" } } } } };
        var queueReply = new Dictionary<string,object> { { "currently_playing", apiSong("Before") },
            { "queue", new object[] { apiSong("Queued"), apiSong("Replacement") } } };
        SyncedLyrics.Track secondSong = null;
        var nextSong = SyncedLyrics.SpotifyQueueApi.ParseQueue(queueReply, before, x => secondSong = x);
        Assert(secondSong.Title == "Replacement", "read second consecutive Spotify queue item");
        Assert(nextSong != null && nextSong.Title == "Queued" && nextSong.Length == 180 &&
            SyncedLyrics.SpotifyQueueApi.ParseQueue(queueReply, queued) == null, "Spotify API queue matches the current player");
        queueReply["queue"] = new object[] { null, apiSong("Replacement") };
        Assert(SyncedLyrics.SpotifyQueueApi.ParseQueue(queueReply, before) == null, "do not skip a missing first queue item");
        Assert(SyncedLyrics.SameRecordingTitle("Example - Korean Version", "Example (Korean Ver.)", "Artist", 180) &&
            !SyncedLyrics.SameRecordingTitle("Example - Korean Version", "Example (English Ver.)", "Artist", 180),
            "same length language edits stay distinct");
        Assert(SyncedLyrics.PhraseIdentity("It’s   here") == SyncedLyrics.PhraseIdentity("It's here") &&
            SyncedLyrics.PhraseIdentity("Here?") != SyncedLyrics.PhraseIdentity("Here!"), "repeated refrain identity preserves sentence intent");
        int requests = 0;
        var preload = new SyncedLyrics((song, ct) =>
        {
            requests++;
            var result = SyncedLyrics.Parse("[00:00]" + song.Title);
            result[0].RecordingLength = 180;
            result[0].Source = SyncedLyrics.Lrclib;
            return result;
        }, key => null) { Provider = SyncedLyrics.Lrclib };
        await preload.WarmQueue(before, queued);
        Assert(!preload.HasLyrics && requests == 1, "queue preparation never publishes to the playing track");
        await preload.WarmQueue(before, replacement);
        await preload.ApplyTrack(replacement);
        Assert(preload.Lines[0].Text == replacement.Title && requests == 2, "queue replacement consumed without new request");
        await preload.WarmPair(before, queued, replacement);
        Assert(preload.QueueStatus.Contains("第 2 首就緒"), "second slot ready");
        await preload.ApplyTrack(queued);
        Assert(preload.QueueStatus.Contains("第 1 首就緒"), "promote second slot on skip");
        var reorder = new SyncedLyrics((song, ct) =>
        {
            requests++;
            var result = SyncedLyrics.Parse("[00:00]" + song.Title);
            result[0].RecordingLength = song.Length;
            result[0].Source = SyncedLyrics.Lrclib;
            return result;
        }, key => null) { Provider = SyncedLyrics.Lrclib };
        var shuffled = Sample("Shuffled", 0, DateTimeOffset.UtcNow);
        requests = 0;
        await reorder.UpdateQueue(before, queued, replacement);
        await reorder.UpdateQueue(before, Sample("Queued", 0, DateTimeOffset.UtcNow), shuffled);
        Assert(requests == 3 && reorder.QueueStatus.Contains("第 2 首就緒"), "refresh only the second queue slot after shuffle");
        await reorder.ApplyTrack(shuffled);
        Assert(requests == 3 && reorder.Lines[0].Text == shuffled.Title, "double skip uses updated second slot");
        await reorder.ApplyTrack(Sample(replacement.Title, 0, shuffled.Updated.AddSeconds(1)));
        Assert(requests == 4 && reorder.Lines[0].Text == replacement.Title, "removed queue item cannot be reused");
        var edit = Sample("Queued", 0, DateTimeOffset.UtcNow, 210);
        Assert(!SyncedLyrics.SameQueueRecording(edit, queued), "same name with different duration refreshes queue");
        await reorder.UpdateQueue(before, queued, replacement);
        await reorder.UpdateQueue(before, edit, replacement);
        await reorder.ApplyTrack(edit);
        Assert(reorder.Lines[0].RecordingLength == 210 && requests == 8, "rebuild queue on recording change");
        Assert(SyncedLyrics.QueueDepth(2,0,3,100) == 3 && SyncedLyrics.QueueDepth(3,0,3,5000) == 1 &&
            SyncedLyrics.QueueDepth(2,5,5,100) == 1 && SyncedLyrics.QueueDepth(0,0,0,0) == 2, "adaptive depth respects latency and cache");
        var tailSong = Sample("Tail", 0, DateTimeOffset.UtcNow);
        await reorder.UpdateQueue(before, queued, replacement, tailSong);
        int preparedCount = requests;
        Assert(reorder.QueueStatus.Contains("第 3 首就緒"), "three consecutive queue slots prepared");
        await reorder.ApplyTrack(tailSong);
        Assert(reorder.Lines[0].Text == "Tail" && requests == preparedCount, "direct third slot handoff");
        var other = Sample("Queued", 0, DateTimeOffset.UtcNow);
        other.Artist = "Different";
        Assert(!SyncedLyrics.SameQueueSong(queued, other), "reject another artist with identical title");
        other.Artist = queued.Artist;
        other.Player = SyncedLyrics.BrowserPlayer;
        Assert(!SyncedLyrics.SameQueueSong(queued, other), "do not transfer Spotify preload to browser");
        Assert(!SyncedLyrics.ValidRecording(preload.Lines, 0) && !SyncedLyrics.ValidRecording(preload.Lines, 185),
            "reject unknown duration or a different recording");
        var localFirst = new SyncedLyrics((song, ct) => preload.Lines, key => SyncedLyrics.Parse("[00:00]Imported"))
            { Provider = SyncedLyrics.Lrclib };
        await localFirst.WarmQueue(before, queued);
        await localFirst.ApplyTrack(queued);
        Assert(localFirst.Lines[0].Text == "Imported", "import takes priority over prepared online lyrics");
        Func<int,double,List<SyncedLyrics.Line>> sample = (source, shift) => Enumerable.Range(0, 8)
            .Select(i => new SyncedLyrics.Line { Source = source, Text = "anchor" + (char)('a'+i), Seconds = 5*i + shift }).ToList();
        var single = Sample("Example", 0, DateTimeOffset.UtcNow, 240);
        single.Album = "Example (Single Edit)";
        var longIntro = Enumerable.Range(0, 16).Select(n => new SyncedLyrics.Line {
            Text = "phrase" + (char)('a'+n), Seconds = 40 + 11*n, Source = SyncedLyrics.Lrclib }).ToList();
        var shortIntro = longIntro.Select(line => new SyncedLyrics.Line { Text = line.Text,
            Source = SyncedLyrics.QQMusic, RecordingLength = 240, Seconds = line.Seconds - 15.8 }).ToList();
        Assert(SyncedLyrics.PossibleSingleEdit(single, longIntro) &&
            Math.Abs(SyncedLyrics.IntroDifference(longIntro, shortIntro, single.Length) - 15.8) < 0.01,
            "single release with a stable missing introduction across three sections");
        single.Title = "Example - Radio Edit";
        single.Album = "Example";
        Assert(SyncedLyrics.PossibleSingleEdit(single, longIntro), "radio edit of the matching album");
        Assert(SyncedLyrics.RecordingScore(shortIntro, 240) > SyncedLyrics.RecordingScore(shortIntro, 260), "duration breaks incomplete coverage ties");
        single.Album = "Unrelated album";
        Assert(!SyncedLyrics.PossibleSingleEdit(single, longIntro) &&
            SyncedLyrics.IntroDifference(longIntro, shortIntro, 300) == 0, "do not replace another album or recording");
        shortIntro[9].Seconds += 8;
        Assert(SyncedLyrics.IntroDifference(longIntro, shortIntro, 240) == 0, "reject a cut inside a verse");
        bool partial;
        Assert(SyncedLyrics.ChoosePrepared(null, shortIntro, 240, out partial) == shortIntro && partial &&
            SyncedLyrics.ChoosePrepared(null, shortIntro, 246, out partial) == null,
            "quick queue handoff validates duration before final selection");
        Assert(SyncedLyrics.ChoosePrepared(shortIntro, null, 240, out partial) == shortIntro && !partial,
            "prefer completed selection to speculative timing");
        Func<int,double,List<SyncedLyrics.Line>> clockSeries = (id, rate) => Enumerable.Range(0,16)
            .Select(n => new SyncedLyrics.Line { Source = id, RecordingLength = 180,
                Seconds = (10 + 10*n) * (1+rate), Text = "point"+(char)('a'+n) }).ToList();
        var hinge = clockSeries(1,0);
        foreach (var point in hinge) point.Seconds += Math.Max(0, point.Seconds-90)*.008;
        var leftClock = clockSeries(2,0);
        var rightClock = clockSeries(3,0);
        var segmentClock = new SyncedLyrics();
        Assert(!SyncedLyrics.FitSegments(hinge,new[]{leftClock,leftClock},180) &&
            SyncedLyrics.FitSegments(hinge,new[]{leftClock,rightClock},180) &&
            Math.Abs(segmentClock.Calibrated(60,hinge)-60)<.001 &&
            Math.Abs(segmentClock.Calibrated(150,hinge)-150.48)<.001, "two clocks support continuous second-half drift");
        rightClock[7].Seconds += 1;
        Assert(!SyncedLyrics.FitSegments(clockSeries(1,0), new[]{leftClock,rightClock},180),
            "reject a splice when fitting two segments");
        var nearAlbum = new Dictionary<string,object>{{"duration",180.4},{"album_name","Morning"}};
        Assert(SyncedLyrics.RecordingDistance(SyncedLyrics.Kugou, nearAlbum,
            new SyncedLyrics.Track{Album="Morning",Duration=180}) < 0, "album resolves close catalog durations");
        var drift = clockSeries(1,.005);
        var refA = clockSeries(2,0);
        var refB = clockSeries(3,0);
        Assert(!SyncedLyrics.FitDrift(drift, new[] {refA, refA},180) &&
            SyncedLyrics.FitDrift(drift, new[] {refA,refB},180) &&
            Math.Abs(new SyncedLyrics().Calibrated(120,drift)-120.6)<.001, "calibrate gradual drift only with two independent clocks");
        refB[7].Seconds += 3;
        Assert(!SyncedLyrics.FitDrift(clockSeries(1,.005),new[] {refA,refB},180), "reject a local jump instead of stretching lyrics");
        Assert(Romanization.ConvertLine("앞일",false) == "amnil" &&
            Romanization.ConvertLine("Hello사랑해",false) == "Hello saranghae" &&
            Romanization.ConvertLine("2人",true) == "futari", "counter, nasal insertion and English boundaries");
        Assert(SyncedLyrics.TaiwanTranslation("视频和出租车") == "影片和計程車", "Taiwan vocabulary in translations");
        var late = sample(1, 0.5);
        var first = sample(2, 0);
        var second = sample(4, 0);
        Assert(SyncedLyrics.ConsensusOffset(late, new[] { first, second }) == 0.5, "consistent independent clocks");
        Assert(SyncedLyrics.ConsensusOffset(late, new[] { first, first }) == 0, "duplicate clocks cannot vote twice");
        second[4].Seconds += 1;
        Assert(SyncedLyrics.ConsensusOffset(late, new[] { first, second }) == 0, "reject drifting clocks");
        first[0].Reading = "anchor";
        Assert(SyncedLyrics.SourceQuality(first) > SyncedLyrics.SourceQuality(late), "reading coverage tie break");
        var profileValues = new int[24];
        profileValues[2] = 500;
        profileValues[3] = 280;
        profileValues[8] = SyncedLyrics.RowChoices[0];
        Assert(Overlay.ValidProfile(profileValues), "extended game profile");
        profileValues[12] = Overlay.Limits.Length;
        Assert(!Overlay.ValidProfile(profileValues), "reject invalid frame limit");
        for (int mode = 0; mode < 4; mode++)
            Assert(LyricsFrame.MotionPosition(0, mode, 2) == 0 && LyricsFrame.MotionPosition(1, mode, 2) == 1,
                "motion endpoints " + mode);
        Assert(LyricsFrame.MotionPosition(.8f, 3, 2) > 1, "elastic overshoot");
        Assert(Overlay.ValidProfile(new[] { -200, 10, 500, 280, 1, 1 }) &&
            !Overlay.ValidProfile(new[] { 0, 0, 500, 280, 99, 1 }), "profile bounds and preset validation");
        Assert(Romanization.ConvertLine("何時から何時まで", true) == "nanjikarananjimade" &&
            Romanization.ConvertLine("何時からか", true) == "itsukaraka", "distinguish clock ranges from indefinite time");
        Assert(Romanization.ConvertLine("색연필", false) == "saengnyeonpil" &&
            Romanization.ConvertLine("꽃잎", false) == "kkonnip", "compound nasal insertion");
        var rows = SyncedLyrics.Parse("[00:01]Hello\n[00:02]朝の空\n[00:03]안녕하세요\n[00:05]Hello\n[00:06]World");
        foreach (var row in rows) row.Source = SyncedLyrics.Lrclib;
        rows[4].Chinese = "世界";
        var engine = new SyncedLyrics { Translation = SyncedLyrics.OnlineTranslation };
        var context = SyncedLyrics.Parse("[00:01]One\n[00:02]Two\n[00:04]Three\n[00:05]Four");
        foreach (var row in context) row.Source = SyncedLyrics.Lrclib;
        context[2].Chinese = "三";
        var lengths = new List<int>();
        await engine.TranslateMissing(context, CancellationToken.None, (batch, token, language) =>
        {
            lengths.Add(batch.Length);
            return null;
        });
        Assert(lengths.SequenceEqual(new[] { 2, 1 }), "keep adjacent missing lines without crossing a known translation");
        var languages = new List<string>();
        await engine.TranslateMissing(rows, CancellationToken.None, (batch, token, language) =>
        {
            languages.Add(language);
            Assert(batch.Length == 1, "deduplicate repeated lines and skip existing translations");
            return new[] { language == "en" ? "哈囉" : language == "ja" ? "早晨的天空" : "你好" };
        });
        Assert(languages.SequenceEqual(new[] { "en", "ja", "ko" }) && rows[0].Chinese == rows[3].Chinese &&
            rows[1].Chinese == "早晨的天空" && rows[2].Chinese == "你好" && rows[4].Chinese == "世界",
            "route mixed-language lyrics back to each original timestamp");
        var local = SyncedLyrics.Parse("[00:00]Private");
        await engine.TranslateMissing(local, CancellationToken.None, delegate { throw new Exception("local upload"); });
        Assert(local[0].Chinese == null, "never send imported lyrics to a translator");
        var test = SyncedLyrics.Parse("[00:00]Hello\n[00:01]Again");
        foreach (var row in test) row.Source = SyncedLyrics.Kugou;
        await engine.TranslateMissing(test, CancellationToken.None, delegate { return new[] { "只有一行" }; });
        Assert(test.All(x => x.Chinese == null), "a merged translation cannot shift the next cue");
        var collapsed = SyncedLyrics.Parse("[00:00]Sunny day\n[00:02]Dark night\n[00:04]Blue sky");
        foreach (var row in collapsed) row.Source = SyncedLyrics.Lrclib;
        await engine.TranslateMissing(collapsed, CancellationToken.None, (batch, token, language) =>
            batch.Length > 1 ? new[] { "重複", "重複", "重複" } :
            new[] { batch[0] == "Sunny day" ? "晴天" : batch[0] == "Blue sky" ? "藍天" : "夜晚" });
        Assert(collapsed[0].Chinese == "晴天" && collapsed[2].Chinese == "藍天", "retry collapsed duplicate translations");
        var stanza = SyncedLyrics.Parse("[00:00]One\n[00:01]Two\n[00:02]Three\n[00:03]Four\n[00:04]Five");
        foreach (var row in stanza) row.Source = SyncedLyrics.Lrclib;
        int attempts = 0;
        await engine.TranslateMissing(stanza, CancellationToken.None, (batch, token, language) =>
        {
            attempts++;
            return batch.Length == 3 ? new[] { "三", "四", "五" } : null;
        });
        Assert(attempts == 3 && stanza[0].Chinese == null && stanza[1].Chinese == null &&
            stanza[2].Chinese == "三" && stanza[4].Chinese == "五", "split merged stanza once without shifting cue indices");
        await engine.TranslateMissing(test, CancellationToken.None, delegate { throw new WebException(); });
        Assert(test[0].Text == "Hello" && test[0].Chinese == null, "translation failure leaves the original visible");
        using (var cancel = new CancellationTokenSource())
        {
            try
            {
                await engine.TranslateMissing(test, cancel.Token, delegate
                {
                    cancel.Cancel();
                    return new[] { "舊", "歌" };
                });
                Assert(false, "late translations must be cancelled");
            }
            catch (OperationCanceledException)
            {
                Assert(test.All(x => x.Chinese == null), "ignore a late translation after cancellation");
            }
        }
    }

    private static void CheckRowOptions()
    {
        Assert(SyncedLyrics.SongKey("Echo (Featuring Guest)", "Test") == "echo" &&
            SyncedLyrics.SongKey("Echo (Live)", "Test") != "echo", "guest credits preserve recording variants");
        Assert(SyncedLyrics.SongKey("Gunjō", "YOASOBI") == SyncedLyrics.SongKey("ぐんじょう", "YOASOBI") &&
            SyncedLyrics.SongKey("밤편지 (Through the Night)", "IU") == "밤편지", "artist scoped multilingual titles");
        Assert(Romanization.OfflineJapanese("奈落の").Replace(" ", "") == "narakuno" &&
            Romanization.OfflineJapanese("褪せる") == "aseru" &&
            Romanization.OfflineJapanese("雨催い 潮騒 突風") == "amamoyoi shiosai toppuu" &&
            Romanization.OfflineJapanese("梦を").Replace(" ", "") == "yumeo",
            "read compounds, inflected stems and simplified catalogue glyphs");
        Assert(Romanization.OfflineJapanese("学校へ").Trim() == "gakkou e" &&
            Romanization.OfflineJapanese("わたしは").Trim() == "watashi wa" &&
            Romanization.OfflineJapanese("生まれる 生きる") == "umareru ikiru", "Japanese segmentation and inflection");
        Assert(Romanization.ConvertLine("五月二十日", true) == "gogatsu hatsuka" &&
            Romanization.ConvertLine("4月1日", true) == "shigatsu tsuitachi", "calendar readings preserve irregular days");
        Assert(Romanization.ConvertLine("｜明日香《あすか》", true) == "asuka", "explicit name reading");
        Assert(Romanization.ReadKana("イェー グェ グウェ") == "yee gwe guwe", "extended kana and long vowel");
        Assert(Romanization.ConvertLine("밥 먹어 할 수 끝", false) == "bam meogeo hal ssu kkeut", "spaced nasal and tense consonants");
        Assert(Romanization.ConvertLine("옷, 나", false) == "ot, na", "no sandhi across punctuation");
        Assert(Romanization.ReadKana("ｽｰﾊﾟｰ ケーキ") == "suupaa keeki", "normalize extended vowels");
        Assert(Romanization.ConvertLine("국물 신라 읽고 값이 앉히다", false) == "gungmul silla ilkko gapssi anchida",
            "Korean nasal, liquid, cluster liaison and aspiration");
        Assert(Romanization.ConvertLine("다시보고싶어", false) == "dasi bogo sipeo", "recover Korean spacing");
        Assert(Romanization.Review("キャット", "bad", "kyatto") == "kyatto" &&
            Romanization.Review("学校へ", "gakkou he", "gakkou e") == "gakkou e" &&
            Romanization.Review("未知", "michi", null) == "michi", "audit stale readings without dropping unknown names");
        Assert(Romanization.ReadKana("フュ デュ クァ") == "fyu dyu kwa", "extended katakana");
        Assert(Romanization.ReadKana("がっこう キャット コーヒー") == "gakkou kyatto koohii", "kana clusters, stops and long vowels");
        Assert(Romanization.ConvertLine("안녕하세요", false) == "annyeonghaseyo" &&
            Romanization.ConvertLine("한국어 같이 좋아", false) == "hangugeo gachi joa", "Korean liaison and palatalization");
        Assert(Romanization.ConvertLine("많아 싫어", false) == "mana sireo", "weak h before vowels");
        Assert(Romanization.ConvertLine("오늘 Love", false) == "oneul Love", "keep mixed English");
        Assert(Romanization.ConvertLine("晴天", false) == null && Romanization.ConvertLine("English", true) == null,
            "no duplicate text on Chinese or English cues");
        Assert(Romanization.ConvertLine("一輪草", true) == "ichirinsou" &&
            Romanization.OfflineJapanese("一輪草") == "ichirinsou", "flower name uses compound pronunciation");
        Assert(Romanization.ConvertLine("晴るる原", true) == "haruru hara" &&
            Romanization.ConvertLine("詠む歌や", true) == "yomu uta ya", "contextual Japanese readings");
        Assert(Romanization.CorrectReading("一輪草", "ichirin kusa") == "ichirinsou" &&
            Romanization.CorrectReading("晴るる原", "haruru gen") == "haruru hara" &&
            Romanization.CorrectReading("詠む歌や", "yomu kaya") == "yomu uta ya" &&
            Romanization.CorrectReading("原作", "gen") == "gen", "repair cached readings only in context");
        Assert(Romanization.ConvertLine("電車が走る", true) != null, "Japanese without a language pack");
        Assert(Romanization.OfflineJapanese("小さく丸まって").Replace(" ", "") == "chiisakumarumatte",
            "adjective and gemination across a dictionary boundary");
        Assert(Romanization.OfflineJapanese("なにを怖がってるの").Replace(" ", "") == "naniokowagatteruno",
            "kana prefix and conjugated kanji on an offline cue");
        Assert(Romanization.OfflineJapanese("理屈と張り付いた").Replace(" ", "") == "rikutsutoharitsuita",
            "compound nouns and inflections use embedded readings");
        Assert(Romanization.OfflineJapanese("龘と電車").Contains("densha"), "an unknown name keeps the remaining reading");
        Assert(SyncedLyrics.SongKey("Can’t (feat. Guest)", "A") == SyncedLyrics.SongKey("Cant", "A") &&
            SyncedLyrics.SongKey("Idol", "YOASOBI") == SyncedLyrics.SongKey("アイドル", "YOASOBI") &&
            SyncedLyrics.SongKey("Idol", "Other") != SyncedLyrics.SongKey("アイドル", "Other"), "scope title aliases to the artist");
        foreach (var version in new[] { "Live", "Remix", "TV Size", "Acoustic", "Clean", "Explicit" })
            Assert(SyncedLyrics.SongKey("Sample (" + version + ")", "A") != "sample", "preserve version " + version);
        Assert(SyncedLyrics.SongKey("Ｕ．Ｓ．Ａ．（feat. Guest）", "Artist") == "usa" &&
            SyncedLyrics.SongKey("Sample ft. Guest", "Artist") == "sample", "normalize full-width guest credits and initials");
        Assert(SyncedLyrics.CatalogTitle("Peace Sign", "Kenshi Yonezu") == "ピースサイン" &&
            SyncedLyrics.CatalogTitle("Kanden", "米津玄師") == "感電" &&
            SyncedLyrics.CatalogTitle("Peace Sign", "Other") == "Peace Sign", "catalog aliases preserve Japanese spelling");
        Assert(SyncedLyrics.SongKey("Sample (TV Size)", "A") == SyncedLyrics.SongKey("Sample - TV Edit", "A") &&
            SyncedLyrics.SongKey("Sample (OP)", "A") != SyncedLyrics.SongKey("Sample (ED)", "A") &&
            SyncedLyrics.SongKey("Sample (Full Version)", "A") != SyncedLyrics.SongKey("Sample (TV Size)", "A"),
            "distinguish animation cuts");
        var partialSong = new SyncedLyrics.Record { trackName = "Demo", artistName = "A", duration = 100,
            syncedLyrics = "[00:01]start" };
        var completeSong = new SyncedLyrics.Record { trackName = "Demo", artistName = "A", duration = 100,
            syncedLyrics = "[00:01]start\n[00:45]middle\n[01:30]finish" };
        Assert(SyncedLyrics.BestLyrics(new[] { partialSong, completeSong }, "Demo", "A & B", "", 100).Count == 3,
            "prefer complete lyrics among equally close recordings");
        Assert(SyncedLyrics.SameRecordingTitle("カラフル", "Karafuru", "Artist", 180) &&
            !SyncedLyrics.SameRecordingTitle("カラフル", "Karafuru", "Artist", 0) &&
            !SyncedLyrics.SameRecordingTitle("カラフル (Live)", "Karafuru", "Artist", 180),
            "use kana aliases only for identified recordings");
        Assert(!SyncedLyrics.SameRecordingTitle("Song (feat. A)", "Song ft. B", "Artist", 160) &&
            SyncedLyrics.SameRecordingTitle("Song (feat. A)", "Song ft. A", "Artist", 160),
            "reject conflicting featured artist credits");
        Assert(SyncedLyrics.SongKey("불티 (Spark)", "태연 (TAEYEON)") == SyncedLyrics.SongKey("Spark", "TAEYEON") &&
            SyncedLyrics.SongKey("불티 (Live)", "태연") != SyncedLyrics.SongKey("Spark", "TAEYEON") &&
            SyncedLyrics.SongKey("Spark", "태연 (Cover Band)") != SyncedLyrics.SongKey("불티", "태연"),
            "recognize bilingual artist credits without ignoring conflicting credits or edits");
        var rests = SyncedLyrics.Parse("[00:00]start\n[00:25]end");
        Assert(SyncedLyrics.CountIn(rests, 1, 22.4, 40) == 3 && SyncedLyrics.CountIn(rests, 1, 24.2, 40) == 1 &&
            SyncedLyrics.CountIn(rests, 1, 12, 40) == 0, "count only the last three seconds of a long break");
        var repeated = SyncedLyrics.Parse("[00:01]repeat\n[00:03]repeat\n[00:06]repeat");
        foreach (var cue in repeated) cue.Source = 1;
        repeated[0].Chinese = "重複";
        repeated[1].Chinese = "另一種說法";
        Assert(!SyncedLyrics.FillRepeated(repeated) && repeated[2].Chinese == null, "do not guess conflicting translations");
        repeated[1].Chinese = null;
        Assert(SyncedLyrics.FillRepeated(repeated) && repeated[2].Chinese == "重複", "reuse consistent translations");
        Assert(Romanization.ConvertLine("너를사랑해", false) == "neoreul saranghae", "split Korean phrases");
        Assert(Romanization.OfflineJapanese("何時").Trim() == "nanji" &&
            Romanization.OfflineJapanese("何を").Trim() == "nani o", "distinguish time counter from object particle");
        var smoothClock = new SpotifyTimeline();
        var epoch = DateTimeOffset.UtcNow;
        smoothClock.Accept(Sample("smooth", 10, epoch), epoch);
        var corrected = Sample("smooth", 11.12, epoch.AddSeconds(1));
        smoothClock.Accept(corrected, epoch.AddSeconds(1));
        Assert(Math.Abs(corrected.PositionAt(epoch.AddSeconds(1)) - 11) < 0.001 &&
            Math.Abs(corrected.PositionAt(epoch.AddSeconds(1.5)) - 11.62) < 0.001, "ease drift then converge");
        var fastCue = SyncedLyrics.Parse("[00:01]あした");
        var lateCue = SyncedLyrics.Parse("[00:01.05]あした");
        lateCue[0].Reading = "ashita";
        using (var shown = new ManualResetEventSlim())
        {
            var enriched = SyncedLyrics.FastSelection(SyncedLyrics.OriginalOnly, CancellationToken.None, (id, ct) =>
            {
                if (id == SyncedLyrics.Kugou) return fastCue;
                if (id != SyncedLyrics.NetEase || !shown.Wait(1500, ct)) return null;
                Thread.Sleep(35);
                return lateCue;
            }, (id, items) => { if (id == SyncedLyrics.Kugou) shown.Set(); }, true);
            Assert(enriched == fastCue && enriched[0].Reading == "ashita" && enriched[0].Chinese == null,
                "a late source can supply reading after the original is visible with translation disabled");
        }
        var sparse = SyncedLyrics.Parse("[00:01]one\n[00:02]two\n[00:03]three\n[00:04]four");
        var rich = SyncedLyrics.Parse("[00:01]one\n[00:02]two\n[00:03]three\n[00:04]four");
        sparse[0].Chinese = "一";
        rich[1].Chinese = "二"; rich[2].Chinese = "三"; rich[3].Chinese = "四";
        var selected = SyncedLyrics.FastSelection(SyncedLyrics.ExistingTranslation, CancellationToken.None,
            (id, ct) => id == SyncedLyrics.Kugou ? sparse : id == SyncedLyrics.NetEase ? rich : null, (id, rowsFound) => {});
        Assert(selected == rich && SyncedLyrics.TranslationShare(selected) == 1, "rank by coverage and fill complementary translations");
        Assert(SyncedLyrics.SongKey("Four Seasons", "Taeyeon") == SyncedLyrics.SongKey("사계", "태연") &&
            SyncedLyrics.CatalogTitle("Gurenge", "LiSA") == "紅蓮華", "Korean and Japanese recording aliases");
        Assert(Romanization.ConvertLine("놓는 같이 닫히다", false) == "nonneun gachi dachida", "Korean nasalization and palatalized h");
        Assert(JapaneseAnalyzer.Read("本を読んでいる") == "hon o yonde iru" &&
            JapaneseAnalyzer.Read("学校へ行った") == "gakkou e itta" &&
            JapaneseAnalyzer.Read("空を飛んだ") == "sora o tonda", "IPADIC inflection and particle costs");
        Assert(Romanization.ConvertLine("手紙を書いた Love", true) == "tegami o kaita Love",
            "keep Latin fragments between Japanese phrases");
        Assert(Romanization.ConvertLine("一人行く", true).Replace(" ", "") == "hitoriiku",
            "one person before motion verb");
        Assert(Romanization.Review("青い空", "a o i so ra", "aoi sora") == "aoi sora" &&
            Romanization.Review("사랑해요", "sa rang hae yo", "saranghaeyo") == "saranghaeyo",
            "repair syllable spacing only with identical pronunciation");
        Assert(Romanization.Review("今日", "kyō", "kyou") == "kyō" &&
            Romanization.Review("明日は", "wrong cue", "ashita wa") == "ashita wa" &&
            Romanization.Review("未知", "HTTPS://invalid", null) == null, "reading confidence and invalid cache entries");
        Assert(Romanization.ConvertLine("강아지 희망 앉고 싫니", false) == "gangaji himang ankko silli" &&
            Romanization.ConvertLine("사랑하고있어", false) == "saranghago isseo", "Korean complex finals, vowels and auxiliary spacing");
        var readings = new Dictionary<string,string> {
            {"君の声","kimi no koe"}, {"今日も","kyou mo"}, {"雨が降った","ame ga futta"},
            {"学校へ行った","gakkou e itta"}, {"電車で行く","densha de iku"}, {"きゃっと","kyatto"},
            {"국물","gungmul"}, {"꽃이","kkochi"}, {"같이","gachi"}, {"좋아","joa"},
            {"설날","seollal"}, {"밟다","baptta"}, {"넓다","neoltta"}, {"한국말","hangungmal"}
        };
        foreach (var entry in readings)
        {
            string value = Romanization.ConvertLine(entry.Key, true);
            var ends = Romanization.Align(entry.Key, value);
            Assert(value == entry.Value && ends != null && ends[entry.Key.Length] == value.Length,
                "reading and verified end boundary " + entry.Key);
        }
        Assert(Romanization.Align("학교", "different") == null &&
            Romanization.Align("きゃっと", "kyatto")[2] == 3, "no fabricated boundary for unmatched or contracted syllables");
        var korean = SyncedLyrics.Parse("[00:00]<00:00>강<00:01>아<00:03>지<00:05>")[0];
        korean.Reading = "gangaji";
        korean.ReadingEnds = Romanization.Align(korean.Text, korean.Reading);
        var mapped = KaraokeMask.ReadingWords(korean, korean.Words, korean.Reading);
        Assert(mapped.Length == 3 && mapped[0].Until == 4 && mapped[1].Until == 5 &&
            mapped[1].Start == 1 && mapped[1].End == 3 && korean.Words[0].Until == 1,
            "Korean liaison maps to reading width and exact source times without mutating original");
        var compound = SyncedLyrics.Parse("[00:00]<00:00>今<00:01>日<00:02>も<00:03>")[0];
        compound.Reading = "kyou mo";
        compound.ReadingEnds = Romanization.Align(compound.Text, compound.Reading);
        var groups = KaraokeMask.ReadingWords(compound, compound.Words, compound.Reading);
        Assert(groups.Length == 2 && groups[0].Until == 4 && groups[0].Start == 0 && groups[0].End == 2 &&
            KaraokeMask.ReadingWords(compound, compound.Words, "stale") == null,
            "group indivisible Japanese compound and invalidate stale mapping");
        Assert(Romanization.ConvertLine("8分後",true).Replace(" ","").StartsWith("happun") &&
            Romanization.ConvertLine("明日(あした)",true) == "ashita", "Japanese minutes and explicit parenthesized readings");
        Assert(Romanization.ConvertLine("음악 리듬",false) == "eumang nideum", "cross-word nasalization before Korean rieul");
        var mixedCn = new SyncedLyrics.Line { Text = "我们听见了" };
        mixedCn.PrepareDisplay(false);
        Assert(mixedCn.Display == "我們聽見了" && mixedCn.Text == "我们听见了" &&
            !SyncedLyrics.StrongChinese("夢を見た"), "convert Chinese cues in bilingual tracks without changing Japanese");
        Assert(SyncedLyrics.TaiwanTranslation("给我打电话") == "打電話給我", "natural telephone phrasing");
        Assert(GameLoad.Limit(0,true,2) == 90 && GameLoad.Limit(144,true,4) == 60 &&
            GameLoad.Limit(60,true,2) == 60 && GameLoad.Limit(165,false,4) == 165,
            "GPU pressure respects manual limits and restores on leaving game");
        Assert(Romanization.ConvertLine("君が一人", true).EndsWith("hitori") &&
            Romanization.ConvertLine("二人の", true).Replace(" ","") == "futarino" &&
            Romanization.Align("二人の", "futari no")[2] == 6 &&
            Romanization.Review("二人の", "ninin no", "futari no") == "futari no",
            "native person counters keep end boundaries and replace a stale suffix reading");
        Assert(Romanization.ConvertLine("真⿊", true) == "makkuro", "normalize a compatibility radical before Japanese analysis");
        var gpuMonitor = new GameLoad();
        gpuMonitor.Poll(true);
        gpuMonitor.Observe(96);
        Assert(gpuMonitor.Cap(144) == 90, "cap first saturated GPU interval");
        gpuMonitor.Observe(98);
        Assert(gpuMonitor.Cap(144) == 60, "cap sustained GPU saturation");
        gpuMonitor.Observe(65);
        gpuMonitor.Observe(60);
        gpuMonitor.Observe(60);
        Assert(gpuMonitor.Cap(144) == 144, "restore requested GPU limit after recovery");
        gpuMonitor.Observe(99);
        gpuMonitor.Poll(false);
        Assert(gpuMonitor.Cap(0) == 0 && gpuMonitor.Last < 0, "leaving game discards pressure");
        var cleanRows = SyncedLyrics.Parse("[00:05]甲乙丙丁\n[00:08]下一句\n[00:10]\n[00:20]末段");
        Assert(SyncedLyrics.DisplayIndex(cleanRows, 4.9, 30, 1) == SyncedLyrics.Hidden &&
            SyncedLyrics.DisplayIndex(cleanRows, 4.5, 30, 2) == 0 &&
            SyncedLyrics.DisplayIndex(cleanRows, 7.9, 30, 3) == 0 &&
            SyncedLyrics.DisplayIndex(cleanRows, 19, 30, 3) == 3, "clean lead-in after intro and silence only");
        Assert(KaraokeMask.Estimate(cleanRows[0], 8).Length == 4 && cleanRows[0].Words == null,
            "Chinese highlight estimates remain separate from real timing");
        Assert(LineWrap.Break("今天明天後天", 5) < 5, "avoid a lone trailing character");
        Assert(UpdateWorker.FailureKind(new TimeoutException("private")).Contains("逾時") &&
            !UpdateWorker.FailureKind(new IOException("private")).Contains("private"), "rollback category omits private details");
        var heldBeat = KaraokeMask.Estimate(SyncedLyrics.Parse("[00:00]きっと…ね！")[0], 4);
        Assert(heldBeat[1].End - heldBeat[1].Start < heldBeat[0].End &&
            heldBeat[2].End < heldBeat[3].Start && Math.Abs(heldBeat[3].End - 4) < 0.001,
            "brief gemination, internal pause and final hold");
        var spoken = SyncedLyrics.Parse("[00:01]go, tomorrow now")[0];
        var beats = KaraokeMask.Estimate(spoken, 3);
        Assert(beats.Length == 3 && beats[0].End < beats[1].Start &&
            beats[1].End - beats[1].Start > beats[0].End - beats[0].Start && spoken.Words == null,
            "English estimates use syllables and pauses without caching synthetic words");
        Assert(KaraokeMask.Estimate(SyncedLyrics.Parse("[00:01]きょう")[0], 3).Length == 2,
            "keep Japanese contracted sounds together");
        var rapid = SyncedLyrics.Parse("[00:01.00]あ\n[00:01.20]い\n[00:01.40]う");
        SyncedLyrics.AttachReadings(rapid, SyncedLyrics.Parse("[00:01.19]i"));
        SyncedLyrics.AttachTranslations(rapid, SyncedLyrics.Parse("[00:01.19]中間"));
        Assert(rapid.Count(x => x.Chinese != null || x.Reading != null) == 1 &&
            rapid[1].Chinese == "中間" && rapid[1].Reading == "i", "one reading and translation per rapid cue");
        var dense = SyncedLyrics.Parse("[00:01.00]go fast now\n[00:01.40]next");
        SyncedLyrics.AttachYrc(dense, "[1000,400](1000,105,0)go (1105,115,0)fast (1220,175,0)now");
        Assert(dense[0].Words.Length == 3 && Math.Abs(dense[0].Words[2].Start - 1.22) < 0.001,
            "preserve tightly spaced English word boundaries");
        var wrong = SyncedLyrics.Parse("[00:01.00]different words");
        Assert(SyncedLyrics.PreferTimed(wrong, dense.Take(1).ToList()) == wrong,
            "matching timestamps alone cannot replace unrelated English lyrics");
        var cues = SyncedLyrics.Parse("[00:01]ねこ\n[00:03]とり\n[00:05]あめ");
        SyncedLyrics.AttachReadings(cues, SyncedLyrics.Parse("[00:01.15]neko\n[00:03.50]tori\n[00:05]ame"));
        cues[0].Chinese = "貓";
        var other = SyncedLyrics.Parse("[00:01]ねこ！\n[00:03]とり\n[00:05]くも");
        other[0].ReadingChecked = true;
        other[0].Reading = "estimate";
        SyncedLyrics.FillExtras(other, cues, false);
        Assert(other[0].Reading == "neko" && !other[0].ReadingChecked && other[0].Chinese == null,
            "a source reading replaces an estimate independently of translation");
        SyncedLyrics.FillExtras(other, cues);
        Assert(other[0].Reading == "neko" && other[0].Chinese == "貓" && cues[1].Reading == null &&
            other[2].Reading == null, "share readings and translations only on matching cues");
        RunWindowsForms(async delegate
        {
            var queue = SyncedLyrics.Parse(string.Join("\n", Enumerable.Range(0, 9)
                .Select(n => "[00:" + n.ToString("00") + "]テスト " + n)));
            var ahead = new SyncedLyrics((track, token) => queue, key => null) { Romanize = true };
            await ahead.ApplyTrack(Sample("Preload", 0.1, DateTimeOffset.UtcNow));
            for (int n = 0; n < 100 && queue[5].Reading == null; n++) await Task.Delay(20);
            Assert(queue.Take(6).All(x => x.Reading != null) && !queue[6].ReadingChecked,
                "reading prefetch stops after five future lines");
            var cycle = SyncedLyrics.Parse("[00:00]テスト\n[00:04]テスト\n[00:08]テスト");
            foreach (var item in cycle) { item.Reading = "tesuto"; item.Chinese = "測試"; }
            var cycleTime = DateTimeOffset.UtcNow;
            var playback = new SyncedLyrics((track, token) => cycle, key => null)
                { Romanize = true, Translation = SyncedLyrics.ExistingTranslation };
            await playback.ApplyTrack(Sample("Long test", 0, cycleTime));
            CheckLongPlayback(playback, cycleTime);
            var switching = new SyncedLyrics((track, token) => SyncedLyrics.Parse("[00:00]Test cue"), key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], switching))
            {
                overlay.Show();
                try
                {
                    // UtcNow can repeat on a Windows runner. Unchanged position,
                    // duration AND timestamp deliberately enter the stale-clock guard.
                    var firstStamp = DateTimeOffset.UtcNow.AddMilliseconds(-100);
                    for (int n = 0; n < 100; n++)
                    {
                        var snapshotTime = firstStamp.AddMilliseconds(n);
                        await switching.ApplyTrack(Sample("Switch " + n, 0.1, snapshotTime));
                        if (n % 10 == 0) await Task.Delay(16);
                    }
                    await Task.Delay(350);
                    Assert(switching.Title == "Switch 99" && switching.HasLyrics && switching.LineIndex == 0,
                        "100 rapid track changes leave the final recording visible");
                    await switching.ApplyTrack(Sample("Switch 100", 0.1, firstStamp.AddMilliseconds(99)));
                    Assert(!switching.HasLyrics && switching.Title == "Switch 100",
                        "identical timeline after metadata change waits without stale lyrics");
                    await switching.ApplyTrack(Sample("Switch 100", 0.1, DateTimeOffset.UtcNow));
                    Assert(switching.HasLyrics && switching.LineIndex == 0 && switching.Title == "Switch 100",
                        "first distinct timeline resumes the pending song");
                }
                finally { overlay.Close(); }
            }
            var practice = SyncedLyrics.Parse("[00:00]안녕하세요\n[00:04]キャット\n[00:08]電車が走る\n[00:12]English");
            practice[0].Reading = "broken";
            var reader = new SyncedLyrics((track, token) => practice, key => null) { Romanize = true };
            var start = DateTimeOffset.UtcNow;
            await reader.ApplyTrack(Sample("Practice", 1, start));
            for (int wait = 0; wait < 100 && practice[1].Reading == null; wait++) await Task.Delay(20);
            Assert(reader.CurrentReading == "annyeonghaseyo" && practice[1].Reading != null, "precompute next line locally");
            reader.Tick(start.AddSeconds(8));
            for (int wait = 0; wait < 100 && practice[2].Reading == null; wait++) await Task.Delay(20);
            Assert(!string.IsNullOrWhiteSpace(reader.CurrentReading),
                "Japanese analysis always yields a reading on the background thread");
            reader.Tick(start.AddSeconds(12));
            Assert(reader.CurrentReading == null, "English rows clear the preceding reading");
            var burst = SyncedLyrics.Parse(string.Join("\n", Enumerable.Range(0, 32)
                .Select(n => "[00:" + n.ToString("00") + "]오늘 " + n)));
            var seeker = new SyncedLyrics((track, token) => burst, key => null) { Romanize = true };
            var timestamp = DateTimeOffset.UtcNow;
            await seeker.ApplyTrack(Sample("Seek test", 0.1, timestamp));
            for (int n = 1; n < burst.Count; n++) seeker.Tick(timestamp.AddSeconds(n));
            for (int n = 0; n < 100 && seeker.CurrentReading == null; n++) await Task.Delay(20);
            Assert(seeker.CurrentReading == "oneul 31" && burst.Count(x => x.ReadingChecked) < 8,
                "rapid seeks skip stale reading work and finish the current cue");
            var rows = SyncedLyrics.Parse("[00:00]街の灯りが揺れる\n[00:04]夜風が頬をなでる\n[00:10]遠くで電車が走る");
            rows[1].Chinese = "晚風輕拂臉頰";
            var engine = new SyncedLyrics((track, token) => rows, key => null);
            await engine.ApplyTrack(Sample("Preview", 5, DateTimeOffset.UtcNow));
            using (var window = new Overlay(new IntPtr(1), new string[0], engine))
            {
                window.Show();
                try
                {
                    var menu = window.MenuView;
                    menu.Show(new Point(30, 30));
                    await Task.Delay(30);
                    menu.ApplyScale(96);
                    var settings = menu.SettingItems.ToArray();
                    var smart = settings.Single(x => x.Text == "智慧多語顯示");
                    var quality = settings.Single(x => x.Text == "依品質選版");
                    smart.PerformClick();
                    quality.PerformClick();
                    Assert(engine.SmartLanguage && engine.QualitySelection && !engine.Romanize && engine.Lines == rows,
                        "both menu toggles preserve active lyrics and manual options");
                    smart.PerformClick();
                    quality.PerformClick();
                    var roman = settings.Single(x => x.Text == "日韓羅馬拼音");
                    Assert(!engine.Romanize && engine.CurrentReading == null, "romanization defaults off");
                    engine.Translation = SyncedLyrics.ExistingTranslation;
                    Assert(rows[1].Reading == null, "cache-like row starts without a reading");
                    roman.PerformClick();
                    for (int wait = 0; wait < 100 && engine.CurrentReading == null; wait++) await Task.Delay(20);
                    Assert(engine.CurrentReading != null && engine.CurrentReading == rows[1].Reading && engine.CurrentTranslation == rows[1].Chinese,
                        "show reading and translation without seeking");
                    using (var three = engine.Render(new Size(820, 310), 1))
                        {
                            Assert(three != null, "render original with reading and translation");
                            var sweep = three.Tag as KaraokeMask;
                            Assert(sweep != null && sweep.HasReading, "reading and original share a sweep");
                            Assert(sweep.Advance(three, 9.9) && sweep.Advance(three, 4.1), "reading sweep seeks both ways");
                        }
                    engine.Translation = SyncedLyrics.OriginalOnly;
                    Assert(engine.CurrentReading != null && engine.CurrentTranslation == null, "reading works independently");
                    roman.PerformClick();
                    Assert(!engine.Romanize && engine.CurrentReading == null && engine.Lines == rows, "hide reading in place");
                    var karaoke = settings.Single(x => x.Text == "KTV 逐字高亮");
                    Assert(engine.Karaoke && karaoke.DropDownItems.Count == 3 &&
                        ((ToolStripMenuItem)karaoke.DropDownItems[2]).Checked, "the test engine sweeps with estimates");
                    karaoke.DropDownItems[0].PerformClick();
                    using (var plain = engine.Render(window.ClientSize, 1))
                        Assert(!engine.Karaoke && plain.Tag == null && engine.Lines == rows,
                            "disable the highlight without another network request");
                    karaoke.DropDownItems[1].PerformClick();
                    using (var timedOnly = engine.Render(window.ClientSize, 1))
                        Assert(engine.Karaoke && !engine.EstimateKaraoke && (timedOnly.Tag != null) == (engine.CurrentWords != null),
                            "timed-only KTV sweeps only lines with word timing");
                    karaoke.DropDownItems[2].PerformClick();
                    Assert(engine.Karaoke && engine.EstimateKaraoke && engine.LineIndex == 1, "turn on estimated KTV without seeking");
                    var count = settings.Single(x => x.Text == "歌詞行數");
                    var align = settings.Single(x => x.Text == "歌詞對齊");
                    Assert(engine.Centered && ((ToolStripMenuItem)align.DropDownItems[1]).Checked,
                        "center by default");
                    align.DropDownItems[0].PerformClick();
                    Assert(!engine.Centered && engine.LineIndex == 1 && engine.Lines == rows,
                        "switch to left alignment without seeking or downloading again");
                    align.DropDownItems[1].PerformClick();
                    Assert(engine.Centered, "restore centered text via the tray");
                    var provider = settings.Single(x => x.Text == "歌詞來源");
                    var language = settings.Single(x => x.Text == "繁中翻譯");
                    Assert(provider.DropDownItems.Count == 5 && language.DropDownItems.Count == 3 &&
                        count.DropDownItems.Count == 3, "row count, translation and source have independent controls");
                    count.DropDownItems[0].PerformClick();
                    Assert(engine.Single && engine.CurrentTranslation == null && engine.LineIndex == 1,
                        "single-line mode does not move the playhead");
                    language.DropDownItems[1].PerformClick();
                    await engine.ApplyTrack(Sample("Preview", 5, DateTimeOffset.UtcNow));
                    Assert(engine.Single && engine.CurrentTranslation == "晚風輕拂臉頰", "show the current translation in single-line mode");
                    count.DropDownItems[1].PerformClick();
                    Assert(engine.RowCount == 3 && engine.Translation == SyncedLyrics.ExistingTranslation,
                        "switch to three lines while keeping the translation");
                    count.DropDownItems[2].PerformClick();
                    Assert(engine.RowCount == 5 && engine.LineIndex == 1 && engine.Lines == rows,
                        "switch to five lines without seeking or downloading again");
                    count.DropDownItems[1].PerformClick();
                    menu.Close();
                    CheckPreview(engine);
                    provider.DropDownItems[SyncedLyrics.NetEase].PerformClick();
                    Assert(engine.Provider == SyncedLyrics.NetEase && !engine.HasLyrics,
                        "a new provider invalidates the cached version");
                }
                finally { window.Close(); }
            }
        });
    }

    private static int InkBands(Bitmap frame)
    {
        int bands = 0, last = -4;
        for (int y = 0; y < frame.Height; y++)
            for (int x = 0; x < frame.Width; x++)
                if (frame.GetPixel(x, y).A > 64)
                {
                    if (y - last > 4) bands++;
                    last = y;
                    break;
                }
        return bands;
    }

    private static void CheckPreview(SyncedLyrics engine)
    {
        // Use actual WinForms lyric masks on a test background, never real song content.
        const int width = 466, height = 290;
        using (var image = new Bitmap(width * 2 + 1, height * 2 + 1))
        using (var graphics = Graphics.FromImage(image))
        using (var label = new Font("Microsoft JhengHei UI", 16, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var ink = new SolidBrush(Color.FromArgb(136, 221, 209)))
        using (var rule = new Pen(Color.FromArgb(56, 79, 85)))
        {
            graphics.Clear(Color.FromArgb(15, 35, 43));
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawLine(rule, width, 0, width, image.Height);
            graphics.DrawLine(rule, 0, height, image.Width, height);
            for (int i = 0; i < 4; i++)
            {
                int x = (i % 2) * (width + 1), y = (i / 2) * (height + 1);
                engine.Single = i < 2;
                engine.Translation = i % 2;
                string name = (i < 2 ? "單行" : "三行") + (i % 2 == 1 ? " ＋ 繁中翻譯" : "原文");
                graphics.DrawString(name, label, ink, x + 24, y + 16);
                using (var frame = engine.Render(new Size(width - 36, height - 42), 1))
                {
                    int bands = InkBands(frame);
                    Assert(bands == (engine.Single ? 1 : 3) + engine.Translation,
                        "paint distinct lyric and translation rows for " + name + " (" + bands + ")");
                    graphics.DrawImageUnscaled(frame, x + (width - frame.Width) / 2, y + 20 + (height - frame.Height) / 2);
                }
            }
            if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request")
                image.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lyrics-preview.png"), ImageFormat.Png);
        }
    }
}
