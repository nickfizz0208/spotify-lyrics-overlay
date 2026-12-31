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

    static int Main()
    {
        int result = 1;
        var worker = new System.Threading.Thread(() => { result = Run(); });
        worker.Start();
        worker.Join();
        return result;
    }

    static int Run()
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
            using (var overlay = new Overlay(IntPtr.Zero, new string[0], source))
            using (var under = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual })
            {
                overlay.MenuView.Settings.PerformClick();
                var settings = overlay.OpenSettings();
                settings.ShowCategory(3);
                Application.DoEvents();
                Func<string, SettingsWindow.ToggleSwitch> toggle = title => Find(settings.Content, title);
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
                settings.Close();
            }
            using (var reopened = new Overlay(IntPtr.Zero, new string[0], source))
                Check(reopened.CardFollowsGame, "preference survived reopen");
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
        finally { Registry.CurrentUser.DeleteSubKeyTree(UpdateWorker.SettingsKey, false); }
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
