#if !ISOLATED_TESTS
#error Requires isolated settings
#endif
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Threading.Tasks;
using Api = SyncedLyrics.SpotifyQueueApi;
using Map = System.Collections.Generic.Dictionary<string,object>;

internal static class CardGameTests
{
    [DllImport("user32.dll")] static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, int access, IntPtr security);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    static void Visibility(Overlay overlay, SyncedLyrics source, Func<string, SettingsWindow.ToggleSwitch> toggle)
    {
        var link = toggle("小卡跟隨歌詞顯示");
        Check(link.On && overlay.CardFollowsLyrics, "visibility default on");
        overlay.Show();
        var current = typeof(SyncedLyrics).GetField("latestTrack", Flags);
        Func<PlayingCard> card = () => (PlayingCard)typeof(Overlay).GetField("playingCard", Flags).GetValue(overlay);
        Action refresh = () => typeof(Overlay).GetMethod("RefreshCard", Flags).Invoke(overlay, null);
        var song = new SyncedLyrics.Track { Title = "Demo", Artist = "Fixture", Playing = true, Duration = 120,
            Seek = new SyncedLyrics.SeekRange { Session = new object(), End = 1200000000, Max = 1200000000,
                Send = ticks => { throw new Exception("unexpected seek"); } } };
        toggle("目前播放小卡").Flip();
        Check(card() == null, "no session on enable");
        current.SetValue(source, song);
        refresh();
        var view = card();
        var bounds = view.Bounds;
        Func<byte> alpha = () => (byte)typeof(PlayingCard).GetField("visibilityAlpha", Flags).GetValue(view);
        Action<int> pump = ms => {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < ms) { Application.DoEvents(); System.Threading.Thread.Sleep(5); }
        };
        pump(260);
        Check(alpha() == 255, "initial visibility fade");
        Check(view.Visible && !source.HasLyrics, "playing without lyrics");
        int changes = 0;
        view.VisibleChanged += delegate { changes++; };
        typeof(SyncedLyrics).GetProperty("Countdown", Flags).SetValue(source, 2, null);
        overlay.SetDimOnHover(true);
        var hover = new Overlay.HoverFade();
        hover.Update(true, System.Diagnostics.Stopwatch.GetTimestamp());
        typeof(Overlay).GetField("hover", Flags).SetValue(overlay, hover);
        refresh();
        Check(view.Visible && changes == 0, "interlude and hover fade keep card visible");
        var retry = typeof(SyncedLyrics).GetField("retryMetadataUntil", Flags);
        retry.SetValue(source, DateTimeOffset.UtcNow.AddMilliseconds(600));
        current.SetValue(source, null);
        refresh();
        Check(changes == 0 && view.Visible, "transient metadata gap");
        retry.SetValue(source, DateTimeOffset.MinValue);
        current.SetValue(source, song);
        refresh();
        typeof(PlayingCard).GetMethod("OnMouseDown", Flags).Invoke(view, new object[] {
            new MouseEventArgs(MouseButtons.Left, 1, view.Width / 2, view.Height - 4, 0) });
        Check(view.Capture, "scrub started");
        song.Playing = false;
        song.Paused = true;
        refresh(); refresh();
        pump(65);
        Check(view.Visible && !view.Capture && alpha() > 0 && alpha() < 255, "external pause fades and releases capture");
        pump(210);
        Check(!view.Visible && !view.Capture && changes == 1 &&
            typeof(PlayingCard).GetField("scrubbing", Flags).GetValue(view) == null, "pause clears capture without flashing");
        song.Playing = true;
        song.Paused = false;
        refresh();
        pump(65);
        Check(alpha() > 0 && alpha() < 255, "resume fade");
        pump(200);
        Check(view.Visible && card() == view && bounds == view.Bounds, "resume in place");
        toggle("小卡跟隨遊戲模式").Flip();
        overlay.ToggleGameMode();
        overlay.ToggleOverlay();
        refresh(); refresh();
        Check(view.Visible, "manual hide starts fade");
        pump(250);
        Check(!overlay.Visible && !view.Visible && changes == 3, "manual hide stays hidden");
        overlay.ToggleOverlay();
        Check(view.Visible && (GetWindowLong(view.Handle, -20) & 32) != 0, "show restores click-through");
        overlay.ToggleGameMode();
        Check((GetWindowLong(view.Handle, -20) & 32) == 0, "exit game restores input");
        current.SetValue(source, null);
        retry.SetValue(source, DateTimeOffset.UtcNow.AddMilliseconds(-1));
        refresh();
        pump(250);
        Check(!view.Visible, "session ended after skip window expired");
        link.Flip();
        Check(view.Visible, "independent mode");
        current.SetValue(source, song);
        link.Flip();
        refresh();
        pump(260);
        int commands = 0;
        bool accepted = true;
        source.TestTransport = command => {
            if (command != SyncedLyrics.TogglePlayback) throw new Exception("wrong command");
            commands++;
            return System.Threading.Tasks.Task.FromResult(accepted);
        };
        var session = new object();
        Action<bool> playing = active => {
            var next = new SyncedLyrics.Track { Title = song.Title, Artist = song.Artist, Playing = active,
                Paused = !active, Duration = 120, ArtworkSession = session };
            current.SetValue(source, next);
            refresh();
        };
        Action click = () => {
            var mouse = new MouseEventArgs(MouseButtons.Left, 1, view.Width * 330 / 440, view.Height / 2, 0);
            foreach (string method in new[] { "OnMouseDown", "OnMouseUp" })
                typeof(PlayingCard).GetMethod(method, Flags).Invoke(view, new object[] { mouse });
        };
        playing(true);
        click();
        playing(false);
        pump(300);
        Check(commands == 1 && view.Visible && alpha() == 255, "card pause keeps controls");
        click();
        playing(true);
        Check(commands == 2 && view.Visible, "resume from card");
        playing(false);
        pump(70);
        byte midway = alpha();
        playing(true);
        Check(midway > 0 && midway < 255 && alpha() == midway, "reverse without jump");
        pump(250);
        Check(view.Visible && alpha() == 255, "reverse completes");
        click();
        playing(false);
        session = new object();
        playing(false);
        pump(260);
        Check(!view.Visible, "session switch cancels pause exception");
        playing(true);
        pump(260);
        accepted = false;
        click();
        playing(false);
        pump(260);
        Check(!view.Visible, "rejected command cannot pin card");
        accepted = true;
        playing(true);
        pump(260);
        click();
        playing(false);
        overlay.ToggleOverlay();
        pump(260);
        overlay.ToggleOverlay();
        Check(!view.Visible, "manual hide overrides local pause");
        playing(true);
        pump(260);
        var pending = new System.Threading.Tasks.TaskCompletionSource<bool>();
        source.TestTransport = command => pending.Task;
        click();
        playing(false);
        pump(260);
        Check(view.Visible, "pause precedes transport reply");
        pending.SetResult(true);
        pump(50);
        link.Flip();
        link.Flip();
        pump(260);
        Check(!view.Visible, "relink clears pause exception");
        playing(true);
        pump(260);
        click();
        playing(false);
        current.SetValue(source, new SyncedLyrics.Track { Title = song.Title, Artist = song.Artist,
            Duration = 120, ArtworkSession = session });
        refresh();
        pump(260);
        Check(!view.Visible, "stop overrides card pause");
        playing(true);
        pump(260);
        click();
        playing(false);
        current.SetValue(source, new SyncedLyrics.Track { Title = "Other", Artist = song.Artist,
            Duration = 120, ArtworkSession = session, Paused = true });
        refresh();
        pump(260);
        Check(!view.Visible, "track switch clears pause exception");
        link.Flip();
        toggle("目前播放小卡").Flip();
        current.SetValue(source, song);
        refresh();
        Check(!overlay.CardEnabled && card() == null, "disabled stays off");
    }

    private static async Task LibraryGrant()
    {
        const string client = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string scopes = "user-read-currently-playing user-library-read user-library-modify";
        const string path = UpdateWorker.SettingsKey + @"\SpotifyLibrary";
        const string queue = UpdateWorker.SettingsKey + @"\SpotifyQueue";
        using (var key = Registry.CurrentUser.CreateSubKey(queue)) key.SetValue("Refresh", new byte[] { 7, 8 });
        Func<string, Map> reply = refresh => new Map { { "access_token", "synthetic-access" },
            { "refresh_token", refresh }, { "scope", scopes }, { "expires_in", 3600 } };
        Action<string, object> set = (field, value) => typeof(Api).GetField(field, BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, value);
        Action restart = () => {
            set("libraryClient", null); set("libraryRefresh", null); set("libraryToken", null);
            set("libraryRetry", DateTime.MinValue);
        };
        Action expire = () => { set("libraryExpires", DateTime.MinValue); set("libraryRetry", DateTime.MinValue); };
        var track = new SyncedLyrics.Track { Player = SyncedLyrics.SpotifyPlayer, Title = "Test", Artist = "Demo", Album = "Album", Duration = 180, Anchor = 10 };
        const string id = "1234567890123456789012";
        var item = new Map { { "type", "track" }, { "duration_ms", 180000 }, { "name", track.Title }, { "id", id },
            { "uri", "spotify:track:" + id }, { "album", new Map { { "name", track.Album } } },
            { "artists", new object[] { new Map { { "name", track.Artist } } } } };
        int reads = 0, writes = 0, renewals = 0;
        bool current = true;
        Func<string,string,string,object> request = (url, bearer, method) => {
            if (method != "GET") { writes++; throw new System.IO.IOException(); }
            System.Threading.Interlocked.Increment(ref reads);
            if (url.Contains("contains")) return false;
            return new Map { { "item", item }, { "progress_ms", 10000 } };
        };
        Func<string,object> exchange = form => {
            System.Threading.Interlocked.Increment(ref renewals);
            if (!form.Contains("client_id=" + client) || !form.EndsWith("initial") || form.Contains("scope=")) throw new Exception("grant binding");
            return reply("rotated");
        };
        Func<Api.LibraryState, Task<Api.LibraryState>> check = clicked => Api.CheckLibrary(track, () => current, clicked, request, exchange);
        var shortGrant = reply("initial");
        shortGrant["scope"] = "user-library-read";
        try { Api.AcceptLibraryToken(shortGrant, client); } catch (System.IO.InvalidDataException) { }
        Check(!Api.CanSave, "missing consent rejected");
        var shortLived = reply("initial");
        shortLived["expires_in"] = 31;
        Api.AcceptLibraryToken(shortLived, client);
        Check(await check(null) != null && renewals == 0, "unexpired access reused");
        await Task.Delay(1150);
        Check(await check(null) != null && renewals == 1, "natural expiry refreshes automatically");
        renewals = 0;
        Api.AcceptLibraryToken(reply("initial"), client);
        using (var key = Registry.CurrentUser.OpenSubKey(path))
        {
            var bytes = (byte[])key.GetValue("Grant");
            var plain = System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                bytes, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            Check(key.ValueCount == 1 && plain == client + "\n" + scopes + "\ninitial", "single DPAPI grant without access token");
        }
        restart();
        var results = await Task.WhenAll(check(null), check(null));
        Check(results[0] != null && results[1] != null && renewals == 1 && writes == 0, "restart and concurrent refresh");
        restart();
        exchange = form => {
            if (!form.EndsWith("rotated")) throw new Exception("rotation");
            var data = reply(null); data.Remove("scope"); return data;
        };
        var state = await check(null);
        Check(state != null, "rotated refresh persisted and omitted scope inherited");
        expire();
        exchange = form => { throw new System.IO.IOException(); };
        try { await check(state); } catch (System.IO.IOException) { }
        Check(Api.CanSave && writes == 0, "network failure retains grant");
        expire();
        exchange = form => new Map { { "retry", "90" } };
        await check(state);
        exchange = form => { throw new Exception("throttle ignored"); };
        Check(await check(null) == null && Api.CanSave, "rate limit retains grant and backs off");
        expire();
        exchange = form => { current = false; return reply("next"); };
        int before = reads;
        Check(await check(state) == null && reads == before && writes == 0, "skip during renew blocks callback");
        current = true;
        try { await check(state); } catch (System.IO.IOException) { }
        Check(writes == 1, "failed write attempted only once");
        expire();
        exchange = form => new Map { { "error", "invalid_grant" } };
        await check(null);
        restart();
        Check(!Api.CanSave && Api.LibraryClient == client, "revocation retains only prefill");
        Api.AcceptLibraryToken(reply("new"), client);
        Check(await check(state) == null && writes == 1, "old account state cannot write");
        expire();
        exchange = form => shortGrant;
        await check(null);
        Check(!Api.CanSave, "lost scope requires consent");
        Api.AcceptLibraryToken(reply("new"), client);
        expire();
        exchange = form => { Api.ForgetLibrary(); return reply("late"); };
        await check(null);
        restart();
        Check(!Api.CanSave && Api.LibraryClient == "", "disconnect rejects in-flight rotation");
        try { Api.AcceptLibraryToken(reply("late"), client, -1); } catch (OperationCanceledException) { }
        Check(!Api.CanSave, "obsolete consent callback ignored");
        using (var key = Registry.CurrentUser.OpenSubKey(queue))
            Check(((byte[])key.GetValue("Refresh"))[0] == 7, "queue remains separate");
    }

    private static void Hover(Overlay overlay)
    {
        long ms = System.Diagnostics.Stopwatch.Frequency / 1000;
        var fade = new Overlay.HoverFade();
        fade.Update(true, 0);
        Check(fade.Apply(200, 75 * ms) == 100 && fade.Apply(200, 160 * ms) == 0, "halfway and fully transparent");
        fade.Update(false, 200 * ms);
        Check(fade.Apply(120, 275 * ms) == 60 && fade.Apply(120, 360 * ms) == 120, "restore current base opacity");

        overlay.Show();
        overlay.SetDimOnHover(true);
        var type = typeof(Overlay);
        Func<string, object> get = name => type.GetField(name, Flags).GetValue(overlay);
        Action draw = () => type.GetMethod("DrawFrame", Flags).Invoke(overlay, null);
        Action<Point> move = p => type.GetMethod("UpdateHover", Flags).Invoke(overlay, new object[] { p });
        Action settle = () => { System.Threading.Thread.Sleep(180); draw(); };
        Func<byte> alpha = () => ((Overlay.HoverFade)get("hover")).Apply((byte)get("fadeTarget"), System.Diagnostics.Stopwatch.GetTimestamp());
        var frame = new Bitmap(240, 90, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(150, Color.Black));
            g.DrawString("Fixture\nReading\nTranslation", SystemFonts.DefaultFont, Brushes.White, 8, 6);
        }
        type.GetMethod("ReplaceFrame", Flags).Invoke(overlay, new object[] { frame, 0, 0 });
        type.GetField("fadeTarget", Flags).SetValue(overlay, (byte)177);
        draw();
        var hit = (Rectangle)get("lyricHitArea");
        var inside = new Point(hit.Left + hit.Width / 2, hit.Top + hit.Height / 2);
        var outside = new Point(hit.Right + 1, hit.Bottom + 1);
        move(inside);
        settle();
        move(inside);
        Check(alpha() == 0 && overlay.HasVisibleLyrics && !(bool)get("retryFrame") &&
            (Rectangle)get("lyricHitArea") == hit && get("shownFrame") == frame, "layer accepts zero and retains frame and hit area");
        move(outside);
        settle();
        Check(alpha() == 177 && overlay.HasVisibleLyrics, "leave restores layer");
        move(inside);
        settle();
        type.GetMethod("StartFade", Flags).Invoke(overlay, new object[] { (byte)0, 60 });
        settle();
        move(outside);
        draw();
        Check(!overlay.HasVisibleLyrics && get("shownFrame") == null && alpha() == 0, "real playback fade wins over hover exit");
        overlay.ToggleOverlay();
        move(outside);
        Check(!overlay.Visible, "manual hide stays hidden");
    }

    private static void Covers(SyncedLyrics source)
    {
        using (var card = new PlayingCard(source, null, delegate { }))
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            var session = new object();
            Func<string, Func<Bitmap>, SyncedLyrics.Track> song = (title, read) => new SyncedLyrics.Track {
                Title = title, Artist = "Fixture", Album = "Demo", Duration = 120, Playing = true,
                ArtworkSession = session, Artwork = read };
            Func<Color, Bitmap> art = color => {
                var image = new Bitmap(160, 160);
                using (var g = Graphics.FromImage(image)) g.Clear(color);
                return image;
            };
            Func<Bitmap> cover = () => (Bitmap)typeof(PlayingCard).GetField("cover", Flags).GetValue(card);
            Action<SyncedLyrics.Track> show = track => {
                typeof(SyncedLyrics).GetField("latestTrack", Flags).SetValue(source, track);
                card.UpdateTrack(track, 1);
            };
            int attempts = 0;
            var cold = song("A", () => {
                if (++attempts == 1) throw new System.IO.IOException();
                return null;
            });
            show(song("A", null));
            Check(card.Visible && cover() == null, "no thumbnail yet");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 5000 && cover() == null)
            {
                show(attempts < 2 ? cold : song("A", () => { attempts++; return art(Color.Red); }));
                Application.DoEvents();
                System.Threading.Thread.Sleep(10);
            }
            Check(cover() != null && attempts == 3 && watch.ElapsedMilliseconds >= 740, "error then empty then fresh thumbnail");
            var first = cover();
            show(song("A", null));
            Check(cover() == first, "same song retains decoded image");
            show(song("B", null));
            Check(cover() == null, "different song never inherits cover");
            show(song("A", null));
            Check(cover() == first, "immediate return uses matching cover");
            session = new object();
            var started = new System.Threading.ManualResetEventSlim();
            show(song("A", () => { started.Set(); gate.Wait(3000); return art(Color.Green); }));
            Check(started.Wait(2000), "old decode actually started");
            Check(cover() == null, "same metadata different session");
            show(song("C", () => art(Color.Blue)));
            gate.Set();
            watch.Restart();
            while (watch.ElapsedMilliseconds < 600) { Application.DoEvents(); System.Threading.Thread.Sleep(5); }
            Check(cover() != null && cover().GetPixel(0, 0).B == 255, "late result cannot overwrite latest song");
            int failures = 0;
            var missing = song("D", () => { failures++; return null; });
            watch.Restart();
            while (watch.ElapsedMilliseconds < 9000)
            {
                show(missing);
                Application.DoEvents();
                System.Threading.Thread.Sleep(15);
            }
            Check(failures == 6 && cover() == null, "bounded retry on permanently empty stream");
            typeof(PlayingCard).GetField("nextCoverRead", Flags).SetValue(card, 0L);
            var late = song("D", () => { failures++; return art(Color.Red); });
            show(late);
            Check(!(bool)typeof(PlayingCard).GetField("loadingCover", Flags).GetValue(card), "poll alone cannot restart retries");
            late.ArtworkRevision++;
            show(late);
            watch.Restart();
            while (watch.ElapsedMilliseconds < 2000 && cover() == null)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(10);
            }
            Check(failures == 7 && cover() != null, "fresh metadata recovers after retry budget");
        }
    }

    static void Spectrum(SyncedLyrics source)
    {
        int[] tones = { 90, 300, 1000, 3200, 9600 };
        for (int band = 0; band < tones.Length; band++)
        {
            var bands = new CardSpectrum.Bands();
            for (int n = 0; n < 1600; n++)
            {
                short sample = (short)(6000 * Math.Sin(n * 2 * Math.PI * tones[band] / 48000));
                bands.Sample(sample, (short)-sample);
            }
            bands.Step(1.0 / 30);
            float peak = bands.Level[band];
            for (int i = 0; i < 5; i++) if (i != band && bands.Level[i] >= peak) throw new Exception("wrong band");
            bands.Step(1.0 / 30);
            Check(peak > 0.25 && peak < 0.8 && bands.Level[band] < peak && bands.Level[band] > peak / 2,
                "dominant band and release " + tones[band]);
            for (int i = 0; i < 40; i++) bands.Step(1.0 / 30);
            Check(!bands.Step(1.0 / 30) && bands.Level[band] == 0, "silent idle " + tones[band]);
        }
        var noise = new CardSpectrum.Bands();
        for (int i = 0; i < 1600; i++) noise.Sample(5, -5);
        Check(!noise.Step(1.0 / 30), "noise gate");
        Check(!CardSpectrum.Supported("SpotifyHelper") && !CardSpectrum.Supported("chrome.exe"), "no partial app matches");
        using (var card = new PlayingCard(source, null, delegate { }))
        {
            Func<CardSpectrum> worker = () => (CardSpectrum)typeof(PlayingCard).GetField("spectrum", Flags).GetValue(card);
            var track = new SyncedLyrics.Track { Playing = true, AudioApp = "Spotify.exe", ArtworkSession = new object(),
                Title = "Demo", Artist = "Fixture", Player = SyncedLyrics.SpotifyPlayer, Duration = 180 };
            card.UpdateTrack(track, 1);
            var first = worker();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 3000 && (first == null || !first.Started))
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(10);
            }
            Check(first != null && first.Started, "WASAPI process loopback opened on isolated test process");
            var publish = typeof(CardSpectrum).GetMethod("Publish", Flags);
            var levels = (float[])typeof(PlayingCard).GetField("bars", Flags).GetValue(card);
            publish.Invoke(first, new object[] { new float[] { 0, 0, 1, 0, 0 } });
            Application.DoEvents();
            card.Refresh();
            Check(levels[2] == 1 && levels[1] == 0, "band update on card thread");
            card.UpdateTrack(track, 1);
            Check(first != null && first == worker(), "stable source");
            track.ArtworkSession = new object();
            card.UpdateTrack(track, 1);
            Check(worker() != null && first != worker(), "session replaced");
            publish.Invoke(first, new object[] { new float[] { 1, 1, 1, 1, 1 } });
            Application.DoEvents();
            Check(levels[0] == 0 && levels[2] == 0, "old session callback ignored");
            track.Playing = false;
            card.UpdateTrack(track, 1);
            Check(worker() == null, "paused");
            track.Playing = true;
            card.UpdateTrack(track, 1);
            card.Hide();
            Check(worker() == null, "hidden");
            track.Player = SyncedLyrics.BrowserPlayer;
            card.UpdateTrack(track, 1);
            Check(worker() == null, "browser fallback");
        }
    }

    // Frozen v1.13.1 sampler for identical-cover visual comparisons only.
    private sealed class LegacyPalette
    {
        internal readonly ColorBlend Surface;
        internal readonly Color Ink, Secondary, Accent, Tint;
        internal static readonly LegacyPalette Neutral = new LegacyPalette(Color.FromArgb(54, 54, 54), 48);

        private static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        private LegacyPalette(Color hue, double brightness)
        {
            bool light = brightness >= 155;
            int tone = (int)(light ? 223 + (brightness - 155) * 0.26 : 14 + brightness * 0.12);
            Color baseTone = Color.FromArgb(tone, tone, tone);
            // Limit only the luminance extremes. Mixing with neutral grey preserves hue.
            double luma = 0.21 * hue.R + 0.72 * hue.G + 0.07 * hue.B;
            if (!light && luma > 99) hue = Mix(Color.Black, hue, 99 / luma);
            if (light && luma < 159) hue = Mix(Color.White, hue, 96 / (255 - luma));
            Tint = hue;
            double strength = light ? 0.62 : 0.56;
            Color left = Mix(baseTone, hue, strength);
            Color middle = Mix(baseTone, hue, strength * 0.74);
            Color right = Mix(baseTone, hue, strength * 0.48);
            Surface = new ColorBlend { Positions = new[] { 0f, 0.46f, 1f }, Colors = new[] {
                left, middle, right } };
            Ink = light ? Color.FromArgb(14, 14, 14) : Color.White;
            Secondary = Mix(Ink, middle, light ? 0.09 : 0.06);
            Accent = Mix(hue, light ? Color.Black : Color.White, light ? 0.68 : 0.84);
        }

        internal static LegacyPalette FromCover(Bitmap image)
        {
            // Whites and shadows inform surface brightness, but never dilute the winning hue.
            var bins = new int[24, 4];
            int count = 0, colorful = 0;
            double brightness = 0;
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    Color c = image.GetPixel((2 * x + 1) * image.Width / 32, (2 * y + 1) * image.Height / 32);
                    if (c.A < 128) continue;
                    double luma = 0.21 * c.R + 0.72 * c.G + 0.07 * c.B;
                    brightness += luma;
                    count++;
                    int high = Math.Max(c.R, Math.Max(c.G, c.B)), low = Math.Min(c.R, Math.Min(c.G, c.B));
                    if (high - low < 16) continue;
                    colorful++;
                    int bin = (int)((c.GetHue() + 7.5) / 15) % 24;
                    int weight = (int)((high - low) * (0.5 + luma / 255));
                    bins[bin, 0] += weight;
                    bins[bin, 1] += weight * c.R;
                    bins[bin, 2] += weight * c.G;
                    bins[bin, 3] += weight * c.B;
                }
            int best = 0;
            for (int i = 1; i < 24; i++)
                if (bins[i, 0] > bins[best, 0]) best = i;
            if (count == 0) return Neutral;
            brightness /= count;
            int total = bins[best, 0];
            if (colorful * 20 < count || total == 0)
            {
                int grey = (int)(brightness < 155 ? 22 + brightness * 0.32 : brightness);
                return new LegacyPalette(Color.FromArgb(grey, grey, grey), brightness);
            }
            return new LegacyPalette(Color.FromArgb(bins[best, 1] / total, bins[best, 2] / total,
                bins[best, 3] / total), brightness);
        }
    }

    static void Matrix()
    {
        var type = typeof(PlayingCard).GetField("palette", Flags).FieldType;
        var sample = type.GetMethod("FromCover", BindingFlags.Static | BindingFlags.NonPublic);
        var fields = new System.Collections.Generic.HashSet<string>();
        using (var cover = new Bitmap(64,64))
        using (var g = Graphics.FromImage(cover))
        foreach (var accent in new[]{ Brushes.Coral, Brushes.DodgerBlue, Brushes.Gold, Brushes.MediumPurple })
        for (int bias = 0; bias < 4; bias++)
        {
            int previous = -1;
            for (int level = 0; level < 5; level++)
            {
                g.Clear(Color.FromArgb(16+level*15, 58+level*22, 18+level*15+bias*11));
                g.FillRectangle(accent, 48, 0, 16, 64);
                var palette = sample.Invoke(null, new object[]{cover});
                var stops = ((ColorBlend)type.GetField("Surface",Flags).GetValue(palette)).Colors;
                if (stops[0].G <= previous || stops[0].G <= stops[0].R) throw new Exception("green lightness");
                previous = stops[0].G;
                fields.Add(stops[0].Name + stops[1].Name + stops[2].Name);
                if (accent == Brushes.Coral && stops[2].R <= stops[2].B ||
                    accent == Brushes.DodgerBlue && stops[2].B <= stops[2].R) throw new Exception("secondary hue");
            }
        }
        Check(fields.Count >= 76, "distinct gradients " + fields.Count + "/80");
    }

    static void Compare(PlayingCard card, Bitmap image, Graphics canvas, int top)
    {
        canvas.DrawImage(image, 20, top+8, 84, 84);
        var field = typeof(PlayingCard).GetField("palette", Flags);
        var type = field.FieldType;
        var actual = field.GetValue(card);
        var old = LegacyPalette.FromCover(image);
        var factory = type.GetMethod("FromCover", BindingFlags.Static | BindingFlags.NonPublic);
        var legacy = factory.Invoke(null, new object[]{image});
        foreach (string name in new[]{"Surface","Ink","Secondary","Accent","Tint"})
            type.GetField(name,Flags).SetValue(legacy, typeof(LegacyPalette).GetField(name,Flags).GetValue(old));
        // Melos CapsulePalette.Tint projection only, sharing our sampled pigments and renderer.
        var model = factory.Invoke(null, new object[]{image});
        var p = (double[])type.GetField("Pigments",Flags).GetValue(model);
        bool light = p[0] >= .69;
        var tone = type.GetMethod("Tone", BindingFlags.Static | BindingFlags.NonPublic);
        Func<double,double,double,Color> project = (l,c,h) => (Color)tone.Invoke(null,new object[]{l,c,h});
        ((ColorBlend)type.GetField("Surface",Flags).GetValue(model)).Colors = new[]{
            project(light ? .87 : .33, Math.Min(p[1], light ? .11 : .13), p[2]),
            project(light ? .90 : .26, Math.Min(p[1]*.78, light ? .08 : .10), p[2]),
            project(light ? .93 : .21, Math.Min(p[1]*.60, light ? .055 : .075), p[3]) };
        int x = 130;
        foreach (var variant in new[]{legacy,actual,model})
        {
            field.SetValue(card, variant);
            card.Refresh();
            var layer = typeof(PlayingCard).GetField("cardLayer", Flags).GetValue(card);
            var frame = (Bitmap)layer.GetType().GetField("surface", Flags).GetValue(layer);
            canvas.DrawImage(frame, x, top+12, 440, 76);
            x += 460;
        }
        field.SetValue(card, actual);
    }

    static double RelativeLight(Color c)
    {
        Func<byte,double> component = b => b <= 10 ? b / 3294.6 : Math.Pow((b / 255.0 + .055) / 1.055, 2.4);
        return .05 + .2126 * component(c.R) + .7152 * component(c.G) + .0722 * component(c.B);
    }

    static void CheckLabelContrast(PlayingCard card)
    {
        var field = typeof(PlayingCard).GetField("palette", Flags);
        var original = field.GetValue(card);
        var type = field.FieldType;
        var create = type.GetConstructors(Flags)[0];
        var glass = typeof(PlayingCard).GetField("glass", Flags);
        double minimum = 100;
        int count = 0;
        foreach (double brightness in new[]{.18, .49, .689, .69, .78, .94})
        foreach (double chroma in new[]{.08, .16})
        for (int hue = 25; hue < 360; hue += 30)
        {
            var colors = create.Invoke(new object[]{ brightness, chroma, (double)hue, (double)hue, chroma });
            field.SetValue(card, colors);
            foreach (bool gradient in new[]{true, false})
            foreach (int transparency in new[]{0, 21, 35})
            {
                card.SetSurface(gradient, transparency);
                card.Refresh();
                var bg = (Bitmap)glass.GetValue(card);
                foreach (int desktop in new[]{0, 255})
                foreach (int x in new[]{81, 160, 239})
                foreach (string label in new[]{"Ink", "Secondary"})
                {
                    Color c = bg.GetPixel(x * bg.Width / 440, (label == "Ink" ? 25 : 51) * bg.Height / 76);
                    if (c.A != 255 - 255 * transparency / 100) throw new Exception("label alpha");
                    Func<int,int> composite = v => (v*c.A + desktop*(255-c.A) + 127) / 255;
                    double backdrop = RelativeLight(Color.FromArgb(composite(c.R), composite(c.G), composite(c.B)));
                    double text = RelativeLight((Color)type.GetField(label, Flags).GetValue(colors));
                    minimum = Math.Min(minimum, Math.Max(text/backdrop, backdrop/text));
                    count++;
                }
            }
        }
        field.SetValue(card, original);
        card.SetSurface(false, 21);
        card.Refresh();
        Check(count == 10368 && minimum >= 4.5, "glass label contrast cases=" + count + " min=" + minimum);
    }

    static void Palette(Overlay overlay, SyncedLyrics source, Control page)
    {
        var gradient = (SettingsWindow.ToggleSwitch)Find(page, "漸層背景");
        var slider = (SettingsWindow.CardScaleSlider)Find(page, "小卡背景透明度");
        Check(gradient.On && overlay.CardTransparency == 21, "gradient defaults");
        ((SettingsWindow.ToggleSwitch)Find(page, "小卡跟隨歌詞顯示")).Flip();
        ((SettingsWindow.ToggleSwitch)Find(page, "目前播放小卡")).Flip();
        var card = (PlayingCard)typeof(Overlay).GetField("playingCard", Flags).GetValue(overlay);
        Action<int> set = value => slider.GetType().GetMethod("Set", Flags).Invoke(slider, new object[]{value});
        var colors = new[] { Color.FromArgb(22, 49, 32), Color.FromArgb(135, 189, 226), Color.Black,
            Color.White, Color.FromArgb(123, 123, 123), Color.FromArgb(200, 91, 28),
            Color.SeaGreen, Color.SeaGreen, Color.DarkSlateGray, Color.MediumAquamarine };
        string[] titles = { "Forest Study", "Open Water", "Night Print", "Snowline", "Graphite", "Burnt Orange",
            "Green / Coral", "Green / Blue", "Deep Teal", "Sea Glass" };
        Matrix();
        using (var compare = new Bitmap(1520, 1100))
        using (var panel = Graphics.FromImage(compare))
        using (var sheet = new Bitmap(1060, 1068))
        using (var canvas = Graphics.FromImage(sheet))
        using (var heading = new Font("Segoe UI", 12, FontStyle.Bold))
        {
            panel.Clear(Color.FromArgb(36, 38, 45));
            panel.DrawString("Cover", heading, Brushes.White, 21, 16);
            panel.DrawString("v1.13.1", heading, Brushes.White, 130, 16);
            panel.DrawString("PR #30", heading, Brushes.White, 590, 16);
            panel.DrawString("Melos Tint model *", heading, Brushes.White, 1050, 16);
            panel.DrawString("* Tint projection only, using PR pigments and WinForms controls. Synthetic covers, 21% transparency.", heading, Brushes.White, 20, 1062);
            canvas.Clear(Color.FromArgb(36, 38, 45));
            canvas.DrawString("Cover", heading, Brushes.White, 21, 16);
            canvas.DrawString("Gradient   /   21% transparent", heading, Brushes.White, 130, 16);
            canvas.DrawString("Solid   /   21% transparent", heading, Brushes.White, 590, 16);
            for (int i = 0; i < colors.Length; i++)
            {
                int top = i * 100 + 54;
                var image = new Bitmap(160, 160);
                using (var g = Graphics.FromImage(image))
                {
                    g.Clear(colors[i]);
                    if (i == 0)
                    {
                        // Several dim greens surround a small vivid warm centre.
                        for (int j = 0; j < 6; j++)
                            using (var leaf = new SolidBrush(Color.FromArgb(14+j*4, 40+j*6, 33-j*2)))
                                g.FillRectangle(leaf, 27*j, 0, 27, 160);
                        g.FillEllipse(Brushes.PeachPuff, 59, 28, 42, 49);
                        g.FillPolygon(Brushes.Coral, new[] { new Point(80, 58), new Point(45, 142), new Point(115, 142) });
                        g.FillRectangle(Brushes.WhiteSmoke, 7, 100, 31, 13);
                    }
                    else if (i >= 6) g.FillRectangle(i == 6 ? Brushes.Coral : Brushes.DodgerBlue, 120, 0, 40, 160);
                    else if (i == 4) g.FillRectangle(Brushes.OrangeRed, 66, 66, 24, 24);
                    else
                    {
                        g.FillEllipse(i == 3 ? Brushes.Black : Brushes.White, 48, 28, 64, 64);
                        g.FillPolygon(i == 1 ? Brushes.SteelBlue : i == 5 ? Brushes.Maroon : Brushes.Gray,
                            new[] { new Point(0, 140), new Point(160, 85), new Point(160, 160), new Point(0, 160) });
                    }
                }
                canvas.DrawImage(image, 20, top+8, 84, 84);
                var song = new SyncedLyrics.Track { Title = titles[i], Artist = "Synthetic cover", Duration = 150 };
                typeof(SyncedLyrics).GetField("latestTrack", Flags).SetValue(source, song);
                card.UpdateTrack(song, 1);
                typeof(PlayingCard).GetMethod("ApplyCover", Flags).Invoke(card, new object[]{image, 1});
                typeof(PlayingCard).GetMethod("EndFade", Flags).Invoke(card, null);
                for (int mode = 0; mode < 2; mode++)
                {
                    if (gradient.On != (mode == 0)) gradient.Flip();
                    foreach (int value in new[]{ 0, 35, 21 })
                    {
                        set(value);
                        card.Refresh();
                        var layer = typeof(PlayingCard).GetField("cardLayer", Flags).GetValue(card);
                        var frame = (Bitmap)layer.GetType().GetField("surface", Flags).GetValue(layer);
                        var bg = (Bitmap)typeof(PlayingCard).GetField("glass", Flags).GetValue(card);
                        var tint = bg.GetPixel(bg.Width / 2, bg.Height / 2);
                        if (tint.A != 255 - 255 * value / 100 || frame.GetPixel(frame.Width / 2, frame.Height / 2).A != tint.A ||
                            frame.GetPixel(frame.Width * 38 / 440, frame.Height / 2).A != 255 ||
                            frame.GetPixel(frame.Width * 330 / 440, frame.Height / 2).A < 250) throw new Exception("alpha " + value);
                        if ((i >= 2 && i <= 4) && (tint.R != tint.B || tint.R != tint.G || (tint.R > 150) != (i == 3)))
                            throw new Exception("neutral or brightness");
                        if (i == 0 && tint.G <= Math.Max(tint.R, tint.B) + 5 || i == 1 && tint.B <= tint.R || i == 5 && tint.R <= tint.G)
                            throw new Exception("hue");
                        if (mode == 1 && tint != bg.GetPixel(bg.Width / 4, bg.Height / 2)) throw new Exception("solid");
                        if (value == 21)
                        {
                            Console.WriteLine("{0} mode={1} mid=#{2:X2}{3:X2}{4:X2}", titles[i], mode, tint.R, tint.G, tint.B);
                            canvas.DrawImage(frame, 130 + mode * 460, top + 12, 440, 76);
                            if (mode == 0) Compare(card, image, panel, top);
                        }
                    }
                }
                Check(card.Visible && overlay.CardScale == 100, "surface modes and alpha " + colors[i].Name);
            }
            CheckLabelContrast(card);
            compare.Save("dist/card-compare.png", System.Drawing.Imaging.ImageFormat.Png);
            sheet.Save("dist/card-palette.png", System.Drawing.Imaging.ImageFormat.Png);
        }
        slider.GetType().GetMethod("OnKeyDown", Flags).Invoke(slider, new object[]{new KeyEventArgs(Keys.Right)});
        Check(overlay.CardTransparency == 22 && !overlay.CardGradient, "keyboard and solid preference");
    }

    static int Main(string[] args)
    {
        int result = 1;
        var worker = new System.Threading.Thread(() => { result = Run(args.Length > 0 ? args[0] : ""); });
        worker.Start();
        worker.Join();
        return result;
    }

    static int Run(string mode)
    {
        try
        {
            if (mode == "library") { LibraryGrant().GetAwaiter().GetResult(); return 0; }
            var desk = CreateDesktop("Card" + TestIdentity.Id, IntPtr.Zero, IntPtr.Zero, 0, 0x1ff, IntPtr.Zero);
            if (desk == IntPtr.Zero || !SetThreadDesktop(desk)) throw new Exception("isolated desktop");
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            SyncedLyrics.StoreRoot = System.IO.Path.Combine("dist", TestIdentity.Id);
            var source = new SyncedLyrics((song, ct) => null, key => null);
            source.StopReading();
            if (mode == "spectrum") { Spectrum(source); return 0; }
            if (mode == "cover") { Covers(source); return 0; }
            using (var overlay = new Overlay(IntPtr.Zero, new string[0], source))
            using (var under = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual })
            {
                if (mode == "hover") { Hover(overlay); return 0; }
                overlay.MenuView.Settings.PerformClick();
                var settings = overlay.OpenSettings();
                settings.ShowCategory(3);
                Application.DoEvents();
                Func<string, SettingsWindow.ToggleSwitch> toggle = title => (SettingsWindow.ToggleSwitch)Find(settings.Content, title);
                if (mode == "profiles") Profiles(overlay, settings, toggle);
                else if (mode == "palette") Palette(overlay, source, settings.Content);
                else if (mode == "visibility") Visibility(overlay, source, toggle);
                else GameInput(overlay, source, toggle, under);
                settings.Close();
            }
            using (var reopened = new Overlay(IntPtr.Zero, new string[0], source))
                if (mode == "profiles") Check(reopened.ProfileNames.Length == 1 &&
                    reopened.ProfileKey("Fixture") == 0x378 && reopened.ProfileSummary("Fixture").Contains("Segoe UI") && reopened.CardFollowsGame,
                    "profile and card preference survive restart");
                else Check(mode == "palette" ? !reopened.CardGradient && reopened.CardTransparency == 22 :
                    reopened.CardFollowsGame && !reopened.CardFollowsLyrics && (Point?)typeof(Overlay).GetField("cardPosition", Flags).GetValue(reopened) == savedPosition, "preference survived reopen");
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
        finally { Registry.CurrentUser.DeleteSubKeyTree(UpdateWorker.SettingsKey, false); }
    }

    static void GameModes()
    {
        Func<string, string, bool> verify = (xml, file) => Overlay.GameManifest(
            new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml)), @"C:\Package", file);
        const string manifest = "<Game><TitleId>1234ABCD</TitleId><ExecutableList><Executable Name='Bin\\Title.exe'/></ExecutableList></Game>";
        Check(verify(manifest, @"C:\Package\bin\Title.exe"), "matching packaged game executable");
        Check(!verify(manifest, @"C:\Package\browser.exe") && !verify(manifest, @"C:\Other\Bin\Title.exe") &&
            !verify(manifest.Replace("1234ABCD", "0"), @"C:\Package\Bin\Title.exe"), "wrong exe, package or title rejected");
        using (var window = new Form())
        using (var probe = new Form())
        {
            const int modifiers = 7;
            var real = new ShortcutMap((id, value) => Native.RegisterHotKey(window.Handle, id, (uint)(value >> 8), (uint)(value & 255)),
                id => Native.UnregisterHotKey(window.Handle, id), on => true);
            for (int i = 1; i < ShortcutMap.Game; i++) real.Change(i, 0);
            real.Change(ShortcutMap.Game, 0x700 | (int)Keys.F22);
            Func<Keys, bool> free = k => {
                if (!Native.RegisterHotKey(probe.Handle, 91, modifiers, (uint)k)) return false;
                Native.UnregisterHotKey(probe.Handle, 91);
                return true;
            };
            try
            {
                Check(real.Start() == "" && !free(Keys.F22), "Win32 global registration");
                Check(real.UseGameKey(0x700 | (int)Keys.F23) && free(Keys.F22) && !free(Keys.F23), "Win32 game registration");
                Check(real.UseGameKey(0) && free(Keys.F23) && !free(Keys.F22), "Win32 foreground release");
            }
            finally { real.Stop(); }
        }
        var keys = new System.Collections.Generic.Dictionary<int, int>();
        int calls = 0;
        var map = new ShortcutMap((id, value) => {
            calls++;
            if (value == 0x379 || keys.ContainsValue(value)) return false;
            keys.Add(id, value);
            return true;
        }, id => keys.Remove(id), on => true);
        using (var root = Registry.CurrentUser.CreateSubKey(UpdateWorker.SettingsKey + @"\TestModes"))
        {
            root.SetValue("AutoGameMode", 1);
            map.Load(root);
            map.UpdateForeground("Unknown", false, true);
            Check(!map.GameMode && map.AutoGameMode && !map.DetectGames, "legacy opt-in stays custom only");
            map.UpdateForeground("Saved", true);
            Check(map.GameMode, "configured foreground");
            map.SetDetection(true, true);
            map.UpdateForeground("Browser", true);
            Check(!map.GameMode, "auto ignores profile without game metadata");
            map.UpdateForeground("Verified", false, true);
            Check(map.GameMode, "verified automatic game");
            map.UpdateForeground("Video", false);
            Check(!map.GameMode, "video ignored");
            map.SetDetection(true, false);
            map.UpdateForeground("Saved", true, true);
            Check(!map.GameMode, "both off");
            map.Change(ShortcutMap.Game, 0x377);
            map.Start();
            Check(map.UseGameKey(0x378) && keys.ContainsValue(0x378) && !keys.ContainsValue(0x377), "profile replaces global");
            int registrations = calls;
            Check(map.UseGameKey(0x378) && calls == registrations, "no duplicate registration");
            map.ToggleProfileMode();
            Check(map.GameMode && !map.ManualGameMode, "local toggle is temporary");
            map.Save(root);
            Check((int)root.OpenSubKey("Shortcuts").GetValue("Game") == 0x377 && (int)root.GetValue("GameMode") == 0, "global preference untouched");
            Check(!map.UseGameKey(0x379) && keys.ContainsValue(0x377) && !keys.ContainsValue(0x378), "conflict restores global");
            Check(!map.UseGameKey(map[4]) && keys.ContainsValue(map[4]), "media key protected");
            map.UseGameKey(0x378);
            map.WindowDestroyed();
            keys.Clear();
            Check(map.RestoreKeyboard() == "" && keys.ContainsValue(0x378), "handle recreation preserves profile key");
            map.UseGameKey(0);
            map.UpdateForeground("desktop", false);
            Check(!map.GameMode && keys.ContainsValue(0x377) && !keys.ContainsValue(0x378), "foreground exit restores global");
            map.Stop();
            Check(keys.Count == 0, "all registrations released");
        }
    }

    static void Profiles(Overlay overlay, SettingsWindow settings, Func<string, SettingsWindow.ToggleSwitch> toggle)
    {
        GameModes();
        var page = settings.Content;
        Check(overlay.ProfileNames.Length == 0 && Find(page, "遊戲專屬設定") != null, "empty list with add action");
        var section = toggle("目前播放小卡").Parent.Parent;
        foreach (string name in new[] { "小卡跟隨歌詞顯示", "小卡跟隨遊戲模式", "漸層背景", "小卡背景透明度", "小卡大小" })
            Check(Find(page, name).Parent.Parent == section, name);
        Check(toggle("遊戲模式").Parent.Parent != section && toggle("自動遊戲模式").Parent.Parent == toggle("遊戲模式").Parent.Parent, "separate game section");
        toggle("小卡跟隨遊戲模式").Flip();
        string shortcut = overlay.Shortcuts.Describe(ShortcutMap.Game);
        toggle("自動遊戲模式").Flip();
        Check(overlay.Shortcuts.DetectGames && !toggle("自訂指定遊戲").On, "auto switch connected");
        toggle("自訂指定遊戲").Flip();
        Check(overlay.Shortcuts.AutoGameMode && !toggle("自動遊戲模式").On, "custom replaces auto");
        toggle("自訂指定遊戲").Flip();
        var legacy = new[] { 20, 40, 640, 180, 1, 0 };
        string path = UpdateWorker.SettingsKey + @"\GameProfiles";
        using (var key = Registry.CurrentUser.CreateSubKey(path))
        {
            key.SetValue("Future", "unknown");
            key.SetValue("Fixture", string.Join(",", legacy));
        }
        typeof(Overlay).GetMethod("LoadProfiles", Flags).Invoke(overlay, null);
        Check(!overlay.WriteProfile("Future", legacy), "unknown format protected");
        Check(overlay.WriteProfile("Temporary", legacy), "add profile");
        settings.ShowCategory(3);
        var pair = (SettingsWindow.ButtonPair)Find(page, "Fixture");
        Check(pair != null && Find(page, "Temporary") != null && overlay.ProfileSummary("Fixture").Contains("舊版"), "legacy and new rows");
        var profiles = (System.Collections.Generic.Dictionary<string,int[]>)typeof(Overlay).GetField("profiles", Flags).GetValue(overlay);
        var apply = typeof(Overlay).GetMethod("ApplyProfile", Flags);
        apply.Invoke(overlay, new object[] { profiles["Fixture"] });
        Check(((string)typeof(SettingsWindow.Row).GetField("hint", Flags).GetValue(pair.Parent)).Contains("套用中"), "live applied status");
        apply.Invoke(overlay, new object[] { null });
        using (var timer = new Timer { Interval = 100 })
        {
            timer.Tick += delegate {
                foreach (Form f in Application.OpenForms)
                    if (f.Text == "Fixture · 遊戲設定")
                    {
                        timer.Stop();
                        foreach (Control c in f.Controls)
                            if (c is ComboBox && ((ComboBox)c).Items.Count == 6) ((ComboBox)c).SelectedIndex = 5;
                        f.DialogResult = DialogResult.OK;
                        return;
                    }
            };
            timer.Start();
            ((SettingsWindow.FlatButton)pair.First).Press();
        }
        Check(profiles["Fixture"].Length == 24 && profiles["Fixture"][22] == 5, "edit from list without exe");
        for (int i = 0; i < 6; i++) if (profiles["Fixture"][i] != legacy[i]) throw new Exception("legacy field changed");
        Check(overlay.SetProfileKey("Fixture", (int)Keys.A) != null, "ordinary typing protected");
        Check(overlay.SetProfileKey("Fixture", 0x378) == null && overlay.SetProfileKey("Temporary", 0x377) == null, "profile key save");
        settings.ShowCategory(3);
        var actions = (SettingsWindow.ButtonPair)((SettingsWindow.ButtonPair)Find(page, "Fixture")).Second;
        Check(actions.First.Text == ShortcutMap.Label(0x378), "profile key visible");
        string before = string.Join(",", profiles["Fixture"]);
        Check(overlay.WriteProfile("Temporary", null), "remove by name");
        Check(before == string.Join(",", profiles["Fixture"]) && shortcut == overlay.Shortcuts.Describe(ShortcutMap.Game) &&
            !overlay.Shortcuts.AutoGameMode, "other profile and global shortcut unchanged");
        settings.ShowCategory(3);
        Check(overlay.ProfileKey("Temporary") == 0 && Find(page, "Temporary") == null && Find(page, "Fixture") != null, "only selected profile removed");
        using (var key = Registry.CurrentUser.OpenSubKey(path))
            Check((string)key.GetValue("Future") == "unknown" && key.GetValue("Temporary") == null, "registry siblings intact");
    }

    static Point? savedPosition;

    static void GameInput(Overlay overlay, SyncedLyrics source, Func<string, SettingsWindow.ToggleSwitch> toggle, Form under)
    {
        toggle("小卡跟隨歌詞顯示").Flip();
        var follow = toggle("小卡跟隨遊戲模式");
        Check(!follow.On && !overlay.CardFollowsGame, "default off");
        toggle("目前播放小卡").Flip();
        var card = (PlayingCard)typeof(Overlay).GetField("playingCard", Flags).GetValue(overlay);
        under.Bounds = card.Bounds;
        under.Show();
        int seeks = 0;
        var track = new SyncedLyrics.Track { Title = "Demo", Artist = "Fixture", Duration = 120,
            Seek = new SyncedLyrics.SeekRange { Session = new object(), End = 1200000000, Max = 1200000000,
                Send = ticks => { seeks++; return true; } } };
        typeof(SyncedLyrics).GetField("latestTrack", Flags).SetValue(source, track);
        card.UpdateTrack(track, 1);
        Action<bool, string> hit = (through, label) => {
            card.Refresh();
            int style = GetWindowLong(card.Handle, -20);
            foreach (int x in new[] { 120, 294, 330, 366, 406, 210 })
            {
                var point = card.PointToScreen(new Point(x * card.Width / 440, (x == 210 ? 71 : 38) * card.Height / 76));
                if (WindowFromPoint(point) != (through ? under.Handle : card.Handle))
                    throw new Exception(label + " unexpected hit at " + point);
            }
            Check(card.Visible && (style & 0x08080008) == 0x08080008 && ((style & 32) != 0) == through,
                label + " style=" + style.ToString("X"));
        };
        Action<string, int, int> mouse = (name, x, y) => typeof(PlayingCard).GetMethod(name, Flags).Invoke(card,
            new object[] { new MouseEventArgs(MouseButtons.Left, 1, x * card.Width / 440, y * card.Height / 76, 0) });
        Func<string, object> state = name => typeof(PlayingCard).GetField(name, Flags).GetValue(card);
        overlay.ToggleGameMode();
        hit(false, "manual unlinked");
        Action middle = () => {
            foreach (string name in new[] { "OnMouseDown", "OnMouseUp" })
                typeof(PlayingCard).GetMethod(name, Flags).Invoke(card, new object[] {
                    new MouseEventArgs(MouseButtons.Middle, 1, 120, 38, 0) });
        };
        Point start = card.Location;
        mouse("OnMouseDown", 120, 38);
        mouse("OnMouseMove", 160, 20);
        mouse("OnMouseUp", 160, 20);
        Check(card.Location == start && !card.Capture, "normal left cannot move");
        middle();
        mouse("OnMouseDown", 210, 71);
        mouse("OnMouseMove", 250, 50);
        Check(card.Location != start && state("scrubbing") == null, "adjust instead of seek");
        follow.Flip();
        hit(true, "linked manual");
        middle();
        Check(card.Location == start && !card.Capture && !(bool)state("adjusting"), "game cancels drag and blocks middle");
        follow.Flip();
        hit(false, "unlink while playing");
        overlay.ToggleGameMode();
        follow.Flip();
        hit(false, "desktop");
        overlay.Shortcuts.SetDetection(false, true);
        Action<string> foreground = name => typeof(Overlay).GetMethod("UpdateGameInput", Flags).Invoke(overlay, new object[]{ name, name == "FixtureGame" });
        foreach (int x in new[]{ 120, 294, 330, 366, 406, 210 })
        {
            if (x == 120) middle();
            int y = x == 210 ? 71 : 38;
            mouse("OnMouseMove", x, y);
            mouse("OnMouseDown", x, y);
            Check(card.Capture && (x != 210 || state("scrubbing") != null), "capture " + x);
            foreground("FixtureGame");
            hit(true, "automatic");
            Check(!card.Capture && !(bool)state("dragging") && (int)state("pressed") == -1 &&
                (int)state("hover") == -1 && state("scrubbing") == null && (int)state("timeX") == -1, "cancel gesture");
            foreground("browser");
            mouse("OnMouseUp", x, y);
            hit(false, "restore");
        }
        Check(seeks == 0, "no stale seek");
        mouse("OnMouseDown", 210, 71);
        mouse("OnMouseUp", 210, 71);
        Application.DoEvents();
        Check(seeks == 1, "seek restored");
        middle();
        mouse("OnMouseDown", 120, 38);
        Check(card.Capture && (bool)state("dragging"), "drag restored");
        mouse("OnMouseUp", 120, 38);
        overlay.ToggleGameMode();
        foreground("FixtureGame");
        foreground("browser");
        card.Hide();
        typeof(Control).GetMethod("RecreateHandle", Flags).Invoke(card, null);
        card.Show();
        hit(true, "manual survives auto exit and recreate");
        overlay.ToggleGameMode();
        hit(false, "exit manual");
        middle();
        mouse("OnMouseDown", 330, 38);
        mouse("OnMouseMove", 360, 20);
        mouse("OnMouseUp", 360, 20);
        Check(card.Location != start && (Point)state("preferred") == card.Location && !card.Capture, "commit drag over controls");
        middle();
        savedPosition = card.Location;
        Check(!(bool)state("adjusting"), "middle exits adjustment");
        int commands = 0;
        source.TestTransport = command => { commands++; return System.Threading.Tasks.Task.FromResult(true); };
        mouse("OnMouseDown", 330, 38);
        mouse("OnMouseUp", 330, 38);
        Check(commands == 1, "playback restored after adjustment");
        card.SetShown(false, true);
        middle();
        Check(!(bool)state("adjusting") && !card.Capture, "fade blocks middle");
    }

    static Control Find(Control parent, string title)
    {
        foreach (Control child in parent.Controls)
        {
            var row = child as SettingsWindow.Row;
            if (row != null && row.Title == title) return row.Control;
            var match = Find(child, title);
            if (match != null) return match;
        }
        return null;
    }
}
