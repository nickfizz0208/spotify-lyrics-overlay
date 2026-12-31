#if !ISOLATED_TESTS
#error Requires isolated settings
#endif
using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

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
        refresh(); refresh();
        Check(!view.Visible && !view.Capture && changes == 1 &&
            typeof(PlayingCard).GetField("scrubbing", Flags).GetValue(view) == null, "pause clears capture without flashing");
        song.Playing = true;
        refresh();
        Check(view.Visible && card() == view && bounds == view.Bounds, "resume in place");
        toggle("小卡跟隨遊戲模式").Flip();
        overlay.ToggleGameMode();
        overlay.ToggleOverlay();
        refresh(); refresh();
        Check(!overlay.Visible && !view.Visible && changes == 3, "manual hide stays hidden");
        overlay.ToggleOverlay();
        Check(view.Visible && (GetWindowLong(view.Handle, -20) & 32) != 0, "show restores click-through");
        overlay.ToggleGameMode();
        Check((GetWindowLong(view.Handle, -20) & 32) == 0, "exit game restores input");
        current.SetValue(source, null);
        retry.SetValue(source, DateTimeOffset.UtcNow.AddMilliseconds(-1));
        refresh();
        Check(!view.Visible, "session ended after skip window expired");
        link.Flip();
        Check(view.Visible, "independent mode");
        toggle("目前播放小卡").Flip();
        current.SetValue(source, song);
        refresh();
        Check(!overlay.CardEnabled && card() == null, "disabled stays off");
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
            var desk = CreateDesktop("Card" + TestIdentity.Id, IntPtr.Zero, IntPtr.Zero, 0, 0x1ff, IntPtr.Zero);
            if (desk == IntPtr.Zero || !SetThreadDesktop(desk)) throw new Exception("isolated desktop");
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            SyncedLyrics.StoreRoot = System.IO.Path.Combine("dist", TestIdentity.Id);
            var source = new SyncedLyrics((song, ct) => null, key => null);
            source.StopReading();
            if (mode == "cover") { Covers(source); return 0; }
            using (var overlay = new Overlay(IntPtr.Zero, new string[0], source))
            using (var under = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual })
            {
                overlay.MenuView.Settings.PerformClick();
                var settings = overlay.OpenSettings();
                settings.ShowCategory(3);
                Application.DoEvents();
                Func<string, SettingsWindow.ToggleSwitch> toggle = title => Find(settings.Content, title);
                if (mode == "visibility") Visibility(overlay, source, toggle);
                else GameInput(overlay, source, toggle, under);
                settings.Close();
            }
            using (var reopened = new Overlay(IntPtr.Zero, new string[0], source))
                Check(reopened.CardFollowsGame && !reopened.CardFollowsLyrics, "preference survived reopen");
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
        finally { Registry.CurrentUser.DeleteSubKeyTree(UpdateWorker.SettingsKey, false); }
    }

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
        follow.Flip();
        hit(true, "linked manual");
        follow.Flip();
        hit(false, "unlink while playing");
        overlay.ToggleGameMode();
        follow.Flip();
        hit(false, "desktop");
        overlay.Shortcuts.AutoGameMode = true;
        Action<string> foreground = name => typeof(Overlay).GetMethod("UpdateGameInput", Flags).Invoke(overlay, new object[]{ name, false });
        foreach (int x in new[]{ 120, 294, 330, 366, 406, 210 })
        {
            int y = x == 210 ? 71 : 38;
            mouse("OnMouseMove", x, y);
            mouse("OnMouseDown", x, y);
            Check(card.Capture && (x != 210 || state("scrubbing") != null), "capture " + x);
            foreground("NBA2K27");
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
        mouse("OnMouseDown", 120, 38);
        Check(card.Capture && (bool)state("dragging"), "drag restored");
        mouse("OnMouseUp", 120, 38);
        overlay.ToggleGameMode();
        foreground("NBA2K27");
        foreground("browser");
        card.Hide();
        typeof(Control).GetMethod("RecreateHandle", Flags).Invoke(card, null);
        card.Show();
        hit(true, "manual survives auto exit and recreate");
        overlay.ToggleGameMode();
        hit(false, "exit manual");
    }

    static SettingsWindow.ToggleSwitch Find(Control parent, string title)
    {
        foreach (Control child in parent.Controls)
        {
            var row = child as SettingsWindow.Row;
            if (row != null && row.Title == title) return (SettingsWindow.ToggleSwitch)row.Control;
            var match = Find(child, title);
            if (match != null) return match;
        }
        return null;
    }
}
