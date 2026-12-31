using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class ForegroundGameTests
{
    private static bool hooked;
    private static ShortcutMap Create()
    {
        return new ShortcutMap((id, key) => true, id => {}, on => { hooked = on; return true; });
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    private static bool Editable(ShortcutMap map)
    {
        return hooked && map.CanPress(new Point(5, 5), new Rectangle(0, 0, 10, 10), () => false);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 1)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(args[0]))
            {
                var restored = Create();
                restored.Load(key);
                restored.Start();
                Check(restored.AutoGameMode && !restored.GameMode && Editable(restored) &&
                    restored[ShortcutMap.Game] == 0x377, "fresh process after shortcut save");
            }
            return;
        }
        string path = @"Software\OverlayGameTest-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var root = Registry.CurrentUser.CreateSubKey(path))
            {
                var map = Create();
                map.Load(root);
                map.Start();
                map.UpdateForeground("NBA2K27", true);
                Check(Editable(map), "opt-in default");
                map.SetDetection(false, true);
                foreach (var style in new[] { FormBorderStyle.Sizable, FormBorderStyle.None })
                using (var form = new Form { FormBorderStyle = style, Size = new Size(480, 300) })
                {
                    int pid = 0;
                    string name;
                    Check(Overlay.ReadGameWindow(form.Handle, ref pid, out name) && name == "NBA2K27",
                        "Win32 owner " + style);
                    map.UpdateForeground(name, name != null);
                    Check(!hooked && map.GameMode, "mouse released " + style);
                    Overlay.ReadGameWindow(IntPtr.Zero, ref pid, out name);
                    map.UpdateForeground(name, name != null);
                    Check(Editable(map), "lost foreground " + style);
                }
                map.UpdateForeground("nba2k27", true);
                Check(!hooked && map.MouseKey == 0 && map.GameMode, "windowed NBA2K27");
                map.UpdateForeground("chrome", false);
                Check(Editable(map), "Alt-Tab to browser");
                map.UpdateForeground("OtherGame", true);
                Check(!hooked && map.GameMode, "configured game independent of borders");
                map.UpdateForeground("vlc", false);
                Check(Editable(map), "video player");
                map.SetGameMode(true);
                map.UpdateForeground("NBA2K27", true);
                map.UpdateForeground(null, false);
                Check(map.ManualGameMode && !hooked, "manual on survives exit");
                map.UpdateForeground("NBA2K27", true);
                map.SetGameMode(false);
                Check(!hooked && map.GameMode, "manual off during game");
                Check(map.Change(ShortcutMap.Game, 0x377) == null, "change shortcut during game");
                map.Save(root);
                map.Stop();
                var start = new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, path)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using (var child = System.Diagnostics.Process.Start(start))
                {
                    Console.Write(child.StandardOutput.ReadToEnd());
                    child.WaitForExit();
                    Check(child.ExitCode == 0, "restart");
                }
                map = Create();
                map.Load(root);
                map.Start();
                Check(map.AutoGameMode && !map.GameMode && Editable(map) &&
                    map[ShortcutMap.Game] == 0x377, "reload without sticky game state");
                map.SetLocked(true);
                map.UpdateForeground("NBA2K27", true);
                map.UpdateForeground(null, false);
                Check(map.Locked && !hooked, "lock survives exit");
                map.SetLocked(false);
                map.UpdateForeground("NBA2K27", true);
                map.SetDetection(false, false);
                map.UpdateForeground(null, false);
                Check(Editable(map), "disable while active");
                map.Stop();
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }
}
