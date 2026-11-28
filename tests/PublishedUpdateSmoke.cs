using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static class PublishedUpdateSmoke
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args[0] == "--update-worker") return UpdateWorker.Run(args, StartBuildOutput);
            if (args[0] == "--update-failed") return 10;
            if (args[0] == "--probe-old") return ProbeOld(args[1], args[2], args[3]);
            return RunClient(args[0], args[1]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int ProbeOld(string path, string expected, string stage)
    {
        var assembly = Assembly.LoadFile(Path.GetFullPath(path));
        Type releaseType = assembly.GetType("OverlayRelease", true);
        Version old = assembly.GetName().Version;
        try
        {
            var release = releaseType.GetMethod("Check", BindingFlags.Static | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null).Invoke(null, null);
            if (release == null) throw new InvalidOperationException("The old updater returned no new release.");
            string tag = (string)releaseType.GetField("Tag", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(release);
            if (tag != expected) throw new InvalidDataException("Unexpected release " + tag);
            string digest = (string)releaseType.GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(release, new object[] { stage, null });
            Console.WriteLine("PASS published " + old + " discovered, downloaded and validated " + tag + " SHA-256 " + digest);
            return 0;
        }
        catch (Exception error)
        {
            var invocation = error as TargetInvocationException;
            Exception failure = invocation != null ? invocation.InnerException : error;
            Console.WriteLine("BLOCKED published " + old + " using " + ServicePointManager.SecurityProtocol + ": " +
                failure.GetType().Name + " " + failure.Message);
            return 2;
        }
    }

    private static int RunClient(string tag, string report)
    {
        int result = 3;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var main = new Form { Text = "Spotify update verification", Width = 400, Height = 200 })
        using (var menu = new ContextMenuStrip())
        using (var tray = new NotifyIcon { ContextMenuStrip = menu, Icon = System.Drawing.SystemIcons.Application, Visible = true })
        using (var timeout = new System.Windows.Forms.Timer { Interval = 100000 })
        {
            menu.Items.Add("結束");
            using (var updates = new DesktopUpdates(tray, () => { result = 0; main.Close(); },
                install: (release, progress) => UpdateWorker.Begin(release.Version,
                    dir => release.Prepare(dir, progress), StartBuildOutput),
                notify: (title, message) =>
                {
                    if (title.Contains(tag)) File.AppendAllText(report, "PASS automatic check requested the notification for " + tag + Environment.NewLine);
                    tray.ShowBalloonTip(5000, title, message, ToolTipIcon.None);
                }))
            {
                tray.BalloonTipShown += delegate { File.AppendAllText(report, "PASS Windows displayed the update notification" + Environment.NewLine); };
                timeout.Tick += delegate { File.AppendAllText(report, "FAIL timed out during the update" + Environment.NewLine); main.Close(); };
                main.Shown += async delegate
                {
                    try
                    {
                        menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "開機自動啟動").PerformClick();
                        if (!UpdateWorker.StartupEnabled()) throw new InvalidOperationException("Could not enable startup");
                        main.Activate();
                        updates.Start(false);
                        var wait = Stopwatch.StartNew();
                        while (!File.Exists(report) && wait.Elapsed < TimeSpan.FromSeconds(40))
                            await System.Threading.Tasks.Task.Delay(100);
                        string notice = File.Exists(report) ? File.ReadAllText(report) : "";
                        if (!notice.Contains("automatic check requested"))
                            throw new InvalidOperationException("No automatic update notification was requested");
                        await System.Threading.Tasks.Task.Delay(1500);

                        await updates.Check(true);
                        var dialog = Application.OpenForms.OfType<UpdateDialog>().Single();
                        if (!dialog.Visible || !Controls(dialog).Any(c => c.Text.Contains(tag)))
                            throw new InvalidOperationException("The manual check did not show the published version");
                        File.AppendAllText(report, "PASS manual check opened the real update dialog" + Environment.NewLine);
                        Controls(dialog).OfType<Button>().Single(button => button.Text == "立即更新").PerformClick();
                    }
                    catch (Exception error)
                    {
                        File.AppendAllText(report, "FAIL " + error + Environment.NewLine);
                        main.Close();
                    }
                };
                timeout.Start();
                Application.Run(main);
            }
        }
        return result;
    }

    private static System.Collections.Generic.IEnumerable<Control> Controls(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (Control nested in Controls(child)) yield return nested;
        }
    }

    private static Process StartBuildOutput(string path, string args)
    {
        return Process.Start(new ProcessStartInfo(path, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)
        });
    }
}
