using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class OverlayUpdateTests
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
                using (var duplicate = Process.Start(new ProcessStartInfo(executable, "--startup") { UseShellExecute = false }))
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
            while (!complete && timeout.Elapsed < TimeSpan.FromSeconds(45))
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
            Assert(complete, (healthy ? "new Windows UI reaches updater readiness" :
                "old process restarts after unhealthy candidate") + (complete ? "" : ": " + details));
            Assert(OverlayRelease.HashFile(target) == (healthy ? newHash : oldHash),
                healthy ? "separate updater installs the new executable" : "separate updater restores the exact old executable");
            Assert(HasInternetMark(target) == healthy, "download mark on the new EXE and original mark state on rollback");
            Assert(File.ReadAllText(settings) == "[00:01.00] settings must survive", "full update preserves the user's data");
        }
        finally
        {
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

    private static void CheckUpdateFeedback()
    {
        RunWindowsForms(async delegate
        {
            int lookups = 0;
            using (var releaseLookup = new ManualResetEventSlim())
            using (var menu = new ContextMenuStrip())
            using (var tray = new NotifyIcon { ContextMenuStrip = menu })
            {
                menu.Items.Add("結束");
                using (var updates = new DesktopUpdates(tray, delegate { }, delegate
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

                        await updates.Check(true);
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
            using (var menu = new ContextMenuStrip())
            using (var tray = new NotifyIcon { Text = "Spotify 歌詞浮窗", ContextMenuStrip = menu })
            {
                menu.Items.Add("結束");
                using (var updates = new DesktopUpdates(tray, delegate { }, () => release,
                    notify: (title, message) => notices++, isFullscreen: () => true))
                {
                    await updates.Check(false);
                    var entry = menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "有新版本 " + tag);
                    Assert(notices == 0 && entry.Available && tray.Text.Contains(tag),
                        "keep an update entry even when popup delivery is delayed");
                    entry.PerformClick();
                    var dialog = Application.OpenForms.OfType<UpdateDialog>().Single();
                    Assert(ContainsText(dialog, tag), "open the detected version directly from the tray entry");
                    dialog.Close();
                    Assert(entry.Available, "keep the update entry after closing the dialog");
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

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check-network") return CheckLiveUpdateNetwork();
        if (args.Length == 1 && args[0] == "--check-lyrics")
        {
            CheckTrackChanges();
            CheckLyricsTransitions();
            return 0;
        }
        if (args.Length == 1 && args[0] == "--check-current")
        {
            RunWindowsForms(async delegate
            {
                using (var menu = new ContextMenuStrip())
                using (var tray = new NotifyIcon { ContextMenuStrip = menu })
                {
                    menu.Items.Add("結束");
                    using (var updates = new DesktopUpdates(tray, delegate { }))
                    {
                        await updates.Check(true);
                        var status = Application.OpenForms.OfType<UpdateDialog>().Single();
                        Assert(ContainsText(status, "目前已是最新正式版本。"), "published latest version shows the current-version message");
                    }
                }
            });
            return 0;
        }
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
                CheckTrackChanges();
                CheckLyricsTransitions();
                CheckUpdateFeedback();
                CheckPendingNotification();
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
            try { Directory.Delete(folder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
