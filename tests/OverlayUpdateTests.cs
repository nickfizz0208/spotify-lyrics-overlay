using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal static partial class OverlayUpdateTests
{
    private static int assertions;

    private static void Assert(bool value, string behavior)
    {
        if (!value) throw new Exception("Failed: " + behavior);
        assertions++;
        Console.WriteLine("PASS " + behavior);
    }

    private static void Reject<T>(Action action, string behavior) where T : Exception
    {
        try { action(); }
        catch (T) { Assert(true, behavior); return; }
        Assert(false, behavior);
    }

    private static string ApiResult(string tag, bool draft, bool prerelease)
    {
        return "{\"tag_name\":\"" + tag + "\",\"draft\":" + (draft ? "true" : "false") +
            ",\"prerelease\":" + (prerelease ? "true" : "false") + ",\"body\":\"release notes\",\"assets\":[" +
            Asset(tag, OverlayRelease.ArchiveName) + "," + Asset(tag, OverlayRelease.ChecksumName) + "]}";
    }

    private static string Asset(string tag, string file)
    {
        return "{\"name\":\"" + file + "\",\"size\":200,\"state\":\"uploaded\",\"browser_download_url\":\"https://github.com/" +
            OverlayRelease.Repository + "/releases/download/" + tag + "/" + file + "\"}";
    }

    private static void CheckReleasePageFallback()
    {
        var version = new Version(1, 1, 0);
        string path = "/" + OverlayRelease.Repository + "/releases/tag/v1.1.1";
        var latest = OverlayRelease.ParseReleaseRedirect(path, version);
        Assert(latest.Tag == "v1.1.1", "resolve a stable version from the official release page redirect");
        Assert(OverlayRelease.ParseReleaseRedirect(path, new Version(1, 1, 1)) == null,
            "skip a release page version that is already installed");
        Reject<InvalidDataException>(() => OverlayRelease.ParseReleaseRedirect("https://example.com" + path, version),
            "reject a release page redirect to another host");
        Reject<InvalidDataException>(() => OverlayRelease.ParseReleaseRedirect("/example/project/releases/tag/v2.0.0", version),
            "reject a redirect to another GitHub repository");
        Reject<InvalidDataException>(() => OverlayRelease.ParseReleaseRedirect(path + "-beta.1", version),
            "reject a prerelease tag from a redirect");

        Assert(OverlayRelease.Check(delegate { throw new WebException("DNS failed", WebExceptionStatus.NameResolutionFailure); },
            () => latest) == latest, "use the release page when the API hostname cannot be resolved");
        Assert(OverlayRelease.Check(delegate { throw new WebException("Timeout", WebExceptionStatus.Timeout); },
            () => latest) == latest, "use the release page when the API times out");
        Assert(OverlayRelease.Check(delegate { throw new RequestStatusException((HttpStatusCode)429, "30"); },
            () => latest) == latest, "fall back after GitHub API rate limiting");
        int calls = 0;
        Assert(UpdateWorker.RetryFileLock(32, 0) && UpdateWorker.RetryFileLock(1224, 7) &&
            !UpdateWorker.RetryFileLock(32, 8) && !UpdateWorker.RetryFileLock(1223, 0) &&
            !UpdateWorker.RetryFileLock(5, 0), "bounded rollback retry only for transient file locks");
        Assert(DesktopUpdates.PollInterval == 3600000, "hourly update interval");
        Assert(OverlayRelease.Check(delegate
        {
            if (++calls == 1) throw new WebException("offline", WebExceptionStatus.Timeout);
            return latest;
        }, delegate { throw new WebException("offline", WebExceptionStatus.ConnectFailure); }) == latest &&
            calls == 2, "one delayed retry after transient API and fallback failures");
        Reject<ArgumentException>(() => new WindowsHttpResponse(new Uri("http://github.com/"), "test", "*/*", 1000),
            "reject plaintext HTTP before opening a Windows connection");
        Reject<WebException>(() => OverlayRelease.Check(
            delegate { throw new WebException("Certificate rejected", WebExceptionStatus.TrustFailure); },
            delegate { throw new Exception("Certificate errors must remain visible."); }),
            "report certificate failures without treating the endpoint as unavailable");
    }

    private static int CheckLiveUpdateNetwork()
    {
        try
        {
            OverlayRelease.Check();
            OverlayRelease.CheckReleasePage();
            Console.WriteLine("PASS Windows reached the updater's GitHub release endpoints");
            var track = SyncedLyrics.Get<SyncedLyrics.Record>("/get?track_name=Hello&artist_name=Adele");
            if (track == null || string.IsNullOrWhiteSpace(track.syncedLyrics))
                throw new InvalidDataException("The LRCLIB test track did not return synchronized lyrics.");
            Console.WriteLine("PASS Windows downloaded synchronized lyrics from LRCLIB");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CreateArchive(string path, params string[] names)
    {
        using (var file = File.Create(path))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            foreach (string name in names)
                using (var entry = zip.CreateEntry(name).Open()) entry.WriteByte(42);
    }

    private sealed class BrokenDownload : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position != 0) throw new WebException("Connection lost.");
            buffer[offset] = 42;
            Position = 1;
            return 1;
        }
    }

    private static void CheckCore(string folder)
    {
        Version current = new Version(1, 9, 0);
        Assert(OverlayRelease.ParseVersion("1.10.0") > current, "numeric SemVer ordering");
        Assert(OverlayRelease.ParseVersion("01.0.0") == null &&
            OverlayRelease.ParseVersion("1.0") == null && OverlayRelease.ParseVersion("1.0.0-beta") == null &&
            OverlayRelease.ParseVersion("65535.1.2") == null,
            "reject unsupported and non-stable versions");
        Assert(OverlayRelease.ParseRelease(ApiResult("v2.3.4", false, false), current).Version == new Version(2, 3, 4),
            "allow update across major and minor versions");
        Assert(OverlayRelease.ParseRelease(ApiResult("v1.8.0", false, false), current) == null &&
            OverlayRelease.ParseRelease(ApiResult("v1.9.0", false, false), current) == null &&
            OverlayRelease.ParseRelease(ApiResult("v2.0.0", true, false), current) == null &&
            OverlayRelease.ParseRelease(ApiResult("v2.0.0", false, true), current) == null,
            "reject older, equal, draft and prerelease releases");
        Reject<InvalidDataException>(() => OverlayRelease.ParseRelease(
            ApiResult("v2.3.4", false, false).Replace("https://github.com/", "https://example.com/"), current),
            "reject off-origin release assets");
        Assert(OverlayRelease.TrustedUrl(new Uri("https://release-assets.githubusercontent.com/asset")) &&
            !OverlayRelease.TrustedUrl(new Uri("http://github.com/asset")) &&
            !OverlayRelease.TrustedUrl(new Uri("https://github.com.example.com/asset")) &&
            !OverlayRelease.TrustedUrl(new Uri("https://example@github.com/asset")) &&
            !OverlayRelease.TrustedUrl(new Uri("https://github.com:444/asset")), "restrict redirect protocol and host");

        string expected = new string('a', 64);
        Assert(OverlayRelease.ParseChecksum(expected + "  " + OverlayRelease.ArchiveName + "\r\n") == expected,
            "read the published SHA-256 checksum");
        Reject<InvalidDataException>(() => OverlayRelease.ParseChecksum(expected + "  another.zip"), "reject checksum for another file");
        Reject<InvalidDataException>(() => OverlayRelease.VerifyDigest(new string('b', 64), expected), "detect corrupted downloaded bytes");
        using (var output = new MemoryStream())
        {
            Reject<WebException>(() => OverlayRelease.CopyLimited(new BrokenDownload(), output, 10, 2, null, null),
                "propagate interrupted download without accepting partial bytes");
            Reject<InvalidDataException>(() => OverlayRelease.CopyLimited(new MemoryStream(new byte[] { 42 }), output, 10, 2, null, null),
                "reject incomplete response");
            Reject<InvalidDataException>(() => OverlayRelease.CopyLimited(new MemoryStream(new byte[11]), output, 10, 0, null, null),
                "reject oversized response");
        }

        string zip = Path.Combine(folder, "release.zip");
        string extracted = Path.Combine(folder, "candidate.exe");
        CreateArchive(zip, UpdateWorker.ExeName);
        OverlayRelease.Extract(zip, extracted);
        Assert(File.ReadAllBytes(extracted)[0] == 42, "extract exactly one expected EXE");
        File.Delete(extracted);
        foreach (string bad in new[] { "../SpotifyLyricsOverlay.exe", "/SpotifyLyricsOverlay.exe", "C:\\SpotifyLyricsOverlay.exe", UpdateWorker.ExeName + ":Bad" })
        {
            File.Delete(zip);
            CreateArchive(zip, bad);
            Reject<InvalidDataException>(() => OverlayRelease.Extract(zip, extracted), "reject archive path " + bad);
        }
        File.Delete(zip);
        CreateArchive(zip, UpdateWorker.ExeName, UpdateWorker.ExeName);
        Reject<InvalidDataException>(() => OverlayRelease.Extract(zip, extracted), "reject duplicate archive entry");
        File.Delete(zip);
        File.WriteAllText(zip, "broken");
        Reject<InvalidDataException>(() => OverlayRelease.Extract(zip, extracted), "reject corrupted ZIP structure");
    }

    private static void CheckReplace(string folder, bool windows)
    {
        string target = Path.Combine(folder, "installed.exe");
        string candidate = Path.Combine(folder, "candidate.exe");
        string backup = Path.Combine(folder, "backup.exe");
        string settings = Path.Combine(folder, "settings");
        File.WriteAllText(settings, "position=20,40;size=large");
        File.WriteAllText(target, "old");
        File.WriteAllText(candidate, "new");
        if (windows)
        {
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
                Reject<IOException>(() => UpdateWorker.ReplaceAndConfirm(target, candidate, backup, delegate { }, delegate { }),
                    "Windows rejects replacement while another process holds an exclusive lock");
            Assert(File.ReadAllText(target) == "old" && !File.Exists(backup), "locked installation keeps its old version");
        }
        Reject<InvalidOperationException>(() => UpdateWorker.ReplaceAndConfirm(target, candidate, backup,
            delegate { throw new InvalidOperationException("Launch failed."); }, delegate { }), "detect failed restart");
        Assert(File.ReadAllText(target) == "old" && !File.Exists(backup), "restore original after failed restart");

        File.WriteAllText(candidate, "new");
        UpdateWorker.ReplaceAndConfirm(target, candidate, backup,
            delegate { Assert(File.ReadAllText(target) == "new", "launch sees replaced executable"); }, delegate { });
        Assert(File.ReadAllText(backup) == "old", "retain old executable through successful acknowledgement");
        Assert(File.ReadAllText(settings) == "position=20,40;size=large", "leave personal files alone");
        Assert(UpdateWorker.StartupCommand(Path.Combine(folder, "name with spaces.exe")) ==
            "\"" + Path.Combine(folder, "name with spaces.exe") + "\" --startup", "quote startup path correctly");
    }

    private static void CheckWindows(string executable)
    {
        OverlayRelease.VerifyExecutable(executable, OverlayRelease.CurrentVersion);
        Reject<InvalidDataException>(() => OverlayRelease.VerifyExecutable(executable, new Version(0, 0, 0)),
            "detect an EXE whose file or assembly version disagrees with package tag");
        Authenticode.VerifyUpdate(executable, executable);
        Assert(true, "Windows evaluates release Authenticode policy");

        using (var key = Registry.CurrentUser.CreateSubKey(UpdateWorker.RunKey))
        {
            object original = key.GetValue(UpdateWorker.RunValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            RegistryValueKind kind = original == null ? RegistryValueKind.String : key.GetValueKind(UpdateWorker.RunValue);
            try
            {
                UpdateWorker.SetStartup(false);
                Assert(!UpdateWorker.StartupEnabled(), "disable startup in the current user's registry");
                UpdateWorker.SetStartup(true);
                Assert(UpdateWorker.StartupEnabled(), "enable startup without administrator rights");
                Assert((string)key.GetValue(UpdateWorker.RunValue) == UpdateWorker.StartupCommand(UpdateWorker.Executable),
                    "startup registers the quoted executable path");
            }
            finally
            {
                if (original == null) key.DeleteValue(UpdateWorker.RunValue, false);
                else key.SetValue(UpdateWorker.RunValue, original, kind);
            }
        }

        using (var active = new Mutex(false, UpdateWorker.InstanceMutex))
        {
            Assert(UpdateWorker.TryEnter(active), "first process can reserve the single-instance mutex");
            try
            {
                using (var duplicate = Process.Start(new ProcessStartInfo(executable, "--startup") { UseShellExecute = false, CreateNoWindow = true }))
                    Assert(duplicate.WaitForExit(6000) && duplicate.ExitCode == 0, "second process exits before starting another overlay");
            }
            finally { active.ReleaseMutex(); }
        }
    }

    private static void CheckProcessTransaction(string folder, string previous, string candidate, bool healthy)
    {
        string install = Path.Combine(folder, healthy ? "successful update" : "failed update");
        Directory.CreateDirectory(install);
        string target = Path.Combine(install, UpdateWorker.ExeName);
        string settings = Path.Combine(install, "personal-data.lrc");
        File.Copy(previous, target);
        File.WriteAllText(settings, "[00:01.00] settings must survive");
        string oldHash = OverlayRelease.HashFile(previous);
        string newHash = OverlayRelease.HashFile(candidate);
        try
        {
            string args = "\"" + candidate + "\" " + OverlayRelease.CurrentVersion;
            using (var original = Process.Start(new ProcessStartInfo(target, args)
            {
                UseShellExecute = false, CreateNoWindow = true
            }))
            {
                if (!original.WaitForExit(70000))
                {
                    original.Kill();
                    throw new TimeoutException("Previous version did not hand off to the updater.");
                }
                Assert(original.ExitCode == 0, "previous process exits after the updater reports ready (exit " +
                    original.ExitCode + ")");
            }

            var timeout = Stopwatch.StartNew();
            bool complete = false;
            // Allow the worker's 45-second startup deadline plus restoration and old-client launch.
            while (!complete && timeout.Elapsed < TimeSpan.FromSeconds(65))
            {
                foreach (string stage in Directory.GetDirectories(install, ".SpotifyLyricsOverlay-update-*"))
                    if (File.Exists(Path.Combine(stage, "complete"))) complete = true;
                if (Directory.GetDirectories(install, ".SpotifyLyricsOverlay-update-*").Length == 0) complete = true;
                if (!healthy && !File.Exists(Path.Combine(install, "rollback-confirmed"))) complete = false;
                if (!complete) Thread.Sleep(100);
            }
            string details = "";
            foreach (string stage in Directory.GetDirectories(install, ".SpotifyLyricsOverlay-update-*"))
            {
                string failure = Path.Combine(stage, "failure.txt");
                if (File.Exists(failure)) details = File.ReadAllText(failure);
            }
            if (!complete)
                Console.Error.WriteLine("target exists=" + File.Exists(target) + " stages=" +
                    Directory.GetDirectories(install, ".SpotifyLyricsOverlay-update-*").Length +
                    " rollback marker=" + File.Exists(Path.Combine(install, "rollback-confirmed")));
            Assert(complete, (healthy ? "new Windows process reaches updater readiness" :
                "old process restarts after unhealthy candidate") + (complete ? "" : ": " + details));
            Assert(OverlayRelease.HashFile(target) == (healthy ? newHash : oldHash),
                healthy ? "separate updater installs the new executable" : "separate updater restores the exact old executable");
            Assert(!HasInternetMark(target), healthy ? "the verified new EXE clears its download mark so Windows stops warning on each launch" :
                "rollback restores the old EXE without a download mark");
            Assert(File.ReadAllText(settings) == "[00:01.00] settings must survive", "full update preserves the user's data");
        }
        finally
        {
#if ISOLATED_TESTS
            // Fixtures exit by themselves. Never enumerate or terminate desktop overlays.
            var wait = Stopwatch.StartNew();
            while (File.Exists(target) && wait.ElapsedMilliseconds < 5000)
            {
                try { using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) break; }
                catch (IOException) { Thread.Sleep(50); }
            }
#else
            foreach (var process in Process.GetProcessesByName("SpotifyLyricsOverlay"))
            {
                using (process)
                {
                    try
                    {
                        if (!string.Equals(process.MainModule.FileName, target, StringComparison.OrdinalIgnoreCase)) continue;
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
#endif
        }
    }

    private static bool HasInternetMark(string path)
    {
        using (var stream = OpenStream(path + ":Zone.Identifier", 0x80000000, 7, IntPtr.Zero, 3, 0x80, IntPtr.Zero))
        {
            if (stream.IsInvalid) return false;
            using (var file = new FileStream(stream, FileAccess.Read))
            using (var reader = new StreamReader(file)) return reader.ReadToEnd().Contains("ZoneId=3");
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenStream(string name, uint access,
        uint share, IntPtr security, uint disposition, uint attributes, IntPtr template);

    private static void CheckTrackChanges()
    {
        var sync = new SyncedLyrics();
        var now = DateTimeOffset.UtcNow;
        var previous = new SyncedLyrics.Track
        {
            Title = "First", Artist = "Artist", Album = "Album", Position = 179, Duration = 180,
            Updated = now.AddSeconds(-1), Playing = true, Rate = 1,
        };
        var next = new SyncedLyrics.Track
        {
            Title = "Second", Artist = "Artist", Album = "Album", Position = 179, Duration = 180,
            Updated = previous.Updated, Playing = true, Rate = 1,
        };
        Assert(sync.AcceptTimeline(previous), "accept the initial Spotify track");
        Assert(!sync.AcceptTimeline(null) && !sync.AcceptTimeline(next) && !sync.AcceptTimeline(next),
            "do not look up the new title with the previous song's timeline, even after a transient empty sample");
        Assert(!sync.HasTrack && sync.Title == "Second" && sync.LineIndex == SyncedLyrics.Intro,
            "show metadata without binding the previous duration to the new track");
        using (var titleFrame = sync.Render(new System.Drawing.Size(600, 330), 1f))
            Assert(titleFrame != null, "paint the new title while the timeline is stale");
        next.Updated = now;
        next.Position = 0;
        next.Duration = 210;
        Assert(sync.AcceptTimeline(next), "accept the new song as soon as its timeline is updated");

        sync = new SyncedLyrics();
        var earlyTimeline = new SyncedLyrics.Track
        {
            Title = previous.Title, Artist = previous.Artist, Album = previous.Album, Position = 0, Duration = 210,
            Updated = now, Playing = true, Rate = 1,
        };
        Assert(sync.AcceptTimeline(previous) && sync.AcceptTimeline(earlyTimeline) && sync.AcceptTimeline(next),
            "accept new metadata even when the timeline reset arrives first");

        sync = new SyncedLyrics();
        previous.Updated = now.AddMinutes(-10);
        next.Updated = previous.Updated;
        Assert(sync.AcceptTimeline(previous) && sync.AcceptTimeline(next) &&
            next.PositionTime >= now, "anchor a new song at its observed reset despite an unchanged timestamp");
        var progress = new SyncedLyrics.Track
        {
            Title = next.Title, Artist = next.Artist, Album = next.Album, Position = 4, Duration = next.Duration,
            Updated = next.Updated, Playing = true, Rate = 1,
        };
        Assert(sync.AcceptTimeline(progress) && progress.PositionTime >= now,
            "anchor updated position without adding the age of a stale timestamp");
        var anchor = progress.PositionTime;
        Assert(sync.AcceptTimeline(progress) && progress.PositionTime == anchor,
            "keep the clock advancing between identical position samples");
        var fresh = new SyncedLyrics.Track
        {
            Title = next.Title, Artist = next.Artist, Album = next.Album, Position = 6, Duration = next.Duration,
            Updated = DateTimeOffset.UtcNow, Playing = true, Rate = 1,
        };
        Assert(sync.AcceptTimeline(fresh) && fresh.PositionTime == fresh.Updated,
            "resume using the provider timestamp when it updates");

        var lyrics = SyncedLyrics.Parse("[00:04.00]First");
        System.Collections.Generic.List<SyncedLyrics.Line> cached;
        sync.Remember(next.Key, null, now.UtcDateTime);
        Assert(sync.TryGetCachedLyrics(next.Key, now.UtcDateTime.AddSeconds(59), out cached) && cached == null &&
            !sync.TryGetCachedLyrics(next.Key, now.UtcDateTime.AddMinutes(1), out cached),
            "retry a missing lyric lookup after its cooldown instead of remembering the miss until exit");
        sync.Remember(next.Key, lyrics, now.UtcDateTime.AddMinutes(1));
        Assert(sync.TryGetCachedLyrics(next.Key, now.UtcDateTime.AddMinutes(2), out cached) && cached == lyrics,
            "keep a successful lyric lookup cached");
    }

    private static SyncedLyrics.Track Sample(string title, double position, DateTimeOffset updated,
        double duration = 180, bool playing = true, double rate = 1)
    {
        return new SyncedLyrics.Track
        {
            Title = title, Artist = "Artist", Album = "Album", Position = position, Duration = duration,
            Updated = updated, Playing = playing, Rate = rate,
        };
    }

    private static void CheckPlaybackClock()
    {
        var clock = new SpotifyTimeline();
        var now = DateTimeOffset.UtcNow;
        var stale = now.AddMinutes(-10);
        var resumedClock = new SpotifyTimeline();
        resumedClock.Accept(Sample("Pause", 10, now, playing: false), now);
        var staleResume = Sample("Pause", 11, now.AddSeconds(1));
        Assert(resumedClock.Accept(staleResume, now.AddSeconds(90)) &&
            staleResume.PositionAt(now.AddSeconds(91)) == 12, "ignore elapsed pause on a delayed timestamp");
        var first = Sample("A", 12, stale);
        Assert(clock.Accept(first, now) && first.PositionAt(now) == 12,
            "a stale first sample does not skip to the end of the song");
        var same = Sample("A", 12, stale);
        Assert(clock.Accept(same, now.AddSeconds(2)) && same.PositionAt(now.AddSeconds(2)) == 14,
            "advance a repaired clock between equal reports");
        var paused = Sample("A", 12, stale, playing: false);
        Assert(clock.Accept(paused, now.AddSeconds(3)) && paused.PositionAt(now.AddSeconds(60)) == 15,
            "freeze the projected position on pause without a fresh report");
        var resumed = Sample("A", 12, stale, rate: 0);
        Assert(clock.Accept(resumed, now.AddSeconds(60)) && resumed.PositionAt(now.AddSeconds(62)) == 17,
            "resume without counting paused time even when Spotify reports zero rate");
        var seek = Sample("A", 95, stale);
        Assert(clock.Accept(seek, now.AddSeconds(64)) && seek.PositionAt(now.AddSeconds(65)) == 96,
            "immediately follow a seek with a frozen timestamp");

        clock = new SpotifyTimeline();
        clock.Accept(Sample("A", 179, now), now);
        Assert(!clock.Accept(Sample("B", 179, now), now) && clock.Waiting &&
            !clock.Accept(Sample("B", 179, now), now.AddMilliseconds(1900)),
            "wait briefly while metadata belongs to B and the playhead to A");
        var estimate = Sample("B", 179, now);
        Assert(clock.Accept(estimate, now.AddSeconds(2)) && !clock.Waiting && estimate.Estimated &&
            estimate.Length == 0 && estimate.PositionAt(now.AddSeconds(2)) == 2,
            "recover from a permanently frozen timeline without using the previous duration");
        var held = Sample("B", 179, now);
        Assert(clock.Accept(held, now.AddSeconds(6)) && held.Estimated && held.PositionAt(now.AddSeconds(6)) == 6,
            "keep advancing from the observed track change across more frozen polls");
        var actual = Sample("B", 9, now.AddSeconds(7), 231);
        Assert(clock.Accept(actual, now.AddSeconds(7)) && !actual.Estimated && actual.Length == 231 &&
            actual.PositionAt(now.AddSeconds(7)) == 9, "replace the estimate as soon as genuine progress arrives");

        clock = new SpotifyTimeline();
        clock.Accept(Sample("A", 0, now), now);
        Assert(!clock.Accept(Sample("B", 0, now), now.AddSeconds(1)) &&
            !clock.Accept(Sample("C", 0, now), now.AddSeconds(2)) &&
            !clock.Accept(Sample("C", 0, now), now.AddSeconds(3)), "rapid skips start separate grace periods");
        var third = Sample("C", 0, now.AddSeconds(3), 202);
        Assert(clock.Accept(third, now.AddSeconds(3)) && !third.Estimated && third.Length == 202,
            "use the correct timeline for the last rapid skip");

        clock = new SpotifyTimeline();
        var missing = Sample("D", 4, default(DateTimeOffset));
        Assert(clock.Accept(missing, now) && missing.PositionAt(now.AddSeconds(1)) == 5,
            "usable position with no provider timestamp starts from observation");
        var fresh = Sample("E", 4, now.AddSeconds(-5), 200);
        Assert(clock.Accept(fresh, now) && fresh.PositionAt(now) == 9,
            "retain the provider's elapsed time for a valid initial sample");
    }

    private static void CheckLocalizedLyrics()
    {
        var track = Sample("忘れられないの", 15, DateTimeOffset.UtcNow, 238);
        track.Artist = "魚韻";
        track.Album = "834.194";
        var album = new SyncedLyrics.Record {
            trackName = track.Title, artistName = "サカナクション", albumName = track.Album,
            duration = 238, syncedLyrics = "[00:12.98]Album\n[00:18]Next"
        };
        var video = new SyncedLyrics.Record {
            trackName = track.Title, artistName = "sakanaction", albumName = track.Album,
            duration = 249, syncedLyrics = "[00:10.00]Video"
        };
        string key = track.Key;
        var found = SyncedLyrics.FindLyrics(track, CancellationToken.None, endpoint =>
        {
            Assert(Uri.UnescapeDataString(endpoint).Contains("artist_name=サカナクション") &&
                endpoint.Contains("duration=238"), "query the Japanese catalog credit with the current song length");
            return video;
        }, endpoint => new List<SyncedLyrics.Record> { video, album });
        Assert(found != null && found[SyncedLyrics.DisplayIndex(found, 15, track.Length)].Text == "Album" &&
            track.Key == key, "match the timed 238-second version without changing Spotify metadata or local keys");
        CheckLocalizedFrames(found);
        album.artistName = "SAKANACTION";
        Assert(SyncedLyrics.BestLyrics(new[] { album }, track.Title, "魚韻", "", 238) != null,
            "the English band name also matches when Spotify has no album");
        Assert(SyncedLyrics.BestLyrics(new[] { video }, track.Title, track.Artist, track.Album, 238) == null,
            "the same band and title do not make a 249-second recording interchangeable");
        int searches = 0;
        var alternate = SyncedLyrics.FindLyrics(track, CancellationToken.None, path => null, path =>
        {
            searches++;
            return path.EndsWith("artist_name=sakanaction") ? new List<SyncedLyrics.Record> { album } : null;
        });
        Assert(searches == 2 && alternate != null, "use the alternate known credit before inferring any artist");
        album.artistName = "Other Band";
        Assert(SyncedLyrics.BestLyrics(new[] { album }, track.Title, track.Artist, track.Album, 238) == null,
            "a same-length song from another artist is not an artist alias");

        var localized = Sample("An Example", 12, DateTimeOffset.UtcNow, 201);
        localized.Artist = "範例歌手";
        localized.Album = "Studio Record";
        var alternative = new SyncedLyrics.Record {
            trackName = localized.Title, artistName = "Example Artist", albumName = localized.Album,
            duration = 201.3, syncedLyrics = "[00:10.00]Test line"
        };
        var candidates = new List<SyncedLyrics.Record> { alternative };
        int byAlbum = 0;
        Func<List<SyncedLyrics.Line>> lookup = () => SyncedLyrics.FindLyrics(localized, CancellationToken.None,
            path => null, path =>
            {
                if (path.Contains("artist_name=")) return new List<SyncedLyrics.Record>();
                Assert(path.Contains("album_name=Studio%20Record") && path.Contains("track_name=An%20Example"),
                    "a fallback searches for both title and album");
                byAlbum++;
                return candidates;
            });
        Assert(lookup() != null, "recover a single cross-script match for the same album, title and recording length");
        candidates.Add(new SyncedLyrics.Record { trackName = localized.Title, artistName = "Cover Artist",
            albumName = localized.Album, duration = 201, syncedLyrics = "[00:01]Cover" });
        Assert(lookup() == null, "discard ambiguous artist credits");
        candidates.RemoveAt(1);
        alternative.albumName = "Other Album";
        Assert(lookup() == null, "a different album blocks a guessed artist match");
        alternative.albumName = localized.Album;
        alternative.duration = 203;
        Assert(lookup() == null, "unverified artist spellings require a duration within one second");
        alternative.duration = 201;
        alternative.artistName = "其他歌手";
        Assert(lookup() == null, "do not assume that two different names in the same script are aliases");
        alternative.artistName = "Example Artist";
        int before = byAlbum;
        localized.Estimated = true;
        Assert(lookup() == null && byAlbum == before, "do not use an estimated duration to infer an artist");
        localized.Estimated = false;
        localized.Album = "";
        Assert(lookup() == null && byAlbum == before, "do not guess by title alone when album metadata is absent");
        using (var cancel = new CancellationTokenSource())
        {
            localized.Album = "Studio Record";
            Reject<OperationCanceledException>(() => SyncedLyrics.FindLyrics(localized, cancel.Token,
                path => null, path => { cancel.Cancel(); return null; }), "cancel a stale request before another search");
        }
        Reject<RequestStatusException>(() => SyncedLyrics.FindLyrics(localized, CancellationToken.None,
            path => { throw new RequestStatusException((HttpStatusCode)429, "30"); },
            path => { throw new Exception("Unexpected request during rate limiting"); }),
            "respect rate limiting before trying any alternate query");
    }

    private static void CheckLyricsRequests()
    {
        RunWindowsForms(async delegate
        {
            var now = DateTimeOffset.UtcNow;
            var lyrics = SyncedLyrics.Parse("[00:00.00]Current\n[00:08.00]Next");
            using (var started = new ManualResetEventSlim())
            using (var unblock = new ManualResetEventSlim())
            {
                int calls = 0;
                var sync = new SyncedLyrics((track, token) =>
                {
                    Interlocked.Increment(ref calls);
                    if (track.Title == "A")
                    {
                        started.Set();
                        if (!unblock.Wait(6000)) throw new TimeoutException();
                        throw new WebException("Late network failure");
                    }
                    return lyrics;
                }, key => null);
                Task old = sync.ApplyTrack(Sample("A", 160, now));
                try
                {
                    Assert(sync.LineIndex == SyncedLyrics.Intro && sync.Title == "A" && !sync.HasLyrics,
                        "metadata is visible synchronously before the first download completes");
                    Assert(await Task.Run(() => started.Wait(3000)), "first request starts on a worker");
                    Task current = sync.ApplyTrack(Sample("B", 1, now.AddMilliseconds(1), 210));
                    Assert(sync.Title == "B" && sync.LineIndex == SyncedLyrics.Intro,
                        "consecutive pending tracks immediately replace the title");
                    Assert(await Task.WhenAny(current, Task.Delay(3000)) == current,
                        "the next song does not wait behind a slow previous download");
                    await current;
                    Assert(sync.Lines == lyrics && sync.LineIndex == 0, "display the correct next track immediately");
                    await sync.ApplyTrack(Sample("B", 2, now.AddMilliseconds(1), 210));
                    Assert(calls == 2, "identical track polls reuse the loaded lyric list");
                }
                finally { unblock.Set(); }
                await old;
                await sync.ApplyTrack(Sample("C", 0, now.AddMilliseconds(2), 220));
                Assert(calls == 3 && sync.Lines == lyrics, "ignore a late error instead of blocking the next song");
                sync.Tick(now.AddSeconds(9));
                Assert(sync.LineIndex == 1, "advance a lyric without a new Windows sample");
            }

            int attempts = 0;
            var retry = new SyncedLyrics((track, token) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) return null;
                return lyrics;
            }, key => null);
            await retry.ApplyTrack(Sample("Song", 1, now));
            await retry.ApplyTrack(Sample("Song", 1, now));
            Assert(attempts == 1 && !retry.HasLyrics, "do not repeat missing searches on every poll");
            retry.Tick(DateTimeOffset.UtcNow.AddSeconds(7));
            Assert(retry.LineIndex == SyncedLyrics.Hidden, "a missing lyric does not leave a permanent title");
            retry.Resync();
            await retry.ApplyTrack(Sample("Song", 1, now));
            Assert(attempts == 2 && retry.HasLyrics, "manual resync retries a miss without a restart");

            int requests = 0;
            var local = new SyncedLyrics((track, token) =>
            {
                Interlocked.Increment(ref requests);
                throw new RequestStatusException((HttpStatusCode)429, "120");
            }, key => key.StartsWith("Local\n") ? lyrics : null);
            await local.ApplyTrack(Sample("Busy", 70, now));
            local.Resync();
            await local.ApplyTrack(Sample("Other", 0, now.AddMilliseconds(1)));
            Assert(requests == 1 && local.Status.Contains("限制"), "honor server retry limits after a manual retry");
            await local.ApplyTrack(Sample("Local", 1, now.AddMilliseconds(2), 210));
            Assert(requests == 1 && local.Lines == lyrics, "load a local LRC even during a server cooldown");
        });
    }

    private static bool CenterHasInk(System.Drawing.Bitmap frame)
    {
        if (frame == null) return false;
        for (int y = frame.Height / 3; y < frame.Height * 2 / 3; y++)
            for (int x = 0; x < frame.Width; x++)
                if (frame.GetPixel(x, y).A > 64) return true;
        return false;
    }

    private static void CheckCountdownFades()
    {
        RunWindowsForms(async delegate
        {
            foreach (int enabled in new[] { 0, 1 })
            {
                var source = new SyncedLyrics(null, key => SyncedLyrics.Parse(
                    "[00:00]one\n[00:04]two\n[00:07]\n[00:25]three\n[00:29]four"));
                source.Presentation[7] = enabled;
                source.Karaoke = false;
                using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
                {
                    overlay.Motion = 1;
                    overlay.Show();
                    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                    Func<string, object> state = name => typeof(Overlay).GetField(name, flags).GetValue(overlay);
                    Func<bool> blending = () => state("previousFrame") != null;
                    Func<bool> fading = () => ((System.Diagnostics.Stopwatch)state("fade")).IsRunning;
                    Func<double, Task> seek = at => source.ApplyTrack(Sample("Countdown", at, DateTimeOffset.UtcNow, 50));
                    await seek(1);
                    await Task.Delay(550);
                    await seek(5);
                    Assert(blending(), "normal line dissolve, countdown=" + enabled);
                    source.Presentation[7] = 1 - enabled;
                    overlay.RefreshCountdown();
                    Assert(blending(), "changing countdown keeps current dissolve");
                    source.Presentation[7] = enabled;
                    overlay.RefreshCountdown();
                    await seek(15);
                    Assert((byte)state("fadeTarget") == 0, "long break fades out");
                    await Task.Delay(550);
                    await seek(22.2);
                    overlay.RefreshCountdown();
                    Assert(source.Countdown == 3 * enabled, "countdown confined to long break");
                    await Task.Delay(450);
                    await seek(24.1);
                    overlay.RefreshCountdown();
                    Assert(source.Countdown == enabled, "final dot");
                    Assert(!blending() && !fading(), "previous animation settled");
                    await seek(25.2);
                    Assert(source.LineIndex == 3 && (fading() || blending()), "first lyric after dots fades in, countdown=" + enabled);
                    Assert(source.Countdown == 0, "no stale dots on cue");
                    await Task.Delay(450);
                    await seek(29.2);
                    Assert(blending(), "subsequent line still dissolves");
                    if (enabled == 1)
                    {
                        await seek(23.3);
                        overlay.RefreshCountdown();
                        Assert(source.Countdown == 2, "seek back to middle dot before skipping");
                    }
                    await source.ApplyTrack(Sample("Other", 1, DateTimeOffset.UtcNow, 50));
                    Assert(source.Countdown == 0 && blending(), "rapid song switch still dissolves");
                    overlay.Close();
                }
            }
        });
    }

    private static void CheckLoadedLyrics()
    {
        CheckSourceAdapters();
        CheckPhraseBoundaries();
        CheckKaraoke();
        CheckTranslatedSlides();
        CheckLanguageBatches().GetAwaiter().GetResult();
        CheckRowOptions();
        CheckCountdownFades();
        CheckLineWrap();
        CheckWrappedRender();
        CheckFiveRows();
        CheckVideoHiding();
        CheckWordSources();
        CheckHelp();
        CheckStartupRepair();
        CheckLyricStore();
        CheckCrossScriptArtist();
        CheckColorsAndSearch();
        CheckSettingsWindow();
        CheckPlayers();
        CheckAlignment();
        CheckPlacement();
        var rows = SyncedLyrics.Parse("[00:01.00]<00:01.10>一<00:01.50>句\r[00:01,00]\u200b\r" +
            "[00:05.00]\r[00:08.00][00:11.00]Next");
        Assert(rows.Count == 4 && rows[0].Text == "一句" && rows[2].Text == "Next" && rows[3].Text == "Next",
            "same-time blanks do not erase enhanced LRC text, repeated timestamps remain separate");
        Assert(SyncedLyrics.DisplayIndex(rows, 1.1, 15) == 0 &&
            SyncedLyrics.DisplayIndex(rows, 5, 15) == SyncedLyrics.Hidden &&
            SyncedLyrics.DisplayIndex(rows, 8, 15) == 2, "preserve genuine instrumental markers");
        var track = Sample("Long", 1, DateTimeOffset.UtcNow);
        var sync = new SyncedLyrics();
        var longLines = SyncedLyrics.Parse("[00:00]" + new string('歌', 1700) + "\n[00:08]Visible");
        sync.Remember(track.Key, longLines, DateTime.UtcNow);
        sync.ApplyTrack(track).GetAwaiter().GetResult();
        using (var frame = sync.Render(new System.Drawing.Size(300, 150), 1.25f))
            Assert(CenterHasInk(frame) && frame.Width <= 300 && frame.Height <= 150,
                "a long active line still paints nontransparent text at minimum window size");
        sync.Tick(track.Updated.AddSeconds(9));
        using (var frame = sync.Render(new System.Drawing.Size(300, 150), 1.25f))
            Assert(CenterHasInk(frame), "an oversized previous row cannot blank the current line");

        var now = DateTimeOffset.UtcNow;
        var clock = new SpotifyTimeline();
        clock.Accept(Sample("Repeat", 0, now), now);
        var loop = Sample("Repeat", 0, now.AddSeconds(180));
        Assert(clock.Accept(loop, now.AddSeconds(180)) && loop.PositionAt(now.AddSeconds(181)) == 1,
            "a fresh start at the same position restarts a finished song");
        clock.Resync();
        var forced = Sample("Repeat", 0, loop.Updated);
        Assert(clock.Accept(forced, now.AddSeconds(380)) && forced.PositionAt(now.AddSeconds(381)) == 1,
            "resync repairs a frozen clock that already passed the end");
        clock = new SpotifyTimeline();
        clock.Accept(Sample("A", 175, now), now);
        Assert(!clock.Accept(Sample("B", 175, now, 210), now) &&
            !clock.Accept(null, now.AddSeconds(1)) && !clock.Waiting, "a changed duration alone cannot validate the old position");
        var recovered = Sample("B", 175, now, 210);
        Assert(clock.Accept(recovered, now.AddSeconds(2)) && recovered.Estimated && recovered.PositionAt(now.AddSeconds(2)) == 2,
            "an empty poll does not reset the two-second recovery timer");
    }

    private static void CheckRepeatedSongLookup()
    {
        RunWindowsForms(async delegate
        {
            using (var started = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                int attempts = 0;
                var oldRows = SyncedLyrics.Parse("[00:00]obsolete");
                var currentRows = SyncedLyrics.Parse("[00:00]current");
                var sync = new SyncedLyrics((track, token) =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        started.Set();
                        if (!release.Wait(6000)) throw new TimeoutException();
                        return oldRows;
                    }
                    return currentRows;
                }, key => null);
                var now = DateTimeOffset.UtcNow;
                var first = sync.ApplyTrack(Sample("A", 150, now));
                try
                {
                    Assert(await Task.Run(() => started.Wait(3000)), "slow A is in flight before A-B-A");
                    await sync.ApplyTrack(Sample("A", 151, now));
                    Assert(attempts == 1, "skip duplicate lookups for the same song while one is pending");
                    await sync.ApplyTrack(Sample("B", 0, now.AddMilliseconds(1), 230));
                    await sync.ApplyTrack(Sample("A", 1, now.AddMilliseconds(2)));
                }
                finally { release.Set(); }
                await first;
                Assert(attempts == 3 && sync.Lines == currentRows && sync.LineIndex == 0,
                    "late successful A cannot replace the new A after A-B-A");
            }
        });
    }

    private static async Task WaitForFrame(Overlay overlay, bool visible, string behavior)
    {
        var wait = Stopwatch.StartNew();
        while (overlay.HasVisibleLyrics != visible && wait.ElapsedMilliseconds < 3500)
            await Task.Delay(35);
        Assert(overlay.HasVisibleLyrics == visible, behavior);
    }

    // These measurements start at ApplyTrack, not the physical Spotify skip.
    // Keep network and player latency out of the Windows renderer benchmark.
    private static void MeasureSwitchLatency() { MeasureSwitchMode(false); }

    private static void MeasureSwitchMode(bool smart)
    {
        RunWindowsForms(async delegate
        {
            int downloads = 0;
            var sync = new SyncedLyrics((track, token) =>
            {
                Interlocked.Increment(ref downloads);
                if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested();
                return SyncedLyrics.Parse("[00:00]Line " + track.Title + "\n[00:10]Next");
            }, key => null);
            sync.SmartLanguage = sync.QualitySelection = smart;
            using (var window = new Overlay(new IntPtr(1), new string[0], sync))
            {
                window.Show();
                try
                {
                    await sync.ApplyTrack(Sample("Warmup", 1, DateTimeOffset.UtcNow));
                    await WaitForFrame(window, true, "warm up the layered window before measuring");
                    await Task.Delay(150);
                    var titles = new List<double>();
                    var lyrics = new List<double>();
                    var cached = new List<double>();
                    const int count = 20;
                    for (int i = 0; i < count * 2; i++)
                    {
                        string name = "Switch " + (i % count);
                        var sample = Sample(name, 1, DateTimeOffset.UtcNow, 200 + i % count);
                        var clock = Stopwatch.StartNew();
                        Task request = sync.ApplyTrack(sample);
                        double initial = clock.Elapsed.TotalMilliseconds;
                        if (i < count)
                        {
                            Assert(sync.Title == name && sync.LineIndex == SyncedLyrics.Intro &&
                                window.HasVisibleLyrics, "new title presented before simulated lookup");
                            titles.Add(initial);
                        }
                        await request;
                        double elapsed = clock.Elapsed.TotalMilliseconds;
                        Assert(sync.LineIndex == 0 && sync.Lines[0].Text == "Line " + name &&
                            window.HasVisibleLyrics, "correct first line presented without a blank transition");
                        (i < count ? lyrics : cached).Add(elapsed);
                    }
                    Assert(downloads == count + 1, "second pass uses only memory cache");
                    ReportSwitchLatency("title", titles);
                    ReportSwitchLatency("lyrics-with-200ms-delay", lyrics);
                    ReportSwitchLatency("cached-lyrics", cached);
                }
                finally { window.Close(); }
            }
        });
    }

    private static void ReportSwitchLatency(string label, List<double> values)
    {
        values.Sort();
        int n = values.Count;
        Console.WriteLine("SWITCH {0} n={1} median={2:F2}ms p95={3:F2}ms max={4:F2}ms",
            label, n, (values[(n - 1) / 2] + values[n / 2]) / 2,
            values[(int)Math.Ceiling(n * 0.95) - 1], values[n - 1]);
    }

    private static void CheckOverlayFrames()
    {
        RunWindowsForms(async delegate
        {
            var sync = new SyncedLyrics((track, token) => SyncedLyrics.Parse("[00:00]測試字幕\n[00:10]Next"),
                key => null);
            using (var window = new Overlay(new IntPtr(1), new string[0], sync))
            {
                window.Show();
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    await sync.ApplyTrack(Sample("First", 1, now.AddMinutes(-10)));
                    await WaitForFrame(window, true, "Windows presents a visible overlay despite a stale first timestamp");
                    await sync.ApplyTrack(Sample("First", 1, now.AddMinutes(-10), playing: false));
                    await WaitForFrame(window, false, "pause clears the rendered surface");
                    await sync.ApplyTrack(Sample("Second", 0, DateTimeOffset.UtcNow, 210));
                    await WaitForFrame(window, true, "a new song redraws after a pause");
                    window.Hide();
                    window.ResyncLyrics();
                    await WaitForFrame(window, true, "manual resync restores a hidden overlay with cached lyrics");
                }
                finally { window.Close(); }
            }
        });
    }

    private static void CheckLyricsTransitions()
    {
        var lyrics = SyncedLyrics.Parse("[00:00.00]\n[00:04.00]First\n[00:08.00]Second\n" +
            "[00:10.50]\n[00:18.00]Third\n[00:21.00]Fourth\n[00:38.00]Fifth");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 3.99, 60) == SyncedLyrics.Intro,
            "keep the title before the first sung line");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 4, 60) == 1 && SyncedLyrics.DisplayIndex(lyrics, 8, 60) == 2,
            "start sung lyrics on their timestamps and keep ordinary lines consecutive");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 10.49, 60) == 2 &&
            SyncedLyrics.DisplayIndex(lyrics, 10.5, 60) == SyncedLyrics.Hidden &&
            SyncedLyrics.DisplayIndex(lyrics, 18, 60) == 4,
            "honor the timed instrumental break and show the next lyric on cue");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 26.99, 60) == 5 &&
            SyncedLyrics.DisplayIndex(lyrics, 27, 60) == SyncedLyrics.Hidden &&
            SyncedLyrics.DisplayIndex(lyrics, 38, 60) == 6,
            "hide a held lyric through a long unmarked break");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 43.99, 60) == 6 &&
            SyncedLyrics.DisplayIndex(lyrics, 44, 60) == SyncedLyrics.Hidden,
            "clear the final lyric in a long outro");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 43.99, 45) == 6 &&
            SyncedLyrics.DisplayIndex(lyrics, 45, 45) == SyncedLyrics.Hidden,
            "keep a short final lyric until track end");
        Assert(SyncedLyrics.DisplayIndex(lyrics, 80, 0) == 6, "wait for playback to stop if duration is unavailable");

        byte quarter = LyricsFrame.FadeAlpha(0, 255, 0.25);
        Assert(LyricsFrame.FadeAlpha(0, 255, 0) == 0 && quarter > 0 && quarter < 64 &&
            LyricsFrame.FadeAlpha(0, 255, 1) == 255, "ease in from transparent to fully visible");
        byte fadingOut = LyricsFrame.FadeAlpha(255, 0, 0.4);
        Assert(fadingOut > 0 && fadingOut < 255 && LyricsFrame.FadeAlpha(255, 0, 1) == 0,
            "ease out to full transparency");
        Assert(LyricsFrame.FadeAlpha(fadingOut, 255, 0) == fadingOut &&
            LyricsFrame.FadeAlpha(fadingOut, 255, 0.5) > fadingOut, "resume during fade-out without flashing");
    }

    private static void CheckTrayMenu()
    {
        RunWindowsForms(async delegate
        {
            using (var menu = new TrayMenu())
            using (var tray = new NotifyIcon { Text = "Spotify 歌詞浮窗" })
            using (var updates = new DesktopUpdates(tray, menu, delegate { }))
            {
                menu.OverlayControls.DropDownItems.Add("隱藏浮窗");
                menu.SetStatus("忘れられないの", "魚韻", "背景歌詞同步中");
                menu.Show(new System.Drawing.Point(30, 30));
                await Task.Delay(50);
                Assert(menu.Visible && !menu.ShowImageMargin && menu.Items.Count == 15 && menu.Items.Contains(menu.GameMode) && menu.Items.Contains(menu.MoveLyrics) && menu.Items.Contains(menu.LockEdit) &&
                    menu.Items[0].ToolTipText.Contains("魚韻") && menu.Items[0].Text == "忘れられないの — 魚韻",
                    "a compact tray menu opens with a two-line song header and the frequent actions");
                Assert(menu.Quit.Text.Contains("v" + OverlayRelease.CurrentVersion) &&
                    menu.General.Items.Any(i => i.Text == "開機自動啟動"),
                    "the exit row uses the running version and startup is under settings");
                var notices = new List<string>();
                using (var otherTray = new NotifyIcon())
                using (var otherMenu = new TrayMenu())
                using (var announcing = new DesktopUpdates(otherTray, otherMenu, delegate { }, notify: (title, text) => notices.Add(title + "|" + text)))
                    announcing.AnnounceUpdate();
                Assert(notices.Count == 1 && notices[0].StartsWith("更新完成|已更新到 v" + OverlayRelease.CurrentVersion),
                    "a successful one-click update announces the new version");
                Assert(string.Join(",", menu.SettingsModel.DropDownItems.OfType<TrayMenu.SectionCaption>().Select(i => i.Text)) == "外觀,歌詞,播放器,一般" &&
                    menu.General.Items.Any(i => i.Text == "自動檢查更新"),
                    "settings are grouped by purpose");
                foreach (int dpi in new[] { 96, 120, 144, 192, 96 })
                {
                    menu.ApplyScale(dpi);
                    menu.PerformLayout();
                    Assert(menu.Width == 252 * dpi / 96 && menu.Quit.Height == 32 * dpi / 96 &&
                        menu.Quit.Bounds.Bottom <= menu.Height && menu.Quit.Bounds.Top >= menu.Resync.Bounds.Bottom,
                        "tray rows stay inside the menu at " + dpi + " DPI");
                }
                using (var bitmap = new System.Drawing.Bitmap(menu.Width, menu.Height))
                {
                    menu.DrawToBitmap(bitmap, menu.ClientRectangle);
                    Assert(bitmap.GetPixel(6, 6).R == 34, "the rendered menu uses the charcoal background");
                    if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request")
                        bitmap.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tray-menu.png"),
                            System.Drawing.Imaging.ImageFormat.Png);
                }
                Assert(string.Join(",", menu.Items.OfType<TrayMenu.SectionCaption>().Select(i => i.Text)) == "歌詞,浮窗,程式",
                    "three tray sections");
                int singleHeight = menu.Items[0].Height;
                int width = menu.Width;
                string longTitle = new string('測', 120) + " & Duo";
                menu.SetStatus(longTitle, "Artist", "播放已暫停");
                Assert(menu.Width == width && menu.Items[0].Height > singleHeight && menu.Items[0].ToolTipText.Contains(longTitle),
                    "long titles keep their full tooltip without widening the menu");
                Assert(!menu.Settings.HasDropDownItems && menu.Items.OfType<ToolStripMenuItem>().All(i => i.Tag is string),
                    "settings open a window instead of a nested menu, and every action has an icon");
                menu.Close();
            }
        });
    }

    private static void CheckDownloadNotification()
    {
        RunWindowsForms(async delegate
        {
            var release = OverlayRelease.ParseRelease(ApiResult("v65534.0.0", false, false), OverlayRelease.CurrentVersion);
            string notice = "";
            int attempts = 0, exits = 0;
            using (var finish = new ManualResetEventSlim())
            using (var menu = new TrayMenu())
            using (var tray = new NotifyIcon())
            using (var updates = new DesktopUpdates(tray, menu, () => exits++, () => release,
                (version, progress) =>
                {
                    if (Interlocked.Increment(ref attempts) == 2)
                    {
                        progress(100);
                        progress(UpdateWorker.Installing);
                        return;
                    }
                    progress(42);
                    if (!finish.Wait(5000)) throw new TimeoutException();
                    throw new IOException("test failure");
                }, (title, message) => notice = title + message))
            {
                await updates.Check(true);
                var dialog = Application.OpenForms.OfType<UpdateDialog>().Single();
                var install = dialog.Controls.Find("InstallUpdate", true).OfType<Button>().Single();
                try
                {
                    install.PerformClick();
                    for (int i = 0; i < 100 && notice.Length == 0; i++) await Task.Delay(20);
                    Assert(!dialog.Visible && updates.IsApplying && !menu.Quit.Enabled &&
                        notice.Contains("正在下載版本 65534.0.0") && notice.Contains("自動重新啟動"),
                        "confirmation hides the dialog and requests a native download notification");
                    for (int i = 0; i < 100 && !menu.UpdateAction.Text.Contains("42%"); i++) await Task.Delay(20);
                    menu.UpdateAction.PerformClick();
                    Assert(dialog.Visible && menu.UpdateAction.Text.Contains("42%") && attempts == 1,
                        "the tray opens ongoing progress without starting another download");
                    dialog.Close();
                    Assert(!dialog.Visible && !dialog.IsDisposed && updates.IsApplying,
                        "closing the progress window keeps the update running");
                }
                finally { finish.Set(); }
                for (int i = 0; i < 100 && updates.IsApplying; i++) await Task.Delay(20);
                Assert(dialog.Visible && ContainsText(dialog, "test failure") && install.Text == "重新嘗試" && install.Enabled &&
                    menu.Quit.Enabled && menu.UpdateAction.Text.Contains(release.Tag) && exits == 0,
                    "show a failed background update and restore retry and exit controls");
                var stages = new List<string>();
                menu.UpdateAction.TextChanged += delegate { stages.Add(menu.UpdateAction.Text); };
                install.PerformClick();
                for (int i = 0; i < 100 && exits == 0; i++) await Task.Delay(20);
                Assert(attempts == 2 && exits == 1 && stages.Contains("正在驗證更新…") &&
                    stages.Contains("正在準備安裝…") && stages.Last() == "即將重新啟動…" &&
                    notice.Contains("即將重新啟動"), "retry through verification, installation and restart");
            }
        });
    }

    // Fixed metadata fixtures. Durations are approximate and may differ between editions.
    // The probe writes aggregate cue counts, never lyric text or request URLs.
    private static readonly string[] CatalogCases = @"en|Ed Sheeran|Shape of You|234
en|The Weeknd|Blinding Lights|200
en|BTS|Dynamite|199
en|Ed Sheeran|Perfect|263
en|Ed Sheeran|Bad Habits|231
en|Ed Sheeran|Photograph|258
en|Ed Sheeran|Thinking Out Loud|282
en|Adele|Someone Like You|285
en|Adele|Hello|295
en|Adele|Rolling in the Deep|228
en|Adele|Easy On Me|224
en|Coldplay|Yellow|267
en|Coldplay|The Scientist|309
en|Coldplay|Fix You|295
en|Coldplay|Viva La Vida|242
en|OneRepublic|Counting Stars|257
en|OneRepublic|Apologize|208
en|Imagine Dragons|Believer|204
en|Imagine Dragons|Thunder|187
en|Imagine Dragons|Demons|177
en|Justin Bieber|Love Yourself|234
en|Justin Bieber|Sorry|201
en|Justin Bieber|What Do You Mean?|206
en|Harry Styles|As It Was|167
en|Harry Styles|Watermelon Sugar|174
en|Miley Cyrus|Flowers|200
en|Dua Lipa|Levitating|203
en|Dua Lipa|Don't Start Now|183
en|Billie Eilish|bad guy|194
en|Taylor Swift|Blank Space|231
en|Taylor Swift|Style|231
en|Taylor Swift|Shake It Off|219
en|Taylor Swift|Love Story|235
en|Taylor Swift|You Belong With Me|231
en|Taylor Swift|Cruel Summer|178
en|Taylor Swift|Anti-Hero|201
en|Taylor Swift|cardigan|239
en|Taylor Swift|Lover|221
en|Taylor Swift|Delicate|232
en|Taylor Swift|Wildest Dreams|220
en|Bruno Mars|Grenade|222
en|Bruno Mars|Just the Way You Are|221
en|Bruno Mars|Marry You|230
en|Bruno Mars|The Lazy Song|189
en|Bruno Mars|Count on Me|197
en|Bruno Mars|When I Was Your Man|214
en|Bruno Mars|Locked out of Heaven|233
en|Bruno Mars|Treasure|178
en|Bruno Mars|24K Magic|226
en|Bruno Mars|That's What I Like|207
en|Coldplay|Clocks|307
en|Coldplay|Paradise|278
en|Coldplay|A Sky Full of Stars|268
en|Coldplay|Adventure of a Lifetime|263
en|Coldplay|In My Place|226
en|Coldplay|Sparks|227
en|Coldplay|Trouble|271
en|Coldplay|Speed of Sound|288
en|Coldplay|Magic|285
en|Coldplay|Hymn for the Weekend|258
en|Ed Sheeran|Shivers|208
en|Ed Sheeran|Castle on the Hill|261
en|Ed Sheeran|Galway Girl|171
en|Ed Sheeran|Happier|208
en|Ed Sheeran|Dive|239
en|Ed Sheeran|Supermarket Flowers|221
en|Ed Sheeran|The A Team|258
en|Ed Sheeran|Lego House|185
en|Ed Sheeran|I See Fire|300
en|Ed Sheeran|Afterglow|185
en|Adele|Skyfall|286
en|Adele|Set Fire to the Rain|242
en|Adele|When We Were Young|291
en|Adele|Send My Love (To Your New Lover)|223
en|Adele|All I Ask|272
en|Adele|Chasing Pavements|211
en|Adele|Make You Feel My Love|212
en|Adele|Rumour Has It|223
en|Adele|Turning Tables|250
en|Adele|Water Under the Bridge|240
en|Maroon 5|Sugar|235
en|Maroon 5|Maps|190
en|Maroon 5|Animals|231
en|Maroon 5|Memories|189
en|Maroon 5|This Love|206
en|Maroon 5|She Will Be Loved|257
en|Maroon 5|Sunday Morning|244
en|Maroon 5|Payphone|231
en|Maroon 5|One More Night|219
en|Maroon 5|Daylight|226
en|Imagine Dragons|Radioactive|187
en|Imagine Dragons|Whatever It Takes|201
en|Imagine Dragons|Natural|189
en|Imagine Dragons|Bones|165
en|Imagine Dragons|It's Time|240
en|Imagine Dragons|On Top of the World|192
en|Imagine Dragons|Bad Liar|261
en|Imagine Dragons|Walking the Wire|232
en|Imagine Dragons|Sharks|191
en|Imagine Dragons|Wrecked|244
ja|YOASOBI|アイドル|213
ja|YOASOBI|夜に駆ける|261
ja|YOASOBI|群青|248
ja|YOASOBI|怪物|206
ja|YOASOBI|勇者|194
ja|YOASOBI|祝福|196
ja|YOASOBI|ハルジオン|198
ja|YOASOBI|たぶん|258
ja|Kenshi Yonezu|Lemon|256
ja|Kenshi Yonezu|KICK BACK|193
ja|米津玄師|ピースサイン|237
ja|米津玄師|馬と鹿|265
ja|米津玄師|感電|264
ja|米津玄師|アイネクライネ|289
ja|サカナクション|新宝島|305
ja|サカナクション|怪獣|256
ja|宇多田ヒカル|First Love|258
ja|椎名林檎|丸ノ内サディスティック|236
ja|Official髭男dism|Pretender|326
ja|Official髭男dism|Subtitle|305
ja|Official髭男dism|ミックスナッツ|213
ja|King Gnu|白日|275
ja|King Gnu|逆夢|307
ja|LiSA|紅蓮華|238
ja|LiSA|炎|275
ja|Aimer|残響散歌|185
ja|Aimer|カタオモイ|208
ja|Ado|踊|208
ja|Ado|うっせぇわ|202
ja|Ado|新時代|226
ja|YOASOBI|あの夢をなぞって|241
ja|YOASOBI|アンコール|271
ja|YOASOBI|優しい彗星|216
ja|YOASOBI|三原色|224
ja|YOASOBI|大正浪漫|166
ja|YOASOBI|ツバメ|217
ja|YOASOBI|好きだ|217
ja|YOASOBI|セブンティーン|199
ja|YOASOBI|海のまにまに|256
ja|YOASOBI|もしも命が描けたら|202
ja|米津玄師|灰色と青|332
ja|米津玄師|LOSER|244
ja|米津玄師|Flamingo|196
ja|米津玄師|orion|281
ja|米津玄師|海の幽霊|234
ja|米津玄師|春雷|289
ja|米津玄師|Pale Blue|295
ja|米津玄師|M八七|263
ja|米津玄師|地球儀|274
ja|米津玄師|さよーならまたいつか！|202
ja|あいみょん|マリーゴールド|306
ja|あいみょん|裸の心|296
ja|あいみょん|君はロックを聴かない|246
ja|あいみょん|愛を伝えたいだとか|235
ja|あいみょん|ハルノヒ|326
ja|あいみょん|今夜このまま|238
ja|あいみょん|桜が降る夜は|272
ja|あいみょん|双葉|278
ja|あいみょん|愛の花|242
ja|あいみょん|貴方解剖純愛歌〜死ね〜|266
ja|藤井風|きらり|231
ja|藤井風|死ぬのがいいわ|185
ja|藤井風|青春病|321
ja|藤井風|何なんw|320
ja|藤井風|優しさ|240
ja|藤井風|帰ろう|286
ja|藤井風|旅路|277
ja|藤井風|まつり|226
ja|藤井風|花|247
ja|藤井風|満ちてゆく|311
ja|宇多田ヒカル|Automatic|328
ja|宇多田ヒカル|光|302
ja|宇多田ヒカル|Flavor Of Life|289
ja|宇多田ヒカル|Beautiful World|317
ja|宇多田ヒカル|花束を君に|278
ja|宇多田ヒカル|真夏の通り雨|338
ja|宇多田ヒカル|初恋|281
ja|宇多田ヒカル|One Last Kiss|249
ja|宇多田ヒカル|君に夢中|258
ja|宇多田ヒカル|道|216
ja|ヨルシカ|ただ君に晴れ|199
ja|ヨルシカ|だから僕は音楽を辞めた|242
ja|ヨルシカ|言って。|243
ja|ヨルシカ|花に亡霊|241
ja|ヨルシカ|春泥棒|290
ja|ヨルシカ|晴る|270
ja|ヨルシカ|左右盲|266
ja|ヨルシカ|アルジャーノン|252
ja|ヨルシカ|又三郎|229
ja|ヨルシカ|雨とカプチーノ|269
ja|スピッツ|チェリー|261
ja|スピッツ|ロビンソン|259
ja|スピッツ|空も飛べるはず|270
ja|スピッツ|楓|323
ja|スピッツ|春の歌|283
ja|スピッツ|美しい鰭|210
ja|スピッツ|魔法のコトバ|249
ja|スピッツ|渚|283
ja|スピッツ|青い車|298
ja|スピッツ|スターゲイザー|251
ko|태연|사계|189
ko|태연|I|206
ko|태연|Fine|209
ko|태연|11:11|223
ko|태연|INVU|205
ko|태연|Weekend|234
ko|태연|그대라는 시|210
ko|태연|만약에|265
ko|태연|불티|218
ko|태연|To. X|170
ko|아이유|밤편지|253
ko|아이유|좋은 날|233
ko|아이유|너랑 나|239
ko|아이유|팔레트|217
ko|아이유|금요일에 만나요|218
ko|아이유|이름에게|289
ko|아이유|무릎|282
ko|아이유|마음|167
ko|아이유|가을 아침|219
ko|아이유|겨울잠|262
ko|방탄소년단|봄날|274
ko|방탄소년단|피 땀 눈물|217
ko|방탄소년단|작은 것들을 위한 시|229
ko|방탄소년단|불타오르네|203
ko|방탄소년단|상남자|230
ko|방탄소년단|하루만|240
ko|방탄소년단|전하지 못한 진심|242
ko|방탄소년단|달려라 방탄|204
ko|방탄소년단|쩔어|240
ko|방탄소년단|잠시|202
ko|NewJeans|Ditto|185
ko|NewJeans|Hype Boy|179
ko|NewJeans|Attention|180
ko|NewJeans|Cookie|235
ko|NewJeans|Hurt|177
ko|NewJeans|OMG|212
ko|NewJeans|Super Shy|155
ko|NewJeans|ETA|151
ko|NewJeans|How Sweet|219
ko|NewJeans|Bubble Gum|200
ko|BLACKPINK|How You Like That|182
ko|BLACKPINK|Pink Venom|187
ko|BLACKPINK|Shut Down|176
ko|BLACKPINK|Kill This Love|191
ko|BLACKPINK|As If It's Your Last|213
ko|BLACKPINK|Playing With Fire|197
ko|BLACKPINK|Stay|230
ko|BLACKPINK|Lovesick Girls|192
ko|BLACKPINK|Forever Young|237
ko|BLACKPINK|Pretty Savage|199
ko|TWICE|Cheer Up|208
ko|TWICE|TT|214
ko|TWICE|Likey|207
ko|TWICE|What is Love?|208
ko|TWICE|Fancy|213
ko|TWICE|Feel Special|206
ko|TWICE|I CAN'T STOP ME|205
ko|TWICE|Alcohol-Free|211
ko|TWICE|Talk that Talk|177
ko|TWICE|YES or YES|238
ko|Red Velvet|Psycho|211
ko|Red Velvet|Bad Boy|211
ko|Red Velvet|Red Flavor|191
ko|Red Velvet|Russian Roulette|211
ko|Red Velvet|Peek-A-Boo|189
ko|Red Velvet|Feel My Rhythm|210
ko|Red Velvet|Queendom|181
ko|Red Velvet|Dumb Dumb|203
ko|Red Velvet|Ice Cream Cake|191
ko|Red Velvet|Power Up|202
ko|aespa|Black Mamba|175
ko|aespa|Next Level|221
ko|aespa|Savage|238
ko|aespa|Girls|241
ko|aespa|Spicy|197
ko|aespa|Drama|215
ko|aespa|Supernova|178
ko|aespa|Armageddon|197
ko|aespa|Whiplash|183
ko|aespa|Welcome To MY World|206
ko|IVE|ELEVEN|178
ko|IVE|LOVE DIVE|178
ko|IVE|After LIKE|177
ko|IVE|I AM|183
ko|IVE|Kitsch|195
ko|IVE|Either Way|167
ko|IVE|Off The Record|188
ko|IVE|Baddie|154
ko|IVE|HEYA|189
ko|IVE|Accendio|193
ko|SEVENTEEN|아주 NICE|192
ko|SEVENTEEN|울고 싶지 않아|203
ko|SEVENTEEN|예쁘다|207
ko|SEVENTEEN|만세|187
ko|SEVENTEEN|박수|168
ko|SEVENTEEN|고맙다|213
ko|SEVENTEEN|어쩌나|195
ko|SEVENTEEN|손오공|200
ko|SEVENTEEN|음악의 신|205
ko|SEVENTEEN|독 : Fear|175
zh|周杰倫|晴天|269
zh|周杰倫|七里香|299
zh|周杰倫|稻香|223
zh|周杰倫|青花瓷|239
zh|周杰倫|夜曲|226
zh|周杰倫|簡單愛|270
zh|周杰倫|擱淺|240
zh|周杰倫|安靜|334
zh|周杰倫|告白氣球|215
zh|周杰倫|說好的幸福呢|256
zh|五月天|溫柔|269
zh|五月天|倔強|262
zh|五月天|知足|256
zh|五月天|突然好想你|266
zh|五月天|我不願讓你一個人|265
zh|五月天|後來的我們|346
zh|五月天|派對動物|250
zh|五月天|乾杯|290
zh|五月天|如煙|313
zh|五月天|你不是真正的快樂|299
zh|林俊傑|江南|267
zh|林俊傑|曹操|242
zh|林俊傑|一千年以後|227
zh|林俊傑|她說|320
zh|林俊傑|修煉愛情|287
zh|林俊傑|可惜沒如果|298
zh|林俊傑|不為誰而作的歌|265
zh|林俊傑|那些你很冒險的夢|245
zh|林俊傑|背對背擁抱|235
zh|林俊傑|小酒窩|218
zh|孫燕姿|遇見|209
zh|孫燕姿|天黑黑|238
zh|孫燕姿|開始懂了|273
zh|孫燕姿|我懷念的|289
zh|孫燕姿|綠光|192
zh|孫燕姿|逆光|294
zh|孫燕姿|我要的幸福|214
zh|孫燕姿|雨天|240
zh|孫燕姿|第一天|263
zh|孫燕姿|風箏|276
zh|蔡依林|倒帶|265
zh|蔡依林|說愛你|225
zh|蔡依林|日不落|225
zh|蔡依林|舞孃|186
zh|蔡依林|看我72變|225
zh|蔡依林|愛情三十六計|216
zh|蔡依林|天空|282
zh|蔡依林|妥協|263
zh|蔡依林|大藝術家|196
zh|蔡依林|玫瑰少年|233
zh|田馥甄|小幸運|265
zh|田馥甄|你就不要想起我|280
zh|田馥甄|寂寞寂寞就好|278
zh|田馥甄|魔鬼中的天使|239
zh|田馥甄|還是要幸福|286
zh|田馥甄|無人知曉|288
zh|田馥甄|渺小|281
zh|田馥甄|日常|173
zh|田馥甄|愛了很久的朋友|268
zh|田馥甄|懸日|272
zh|陳奕迅|十年|205
zh|陳奕迅|好久不見|249
zh|陳奕迅|愛情轉移|259
zh|陳奕迅|淘汰|285
zh|陳奕迅|孤勇者|256
zh|陳奕迅|你的背包|239
zh|陳奕迅|紅玫瑰|240
zh|陳奕迅|我們|260
zh|陳奕迅|陪你度過漫長歲月|242
zh|陳奕迅|不要說話|285
zh|張惠妹|聽海|321
zh|張惠妹|我可以抱你嗎|296
zh|張惠妹|三天三夜|269
zh|張惠妹|人質|228
zh|張惠妹|如果你也聽說|313
zh|張惠妹|記得|287
zh|張惠妹|我要快樂|252
zh|張惠妹|趁早|320
zh|張惠妹|剪愛|285
zh|張惠妹|解脫|286
zh|梁靜茹|勇氣|239
zh|梁靜茹|可惜不是你|285
zh|梁靜茹|會呼吸的痛|274
zh|梁靜茹|暖暖|243
zh|梁靜茹|情歌|260
zh|梁靜茹|分手快樂|276
zh|梁靜茹|小手拉大手|247
zh|梁靜茹|崇拜|241
zh|梁靜茹|燕尾蝶|246
zh|梁靜茹|愛久見人心|279
zh|王心凌|愛你|219
zh|王心凌|睫毛彎彎|224
zh|王心凌|當你|263
zh|王心凌|第一次愛的人|237
zh|王心凌|彩虹的微笑|170
zh|王心凌|我會好好的|269
zh|王心凌|大眠|240
zh|王心凌|心電心|227
zh|王心凌|那年夏天寧靜的海|251
zh|王心凌|月光|245".Split('\n');

    private static async Task ProbeLane(int lane)
    {
        var engine = new SyncedLyrics(null, key => null) { UseDisk = false, Romanize = true,
            Translation = SyncedLyrics.ExistingTranslation };
        for (int i = lane; i < CatalogCases.Length; i += 2)
        {
            var item = CatalogCases[i].Trim().Split('|');
            var track = Sample(item[2], 30 + (i % 4) * 5, DateTimeOffset.UtcNow, int.Parse(item[3]));
            track.Artist = item[1];
            track.Album = "";
            var watch = Stopwatch.StartNew();
            long first = -1;
            Action onChange = () =>
            {
                if (first < 0 && engine.HasLyrics && engine.Lines.Count > 0) first = watch.ElapsedMilliseconds;
            };
            engine.Changed += onChange;
            try
            {
                await engine.ApplyTrack(track);
                if (engine.HasPreviewLine)
                {
                    double at = SyncedLyrics.VisibleUntil(engine.Lines, engine.LineIndex, track.Duration);
                    engine.Tick(track.PositionTime.AddSeconds(at - track.Anchor + 0.01));
                }
                var lines = engine.Lines ?? new List<SyncedLyrics.Line>();
                var sung = lines.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
                int eligible = 0, ready = 0;
                if (item[0] == "ja" || item[0] == "ko")
                {
                    bool japanese = item[0] == "ja";
                    foreach (var line in sung.Where(x => System.Text.RegularExpressions.Regex.IsMatch(x.Text,
                        japanese ? "[ぁ-ヺ一-龥]" : "[가-힣]")).Take(12))
                    {
                        eligible++;
                        if (!string.IsNullOrWhiteSpace(line.Reading ?? Romanization.ConvertLine(line.Text, japanese))) ready++;
                    }
                }
                Console.WriteLine("MATRIX {0} {1} {2} {3} {4} {5} {6} {7}", i, item[0], first,
                    sung.Count, sung.Count(x => x.Chinese != null), sung.Count(x => x.Words != null), eligible, ready);
            }
            finally { engine.Changed -= onChange; }
            await Task.Delay(450);
        }
    }

    private static int MeasureMatrix()
    {
        if (CatalogCases.Length != 400 || CatalogCases.Distinct().Count() != 400 ||
            CatalogCases.GroupBy(x => x.Split('|')[0]).Any(g => g.Count() != 100))
            throw new InvalidDataException("Expected four groups of 100 tracks");
        RunWindowsForms(async delegate { await Task.WhenAll(ProbeLane(0), ProbeLane(1)); });
        return 0;
    }

    // Opt-in live probe. Fixed public metadata only. Never log lyrics or request URLs.
    private static int MeasureLiveCatalog(bool direct, bool languages = false)
    {
        var tracks = new[] {
            new SyncedLyrics.Track { Title = "Shape of You", Artist = "Ed Sheeran", Album = "÷", Duration = 234 },
            new SyncedLyrics.Track { Title = "晴天", Artist = "周杰倫", Album = "葉惠美", Duration = 269 },
            new SyncedLyrics.Track { Title = "アイドル", Artist = "YOASOBI", Album = "アイドル", Duration = 213 },
            new SyncedLyrics.Track { Title = "Dynamite", Artist = "BTS", Album = "BE", Duration = 199 },
            new SyncedLyrics.Track { Title = "Blinding Lights", Artist = "The Weeknd", Album = "After Hours", Duration = 200 },
            new SyncedLyrics.Track { Title = "七里香", Artist = "周杰倫", Album = "七里香", Duration = 299 },
            new SyncedLyrics.Track { Title = "밤편지", Artist = "아이유", Album = "Palette", Duration = 253 },
            new SyncedLyrics.Track { Title = "봄날", Artist = "방탄소년단", Album = "You Never Walk Alone", Duration = 274 },
            new SyncedLyrics.Track { Title = "Ditto", Artist = "NewJeans", Album = "NewJeans 'OMG'", Duration = 185 },
            new SyncedLyrics.Track { Title = "사계", Artist = "태연", Album = "사계 (Four Seasons)", Duration = 189 },
            new SyncedLyrics.Track { Title = "How You Like That", Artist = "BLACKPINK", Album = "THE ALBUM", Duration = 182 }
        };
        if (languages) tracks = new[] {
            new SyncedLyrics.Track { Title = "Shape of You", Artist = "Ed Sheeran", Album = "", Duration = 234 },
            new SyncedLyrics.Track { Title = "Blinding Lights", Artist = "The Weeknd", Album = "", Duration = 200 },
            new SyncedLyrics.Track { Title = "Dynamite", Artist = "BTS", Album = "", Duration = 199 },
            new SyncedLyrics.Track { Title = "Perfect", Artist = "Ed Sheeran", Album = "", Duration = 263 },
            new SyncedLyrics.Track { Title = "Bad Habits", Artist = "Ed Sheeran", Album = "", Duration = 231 },
            new SyncedLyrics.Track { Title = "Photograph", Artist = "Ed Sheeran", Album = "", Duration = 258 },
            new SyncedLyrics.Track { Title = "Thinking Out Loud", Artist = "Ed Sheeran", Album = "", Duration = 282 },
            new SyncedLyrics.Track { Title = "Someone Like You", Artist = "Adele", Album = "", Duration = 285 },
            new SyncedLyrics.Track { Title = "Hello", Artist = "Adele", Album = "", Duration = 295 },
            new SyncedLyrics.Track { Title = "Rolling in the Deep", Artist = "Adele", Album = "", Duration = 228 },
            new SyncedLyrics.Track { Title = "Easy On Me", Artist = "Adele", Album = "", Duration = 224 },
            new SyncedLyrics.Track { Title = "Yellow", Artist = "Coldplay", Album = "", Duration = 267 },
            new SyncedLyrics.Track { Title = "The Scientist", Artist = "Coldplay", Album = "", Duration = 309 },
            new SyncedLyrics.Track { Title = "Fix You", Artist = "Coldplay", Album = "", Duration = 295 },
            new SyncedLyrics.Track { Title = "Viva La Vida", Artist = "Coldplay", Album = "", Duration = 242 },
            new SyncedLyrics.Track { Title = "Counting Stars", Artist = "OneRepublic", Album = "", Duration = 257 },
            new SyncedLyrics.Track { Title = "Apologize", Artist = "OneRepublic", Album = "", Duration = 208 },
            new SyncedLyrics.Track { Title = "Believer", Artist = "Imagine Dragons", Album = "", Duration = 204 },
            new SyncedLyrics.Track { Title = "Thunder", Artist = "Imagine Dragons", Album = "", Duration = 187 },
            new SyncedLyrics.Track { Title = "Demons", Artist = "Imagine Dragons", Album = "", Duration = 177 },
            new SyncedLyrics.Track { Title = "Love Yourself", Artist = "Justin Bieber", Album = "", Duration = 234 },
            new SyncedLyrics.Track { Title = "Sorry", Artist = "Justin Bieber", Album = "", Duration = 201 },
            new SyncedLyrics.Track { Title = "What Do You Mean?", Artist = "Justin Bieber", Album = "", Duration = 206 },
            new SyncedLyrics.Track { Title = "As It Was", Artist = "Harry Styles", Album = "", Duration = 167 },
            new SyncedLyrics.Track { Title = "Watermelon Sugar", Artist = "Harry Styles", Album = "", Duration = 174 },
            new SyncedLyrics.Track { Title = "Flowers", Artist = "Miley Cyrus", Album = "", Duration = 200 },
            new SyncedLyrics.Track { Title = "Levitating", Artist = "Dua Lipa", Album = "", Duration = 203 },
            new SyncedLyrics.Track { Title = "Don't Start Now", Artist = "Dua Lipa", Album = "", Duration = 183 },
            new SyncedLyrics.Track { Title = "bad guy", Artist = "Billie Eilish", Album = "", Duration = 194 },
            new SyncedLyrics.Track { Title = "Blank Space", Artist = "Taylor Swift", Album = "", Duration = 231 },
            new SyncedLyrics.Track { Title = "アイドル", Artist = "YOASOBI", Album = "", Duration = 213 },
            new SyncedLyrics.Track { Title = "夜に駆ける", Artist = "YOASOBI", Album = "", Duration = 261 },
            new SyncedLyrics.Track { Title = "群青", Artist = "YOASOBI", Album = "", Duration = 248 },
            new SyncedLyrics.Track { Title = "怪物", Artist = "YOASOBI", Album = "", Duration = 206 },
            new SyncedLyrics.Track { Title = "勇者", Artist = "YOASOBI", Album = "", Duration = 194 },
            new SyncedLyrics.Track { Title = "祝福", Artist = "YOASOBI", Album = "", Duration = 196 },
            new SyncedLyrics.Track { Title = "ハルジオン", Artist = "YOASOBI", Album = "", Duration = 198 },
            new SyncedLyrics.Track { Title = "たぶん", Artist = "YOASOBI", Album = "", Duration = 258 },
            new SyncedLyrics.Track { Title = "Lemon", Artist = "Kenshi Yonezu", Album = "", Duration = 256 },
            new SyncedLyrics.Track { Title = "KICK BACK", Artist = "Kenshi Yonezu", Album = "", Duration = 193 },
            new SyncedLyrics.Track { Title = "ピースサイン", Artist = "米津玄師", Album = "", Duration = 237 },
            new SyncedLyrics.Track { Title = "馬と鹿", Artist = "米津玄師", Album = "", Duration = 265 },
            new SyncedLyrics.Track { Title = "感電", Artist = "米津玄師", Album = "", Duration = 264 },
            new SyncedLyrics.Track { Title = "アイネクライネ", Artist = "米津玄師", Album = "", Duration = 289 },
            new SyncedLyrics.Track { Title = "新宝島", Artist = "サカナクション", Album = "", Duration = 305 },
            new SyncedLyrics.Track { Title = "怪獣", Artist = "サカナクション", Album = "", Duration = 256 },
            new SyncedLyrics.Track { Title = "First Love", Artist = "宇多田ヒカル", Album = "", Duration = 258 },
            new SyncedLyrics.Track { Title = "丸ノ内サディスティック", Artist = "椎名林檎", Album = "", Duration = 236 },
            new SyncedLyrics.Track { Title = "Pretender", Artist = "Official髭男dism", Album = "", Duration = 326 },
            new SyncedLyrics.Track { Title = "Subtitle", Artist = "Official髭男dism", Album = "", Duration = 305 },
            new SyncedLyrics.Track { Title = "ミックスナッツ", Artist = "Official髭男dism", Album = "", Duration = 213 },
            new SyncedLyrics.Track { Title = "白日", Artist = "King Gnu", Album = "", Duration = 275 },
            new SyncedLyrics.Track { Title = "逆夢", Artist = "King Gnu", Album = "", Duration = 307 },
            new SyncedLyrics.Track { Title = "紅蓮華", Artist = "LiSA", Album = "", Duration = 238 },
            new SyncedLyrics.Track { Title = "炎", Artist = "LiSA", Album = "", Duration = 275 },
            new SyncedLyrics.Track { Title = "残響散歌", Artist = "Aimer", Album = "", Duration = 185 },
            new SyncedLyrics.Track { Title = "カタオモイ", Artist = "Aimer", Album = "", Duration = 208 },
            new SyncedLyrics.Track { Title = "踊", Artist = "Ado", Album = "", Duration = 208 },
            new SyncedLyrics.Track { Title = "うっせぇわ", Artist = "Ado", Album = "", Duration = 202 },
            new SyncedLyrics.Track { Title = "新時代", Artist = "Ado", Album = "", Duration = 226 },
            new SyncedLyrics.Track { Title = "밤편지", Artist = "아이유", Album = "", Duration = 253 },
            new SyncedLyrics.Track { Title = "봄날", Artist = "방탄소년단", Album = "", Duration = 274 },
            new SyncedLyrics.Track { Title = "Ditto", Artist = "NewJeans", Album = "", Duration = 185 },
            new SyncedLyrics.Track { Title = "사계", Artist = "태연", Album = "", Duration = 189 },
            new SyncedLyrics.Track { Title = "How You Like That", Artist = "BLACKPINK", Album = "", Duration = 182 },
        };
        RunWindowsForms(async delegate
        {
            foreach (var t in tracks)
            {
                var engine = new SyncedLyrics(null, key => null) { UseDisk = false };
                using (var overlay = new Overlay(new IntPtr(1), new string[0], engine))
                {
                    overlay.Show();
                    engine.Provider = SyncedLyrics.Automatic;
                    engine.Translation = SyncedLyrics.ExistingTranslation;
                    t.Playing = true;
                    engine.Romanize = languages;
                    t.Position = 45;
                    t.Rate = 1;
                    t.Updated = DateTimeOffset.UtcNow;
                    var clock = new Stopwatch();
                    long first = -1;
                    engine.Changed += delegate
                    {
                        if (first >= 0 || !engine.HasLyrics || engine.Lines.Count == 0) return;
                        first = clock.ElapsedMilliseconds;
                        Console.WriteLine("COLD auto {0} first={1}ms source={2} visible={3} index={4}",
                            t.Title, first, engine.Lines[0].Source, overlay.HasVisibleLyrics, engine.LineIndex);
                    };
                    clock.Start();
                    await engine.ApplyTrack(t);
                    long lookupTime = clock.ElapsedMilliseconds;
                    // A provider switch may wait for the sung line to finish.
                    // Advance the simulated player clock, not the network timer.
                    if (engine.HasLyrics && engine.LineIndex >= 0)
                    {
                        double boundary = SyncedLyrics.VisibleUntil(engine.Lines, engine.LineIndex, t.Duration);
                        engine.Tick(t.PositionTime.AddSeconds(boundary - t.Anchor + 0.01));
                    }
                    if (languages && engine.HasLyrics)
                    {
                        await Task.Delay(250);
                        bool japanese = Array.IndexOf(tracks, t) >= 30 && Array.IndexOf(tracks, t) < 60;
                        var samples = engine.Lines.Where(x => System.Text.RegularExpressions.Regex.IsMatch(x.Text,
                            japanese ? "[ぁ-ヺ一-龥]" : "[가-힣]")).Take(12).ToArray();
                        int ready = samples.Count(x => !string.IsNullOrEmpty(x.Reading ?? Romanization.ConvertLine(x.Text, japanese)));
                        var cue = engine.HasPreviewLine ? engine.Lines[engine.LineIndex] : null;
                        bool eligible = cue != null && System.Text.RegularExpressions.Regex.IsMatch(cue.Text,
                            japanese ? "[ぁ-ヺ一-龥]" : "[가-힣]");
                        Console.WriteLine("CHECK id={0} index={1} relevant={2} attempted={3} visible={4} local={5} enabled={6}",
                            Array.IndexOf(tracks,t), engine.LineIndex, eligible, cue != null && cue.ReadingChecked,
                            engine.CurrentReading != null, eligible && Romanization.ConvertLine(cue.Text, japanese) != null, engine.Romanize);
                        Console.WriteLine("ROMA id={0} eligible={1} ready={2} current={3} timed={4}",
                            Array.IndexOf(tracks, t), samples.Length, ready, engine.CurrentReading != null,
                            engine.Lines.Any(x => x.Words != null));
                    }
                    Console.WriteLine("COLD end {0} total={1}ms first={2} final={3} hangul={4} translated={5} status={6}",
                        t.Title, lookupTime, first, engine.HasLyrics ? engine.Lines[0].Source : -1,
                        engine.HasLyrics && engine.Lines.Any(x => x.Text.Any(c => c >= '가' && c <= '힣')),
                        engine.HasLyrics && engine.Lines.Any(x => !string.IsNullOrEmpty(x.Chinese)), engine.Status);
                    overlay.Close();
                }
                await Task.Delay(500);
            }
        });
        if (!direct) return 0;
        foreach (int id in SyncedLyrics.AutomaticOrder)
        {
            foreach (var t in tracks.Take(4))
            {
                using (var stop = new CancellationTokenSource(15000))
                {
                    long first = -1;
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        var rows = SyncedLyrics.ProviderLyrics(id, t, stop.Token, null, 0,
                            lines => { if (first < 0) first = clock.ElapsedMilliseconds; });
                        if (rows != null && first < 0) first = clock.ElapsedMilliseconds;
                        Console.WriteLine("COLD direct {0} {1} first={2} total={3}ms", id, t.Title, first, clock.ElapsedMilliseconds);
                    }
                    catch (Exception err)
                    {
                        var web = err as WebException;
                        var response = web == null ? null : web.Response as HttpWebResponse;
                        int code = response == null ? 0 : (int)response.StatusCode;
                        Console.WriteLine("COLD direct {0} {1} first={2} total={3}ms error={4} http={5}",
                            id, t.Title, first, clock.ElapsedMilliseconds,
                            web == null ? err.GetType().Name : web.Status.ToString(), code);
                        if (code == 429 || err is RequestStatusException || code == 403) break;
                    }
                }
                Thread.Sleep(500);
            }
        }
        return 0;
    }

    private static int CheckLiveCatalog()
    {
        // Exercise real LRCLIB results without logging or bundling lyric text.
        try
        {
            const string title = "忘れられないの";
            foreach (var track in new[] {
                new SyncedLyrics.Track { Title = title, Album = "834.194", Duration = 238 },
                new SyncedLyrics.Track { Title = "新宝島", Album = "834.194", Duration = 305 },
                new SyncedLyrics.Track { Title = "Kaiju", Album = "Kaiju", Duration = 252 },
                new SyncedLyrics.Track { Title = "夜の踊り子", Album = "", Duration = 302 },
                new SyncedLyrics.Track { Title = "ミュージック", Album = "", Duration = 322 }
            })
            {
                track.Artist = "魚韻";
                var lines = SyncedLyrics.Download(track, CancellationToken.None);
                Assert(lines != null && lines.Count > 1, "LRCLIB timed match for " + track.Title);
                Console.WriteLine("Catalog {0}: {1} non-empty timed lines, first {2:F2}s",
                    track.Title, lines.Count(line => line.Text.Length > 0), lines.First(line => line.Text.Length > 0).Seconds);
                if (track.Title == title) CheckLocalizedFrames(lines);
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void CheckLocalizedFrames(List<SyncedLyrics.Line> lines)
    {
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => lines, key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            {
                overlay.Show();
                try
                {
                    foreach (int second in new[] { 9, 15 })
                    {
                        var sample = Sample("忘れられないの", second, DateTimeOffset.UtcNow, 238);
                        sample.Artist = "魚韻";
                        sample.Album = "834.194";
                        await source.ApplyTrack(sample);
                        int expected = second == 9 ? SyncedLyrics.Intro : lines.FindIndex(l => l.Text.Length > 0);
                        Assert(source.LineIndex == expected, "select the expected frame at " + second + "s");
                        using (var frame = source.Render(overlay.ClientSize, 1))
                            Assert(CenterHasInk(frame), "paint nontransparent text at " + second + "s");
                        await Task.Delay(550);
                        await WaitForFrame(overlay, true, "Windows presents the localized track at " + second + "s");
                    }
                }
                finally { overlay.Close(); }
            }
        });
    }

    private static void CheckUpdateFeedback()
    {
        RunWindowsForms(async delegate
        {
            int lookups = 0;
            using (var releaseLookup = new ManualResetEventSlim())
            using (var menu = new TrayMenu())
            using (var tray = new NotifyIcon())
            {
                using (var updates = new DesktopUpdates(tray, menu, delegate { }, delegate
                {
                    int attempt = Interlocked.Increment(ref lookups);
                    if (attempt == 1)
                    {
                        if (!releaseLookup.Wait(5000)) throw new TimeoutException();
                        return null;
                    }
                    if (attempt == 2) throw new WebException("Offline", WebExceptionStatus.ConnectFailure);
                    return OverlayRelease.ParseRelease(ApiResult("v65534.0.0", false, false), OverlayRelease.CurrentVersion);
                }))
                {
                    Task background = updates.Check(false);
                    try
                    {
                        Task joined = updates.Check(true);
                        Assert(joined.IsCompleted, "attach the manual window to the in-flight check immediately");
                        await joined;
                        var status = Application.OpenForms.OfType<UpdateDialog>().Single();
                        Assert(status.Visible && status.WaitingForCheck && ContainsText(status, "正在檢查更新…"),
                            "open a visible status window during the startup check");
                        releaseLookup.Set();
                        await background;
                        Assert(lookups == 1 && ContainsText(status, "目前已是最新正式版本。") && !status.WaitingForCheck,
                            "show the shared lookup result without a second GitHub request");

                        await updates.Check(true);
                        Assert(lookups == 2 && ContainsText(status, "目前無法連線到 GitHub") && !status.WaitingForCheck,
                            "show connection failure in the check window");

                        status.Controls.Find("RetryCheck", true).OfType<Button>().Single().PerformClick();
                        for (int i = 0; i < 100 && !status.IsDisposed; i++) await Task.Delay(20);
                        var available = Application.OpenForms.OfType<UpdateDialog>().Single();
                        Assert(lookups == 3 && status.IsDisposed && ContainsText(available, "立即更新"),
                            "open the existing install dialog when a release is found");
                    }
                    finally { releaseLookup.Set(); }
                }
            }
        });
    }

    private static void CheckPendingNotification()
    {
        RunWindowsForms(async delegate
        {
            using (var maximized = new Form { WindowState = FormWindowState.Maximized })
            using (var fullscreen = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                Bounds = Screen.PrimaryScreen.Bounds })
            {
                maximized.Show();
                Assert(!DesktopUpdates.WindowIsFullscreen(maximized.Handle),
                    "a maximized window with a title bar does not delay the notification");
                maximized.Hide();
                fullscreen.Show();
                Assert(DesktopUpdates.WindowIsFullscreen(fullscreen.Handle),
                    "a borderless window covering the display delays the notification");
            }

            int notices = 0;
            const string tag = "v65534.0.0";
            var release = OverlayRelease.ParseRelease(ApiResult(tag, false, false), OverlayRelease.CurrentVersion);
            using (var menu = new TrayMenu())
            using (var tray = new NotifyIcon { Text = "Spotify 歌詞浮窗" })
            {
                using (var updates = new DesktopUpdates(tray, menu, delegate { }, () => release,
                    notify: (title, message) => notices++, isFullscreen: () => true))
                {
                    await updates.Check(false);
                    var entry = menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "立即更新  " + tag);
                    Assert(notices == 0 && entry.Available && tray.Text.Contains(tag),
                        "keep an update entry even when popup delivery is delayed");
                    entry.PerformClick();
                    var dialog = Application.OpenForms.OfType<UpdateDialog>().Single();
                    Assert(ContainsText(dialog, tag), "open the detected version directly from the tray entry");
                    release = OverlayRelease.ParseRelease(ApiResult("v65534.0.1", false, false), OverlayRelease.CurrentVersion);
                    dialog.Controls.Find("InstallUpdate", true).OfType<Button>().Single().PerformClick();
                    for (int i = 0; i < 100 && updates.IsApplying; i++) await Task.Delay(20);
                    Assert(dialog.IsDisposed && ContainsText(Application.OpenForms.OfType<UpdateDialog>().Single(), release.Tag),
                        "reconfirm a newer release instead of installing stale pending version");
                    Application.OpenForms.OfType<UpdateDialog>().Single().Close();
                    Assert(entry.Available && entry.Text.Contains(release.Tag), "keep the update entry after closing the dialog");
                }
            }
        });
    }

    private static bool ContainsText(Control control, string text)
    {
        return control.Text.Contains(text) || control.Controls.Cast<Control>().Any(child => ContainsText(child, text));
    }

    private static void RunWindowsForms(Func<Task> verification)
    {
        Application.EnableVisualStyles();
        Exception failure = null;
        using (var host = new Form { Text = "Overlay verification", Width = 320, Height = 160 })
        {
            host.Shown += async delegate
            {
                try { await verification(); }
                catch (Exception error) { failure = error; }
                finally { host.Close(); }
            };
            Application.Run(host);
        }
        if (failure != null) throw failure;
    }

    private static void CheckAllLyrics()
    {
        CheckTrackChanges();
        CheckPlaybackClock();
        CheckLyricsTransitions();
        CheckLocalizedLyrics();
        CheckLoadedLyrics();
        CheckLyricsRequests();
        CheckRepeatedSongLookup();
        CheckOverlayFrames();
        MeasureSwitchLatency();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        // Saved lyrics and timing offsets go to a throwaway folder, never the user's.
        SyncedLyrics.StoreRoot = Path.Combine(Path.GetTempPath(), "SpotifyLyricsOverlayTests-" + Guid.NewGuid().ToString("N"));
#if HOSTED_ACCEPTANCE
        if (args.Length == 1 && args[0].StartsWith("--accept-", StringComparison.Ordinal))
            return RunAcceptance(args[0]);
#endif
        if (args.Length == 1 && args[0] == "--check-karaoke") return CheckLiveKaraoke();
        if (args.Length == 1 && args[0] == "--measure-matrix") return MeasureMatrix();
        if (args.Length == 1 && args[0] == "--measure-catalog") return MeasureLiveCatalog(true);
        if (args.Length == 1 && args[0] == "--measure-languages") return MeasureLiveCatalog(false, true);
        if (args.Length == 1 && args[0] == "--measure-auto") return MeasureLiveCatalog(false);
        if (args.Length == 1 && args[0] == "--check-catalog") return CheckLiveCatalog();
#if !ISOLATED_TESTS
        if (args.Length == 4 && args[0] == "--check-preview")
        {
            var version = OverlayRelease.CurrentVersion;
            OverlayRelease.VerifyExecutable(args[1], version, true);
            Reject<InvalidDataException>(() => OverlayRelease.VerifyExecutable(args[1], version), "never install preview as stable");
            var type = System.Reflection.Assembly.LoadFile(Path.GetFullPath(args[1])).GetType("OverlayRelease", true);
            var parse = type.GetMethod("ParseReleaseRedirect", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            string path = "/" + OverlayRelease.Repository + "/releases/tag/v";
            Assert(parse.Invoke(null, new object[] { path + version, version }) != null &&
                parse.Invoke(null, new object[] { path + "0.0.0", version }) == null &&
                OverlayRelease.ParseReleaseRedirect(path + version, version) == null, "only preview accepts same-version stable update");
            string temp = Path.Combine(Path.GetTempPath(), "overlay-preview-" + Guid.NewGuid().ToString("N"));
            try { CheckProcessTransaction(temp, Path.GetFullPath(args[3]), Path.GetFullPath(args[2]), true); }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
            return 0;
        }
#endif
        if (args.Length == 1 && args[0] == "--check-network") return CheckLiveUpdateNetwork();
        if (args.Length == 1 && args[0] == "--check-lyrics")
        {
            CheckAllLyrics();
            return 0;
        }
        if (args.Length == 1 && args[0] == "--check-current")
        {
            RunWindowsForms(async delegate
            {
                using (var menu = new TrayMenu())
                using (var tray = new NotifyIcon())
                {
                    using (var updates = new DesktopUpdates(tray, menu, delegate { }))
                    {
                        await updates.Check(true);
                        var status = Application.OpenForms.OfType<UpdateDialog>().Single();
                        Assert(ContainsText(status, "目前已是最新正式版本。"), "published latest version shows the current-version message");
                    }
                }
            });
            return 0;
        }
#if ISOLATED_TESTS
        string[] fixtures = { "HealthyVersion.exe", "PreviousVersion.exe", "UnhealthyVersion.exe" };
        if (!args.SequenceEqual(fixtures.Select(name => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name)),
            StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Run Build.ps1 -Test with its isolated fixtures.");
        var updateMutex = typeof(UpdateWorker).GetField("UpdateMutex",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert(UpdateWorker.SettingsKey.Equals(@"Software\SpotifyLyricsOverlay.Tests\" + TestIdentity.Id) &&
            ((string)updateMutex.GetRawConstantValue()).EndsWith(TestIdentity.Id, StringComparison.Ordinal) &&
            UpdateWorker.RunKey.StartsWith(@"Software\SpotifyLyricsOverlay.Tests\" + TestIdentity.Id + @"\",
            StringComparison.Ordinal) && UpdateWorker.InstanceMutex.EndsWith(TestIdentity.Id, StringComparison.Ordinal),
            "settings, startup registry and both mutexes use the isolated build identity");
#endif
        string folder = Path.Combine(Path.GetTempPath(), "Overlay tests " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            bool windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
            CheckCore(folder);
            CheckReleasePageFallback();
            CheckReplace(folder, windows);
            if (windows)
            {
#if ISOLATED_TESTS
                CheckSourceAdapters();
                CheckPhraseBoundaries();
                CheckKaraoke();
#else
                CheckAllLyrics();
                CheckTrayMenu();
                CheckDownloadNotification();
                CheckUpdateFeedback();
                CheckPendingNotification();
#endif
                CheckWindows(args[0]);
                CheckProcessTransaction(folder, args[1], args[0], true);
                CheckProcessTransaction(folder, args[1], args[2], false);
            }
            Console.WriteLine("Assertions: " + assertions);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
#if ISOLATED_TESTS
            Registry.CurrentUser.DeleteSubKeyTree(UpdateWorker.SettingsKey, false);
            if (Directory.Exists(SyncedLyrics.StoreRoot)) Directory.Delete(SyncedLyrics.StoreRoot, true);
#endif
            try { Directory.Delete(folder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
