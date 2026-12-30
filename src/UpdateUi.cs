using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class DesktopUpdates : IDisposable
{
    private readonly NotifyIcon tray;
    private readonly TrayMenu menu;
    private readonly Action exit;
    private readonly Func<OverlayRelease> findRelease;
    private readonly Action<OverlayRelease, Action<int>> install;
    private readonly Action<string, string> notify;
    private readonly Func<bool> isFullscreen;
    private readonly string trayText;
    internal const int PollInterval = 60 * 60 * 1000;
    private readonly Timer poll = new Timer { Interval = PollInterval };
    private readonly Timer quiet = new Timer { Interval = 30000 };
    private readonly ToolStripMenuItem auto = new ToolStripMenuItem("自動檢查更新");
    private readonly ToolStripMenuItem startup = new ToolStripMenuItem("開機自動啟動");
    private OverlayRelease pending;
    private UpdateDialog dialog, checkDialog;
    private bool disposed, applying, checking;
    internal bool IsApplying { get { return applying; } }

    internal DesktopUpdates(NotifyIcon tray, TrayMenu menu, Action exit, Func<OverlayRelease> findRelease = null,
        Action<OverlayRelease, Action<int>> install = null, Action<string, string> notify = null,
        Func<bool> isFullscreen = null)
    {
        this.tray = tray;
        this.menu = menu;
        tray.ContextMenuStrip = menu;
        this.exit = exit;
        trayText = tray.Text;
        this.isFullscreen = isFullscreen ?? (Func<bool>)ForegroundIsFullscreen;
        this.findRelease = findRelease ?? (Func<OverlayRelease>)OverlayRelease.Check;
        this.install = install ?? (Action<OverlayRelease, Action<int>>)UpdateWorker.Begin;
        this.notify = notify ?? ((title, message) => tray.ShowBalloonTip(5000, title, message, ToolTipIcon.None));
        auto.Checked = Equals(Read("AutoUpdate", 1), 1);
        auto.Click += delegate { SetAuto(!auto.Checked); };
        menu.UpdateAction.Click += async delegate
        {
            if (applying || pending != null) ShowNotification(null, EventArgs.Empty);
            else await Check(true);
        };
        startup.Click += delegate { ToggleStartup(); };
        tray.BalloonTipClicked += ShowNotification;
        menu.SettingsOpening += RefreshStartup;
        menu.General.Add(auto);
        menu.General.Add(startup);
        menu.SettingsModel.DropDownItems.Add("關於", null, delegate { ShowAbout(); });
        poll.Tick += async delegate { await Check(false); };
        quiet.Tick += delegate { NotifyWhenQuiet(); };
    }

    // Shown once by the new version after a verified one-click update.
    internal void AnnounceUpdate()
    {
        Notice("更新完成", "已更新到 v" + OverlayRelease.DisplayVersion + "，字幕位置、設定和匯入的歌詞都保留著。");
    }

    internal async void Start(bool rolledBack)
    {
        if (rolledBack) Notice("更新未完成", "已重新啟動原本的版本。" + Read("LastUpdateFailure", ""));
        if (!auto.Checked) return;
        poll.Start();
        if (!rolledBack) await Check(false);
    }

    private void RefreshStartup()
    {
        try { startup.Checked = UpdateWorker.StartupEnabled(); }
        catch (Exception ex) { ReportError(ex); }
    }

    private void ToggleStartup()
    {
        try
        {
            UpdateWorker.SetStartup(!UpdateWorker.StartupEnabled());
            startup.Checked = UpdateWorker.StartupEnabled();
        }
        catch (Exception ex) { ReportError(ex); }
    }

    private void SetAuto(bool enabled)
    {
        try
        {
            Write("AutoUpdate", enabled ? 1 : 0);
            auto.Checked = enabled;
            poll.Enabled = enabled;
            if (!enabled) SetPending(null);
        }
        catch (Exception ex) { ReportError(ex); }
    }

    internal async Task Check(bool manual)
    {
        if (applying || disposed) return;
        if (dialog != null && !dialog.IsDisposed)
        {
            if (manual) dialog.Activate();
            return;
        }
        if (manual)
        {
            if (checkDialog == null || checkDialog.IsDisposed)
            {
                checkDialog = new UpdateDialog(null, true);
                checkDialog.UpdateRequested += async delegate { await Check(true); };
            }
            checkDialog.ShowChecking();
            if (!checkDialog.Visible) checkDialog.Show();
            checkDialog.Activate();
        }

        if (checking) return;
        checking = true;
        try
        {
            OverlayRelease release = await Task.Run(findRelease);
            if (disposed) return;
            if (HasManualCheck)
            {
                if (release == null)
                {
                    SetPending(null);
                    checkDialog.ShowCheckResult(OverlayRelease.IsPreview ? "目前沒有可升級的正式版本。" : "目前已是最新正式版本。");
                }
                else
                {
                    ShowDialog(release);
                    checkDialog.Close();
                }
            }
            else if (!manual && release != null && auto.Checked && !Suppressed(release.Tag))
            {
                SetPending(release);
                NotifyWhenQuiet();
            }
            else if (release == null) SetPending(null);
        }
        catch (Exception ex)
        {
            if (!disposed && HasManualCheck) checkDialog.ShowCheckResult(Explain(ex), true);
        }
        finally { checking = false; }
    }

    private bool HasManualCheck
    {
        get { return checkDialog != null && !checkDialog.IsDisposed && checkDialog.WaitingForCheck; }
    }

    private static bool Suppressed(string tag)
    {
        if (Equals(Read("SkippedUpdate", ""), tag)) return true;
        long until;
        return Equals(Read("SnoozedUpdate", ""), tag) &&
            long.TryParse(Read("SnoozeUntil", "") as string, out until) && DateTime.UtcNow.Ticks < until;
    }

    private void SetPending(OverlayRelease release)
    {
        pending = release;
        menu.UpdateAction.Text = release == null ? "檢查更新" : "立即更新  " + release.Tag;
        menu.UpdateAction.Name = release == null ? "" : "Highlight";
        menu.UpdateAction.ToolTipText = release == null ? "" : "查看 " + release.Tag + " 的更新內容";
        tray.Text = release == null ? trayText : trayText + " · 有新版本 " + release.Tag;
        if (release == null) quiet.Stop();
    }

    private void NotifyWhenQuiet()
    {
        if (pending == null || disposed) { quiet.Stop(); return; }
        if (isFullscreen()) { quiet.Start(); return; }
        quiet.Stop();
        Notice("歌詞浮窗 · " + pending.Tag, "有新版本可下載。點這裡查看更新內容。");
    }

    private void ShowNotification(object sender, EventArgs args)
    {
        if (disposed) return;
        if (applying)
        {
            if (!dialog.Visible) dialog.Show();
            dialog.Activate();
        }
        else if (pending != null) ShowDialog(pending);
    }

    private void ShowAbout()
    {
        using (var about = new UpdateDialog(null)) about.ShowDialog();
    }

    private void ShowDialog(OverlayRelease release)
    {
        SetPending(release);
        quiet.Stop();
        if (dialog != null && !dialog.IsDisposed) { dialog.Activate(); return; }
        var window = new UpdateDialog(release);
        dialog = window;
        window.UpdateRequested += async delegate
        {
            if (applying) return;
            applying = true;
            menu.Quit.Enabled = auto.Enabled = false;
            window.SetBusy();
            window.Hide();
            menu.UpdateAction.Text = "正在確認最新版本…";
            menu.UpdateAction.ToolTipText = "查看更新進度";
            try
            {
                var latest = await Task.Run(findRelease);
                if (disposed) return;
                if (latest == null || latest.Version < release.Version)
                    throw new IOException("無法確認原先的更新版本，請稍後重新檢查。");
                if (latest.Version > release.Version)
                {
                    applying = false;
                    menu.Quit.Enabled = auto.Enabled = true;
                    window.Finish();
                    ShowDialog(latest);
                    return;
                }
                Notice("Spotify 歌詞浮窗 更新", "正在下載版本 " + release.Version +
                    "。準備完成後，歌詞浮窗將自動重新啟動。");
                window.SetProgress(0);
                menu.UpdateAction.Text = UpdateDialog.ProgressText(0);
                var progress = new Progress<int>(delegate(int percent)
                {
                    if (!applying || disposed) return;
                    window.SetProgress(percent);
                    menu.UpdateAction.Text = UpdateDialog.ProgressText(percent);
                });
                await Task.Run(delegate { install(latest, ((IProgress<int>)progress).Report); });
                if (disposed) return;
                // The worker now waits for our exit. Notification failure must not strand it.
                try
                {
                    window.SetProgress(UpdateWorker.Restarting);
                    menu.UpdateAction.Text = UpdateDialog.ProgressText(UpdateWorker.Restarting);
                    Notice("Spotify 歌詞浮窗 更新", "正在安裝 " + latest.Tag + "，即將重新啟動。若 Windows 要求確認，請核對檔名後按「執行」。");
                }
                catch (Win32Exception) { }
                catch (InvalidOperationException) { }
                applying = false;
                window.Finish();
                exit();
            }
            catch (Exception ex)
            {
                applying = false;
                if (disposed) return;
                menu.Quit.Enabled = auto.Enabled = true;
                SetPending(release);
                window.ShowFailure(Explain(ex));
                if (!window.Visible) window.Show();
                window.Activate();
            }
        };
        window.Deferred += delegate(bool skip)
        {
            try
            {
                if (skip) Write("SkippedUpdate", release.Tag);
                else
                {
                    Write("SnoozedUpdate", release.Tag);
                    Write("SnoozeUntil", DateTime.UtcNow.AddHours(6).Ticks.ToString());
                }
                if (!skip && auto.Checked)
                {
                    poll.Stop();
                    poll.Start();
                }
                SetPending(null);
                window.Close();
            }
            catch (Exception ex) { window.ShowFailure(Explain(ex)); }
        };
        window.Show();
    }

    private void ReportError(Exception error)
    {
        Notice("Spotify 歌詞浮窗", Explain(error));
    }

    private static string Explain(Exception error)
    {
        var network = error as WebException;
        if (network != null)
        {
            var response = network as RequestStatusException;
            if (response != null)
            {
                int status = (int)response.StatusCode;
                if (status == 429) return "GitHub 暫時限制更新請求，請稍後再試（HTTP 429）。";
                return "GitHub 更新查詢失敗（HTTP " + status + "）。";
            }

            var nativeError = network.InnerException as Win32Exception;
            string details = nativeError == null ? "" : "（Windows HTTP " + nativeError.NativeErrorCode + "）";
            switch (network.Status)
            {
                case WebExceptionStatus.SecureChannelFailure:
                    return "無法與 GitHub 建立 TLS 安全連線。" + details;
                case WebExceptionStatus.TrustFailure:
                    return "Windows 無法驗證 GitHub 的連線憑證。" + details;
                case WebExceptionStatus.NameResolutionFailure:
                    return "無法解析 GitHub 的網址。" + details;
                case WebExceptionStatus.ProxyNameResolutionFailure:
                    return "無法解析 Windows 網路代理伺服器的網址。" + details;
                case WebExceptionStatus.Timeout:
                    return "連線到 GitHub 逾時，請稍後再試。" + details;
            }
            return "目前無法連線到 GitHub，請檢查網路後再試。" + details;
        }
        var windows = error as Win32Exception;
        if (windows != null && (windows.NativeErrorCode == 1223 || windows.NativeErrorCode == 1260))
            return "Windows 已取消或封鎖更新程式的啟動。請查看 Windows 的安全通知。";
        if (error is UnauthorizedAccessException)
            return "程式資料夾無法寫入。請將程式移至自己的資料夾後再試。";
        if (error is InvalidDataException || error is IOException || error is TimeoutException)
            return error.Message;
        return "更新操作未完成，請稍後再試。";
    }

    private void Notice(string title, string message)
    {
        notify(title, message);
    }

    private static object Read(string name, object fallback)
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(UpdateWorker.SettingsKey))
                return key == null ? fallback : key.GetValue(name, fallback);
        }
        catch (IOException) { return fallback; }
        catch (UnauthorizedAccessException) { return fallback; }
        catch (System.Security.SecurityException) { return fallback; }
    }

    private static void Write(string name, object value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(UpdateWorker.SettingsKey)) key.SetValue(name, value);
    }

    internal static bool ForegroundIsFullscreen()
    {
        return WindowIsFullscreen(GetForegroundWindow());
    }

    internal static bool WindowIsFullscreen(IntPtr window)
    {
        if (window == IntPtr.Zero || window == GetShellWindow() || window == GetDesktopWindow()) return false;
        const int style = -16, caption = 0x00c00000;
        if (IsZoomed(window) && (GetWindowLong(window, style) & caption) == caption) return false;

        Native.Rect rect;
        const int visibleBounds = 9;
        if (DwmGetWindowAttribute(window, visibleBounds, out rect, Marshal.SizeOf(typeof(Native.Rect))) != 0 &&
            !GetWindowRect(window, out rect)) return false;
        Rectangle bounds = Screen.FromHandle(window).Bounds;
        return rect.Left <= bounds.Left && rect.Top <= bounds.Top && rect.Right >= bounds.Right && rect.Bottom >= bounds.Bottom;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Native.Rect value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Native.Rect rect);

    public void Dispose()
    {
        disposed = true;
        poll.Dispose();
        quiet.Dispose();
        tray.BalloonTipClicked -= ShowNotification;
        if (dialog != null) dialog.Dispose();
        if (checkDialog != null) checkDialog.Dispose();
    }
}

internal sealed class UpdateDialog : Form
{
    private static readonly Color Surface = Color.FromArgb(25, 25, 25);
    private static readonly Color Card = Color.FromArgb(37, 37, 37);
    private static readonly Color Muted = Color.FromArgb(183, 183, 183);
    private static Color Accent { get { return UiTheme.Accent; } }
    private readonly Label status;
    private readonly ProgressBar progress;
    private readonly Button apply, later, skip;
    private bool busy;
    internal bool WaitingForCheck { get; private set; }
    internal event Action UpdateRequested;
    internal event Action<bool> Deferred;

    internal UpdateDialog(OverlayRelease release, bool checkOnly = false)
    {
        string current = "v" + OverlayRelease.DisplayVersion;
        Text = checkOnly ? "檢查更新" : release == null ? "關於 Spotify 歌詞浮窗" : "Spotify 歌詞浮窗 · 軟體更新";
        Font = new Font("Microsoft JhengHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Surface;
        ForeColor = Color.White;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(520, release == null ? 202 : 434);
        Padding = new Padding(22);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        Controls.Add(grid);
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.Controls.Add(Heading(checkOnly || release == null ? "Spotify 歌詞浮窗" : "有新版本可以更新",
            Color.White, 19), 0, 0);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        grid.Controls.Add(Heading(release == null ? "目前版本  " + current :
            "目前  " + current + "    →    最新  " + release.Tag, Accent, 12), 0, 1);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        if (checkOnly)
        {
            status = Heading("", Muted, 10);
            grid.Controls.Add(status, 0, 2);
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };
            grid.Controls.Add(progress, 0, 3);
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));

            var close = MakeButton("關閉", false, 100);
            close.Anchor = AnchorStyles.Right;
            close.Click += delegate { Close(); };
            apply = MakeButton("重新檢查", true, 120);
            apply.Name = "RetryCheck";
            apply.Visible = false;
            apply.Click += delegate { if (UpdateRequested != null) UpdateRequested(); };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            buttons.Controls.AddRange(new Control[] { close, apply });
            grid.Controls.Add(buttons, 0, 4);
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            CancelButton = close;
            return;
        }
        if (release == null)
        {
            var button = MakeButton("查看 GitHub 發布", true, 156);
            button.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo(OverlayRelease.ReleasePage) { UseShellExecute = true }); }
                catch (Win32Exception) { button.Text = "無法開啟瀏覽器"; }
            };
            grid.Controls.Add(button, 0, 2);
            return;
        }

        grid.Controls.Add(Heading("本次更新內容", Muted, 10), 0, 2);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var notes = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(release.Notes) ? "這個版本沒有附上更新說明。" :
                release.Notes.Replace("\r\n", "\n").Replace("\n", "\r\n"),
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle, BackColor = Card, ForeColor = Color.White, TabStop = false
        };
        grid.Controls.Add(notes, 0, 3);
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        status = Heading("更新後會保留字幕位置、字級及個人設定。", Muted, 10);
        grid.Controls.Add(status, 0, 4);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        progress = new ProgressBar { Dock = DockStyle.Fill, Visible = false };
        grid.Controls.Add(progress, 0, 5);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        apply = MakeButton("立即更新", true, 144);
        apply.Name = "InstallUpdate";
        later = MakeButton("稍後提醒", false, 132);
        skip = MakeButton("略過此版本", false, 132);
        actions.Controls.AddRange(new Control[] { apply, later, skip });
        grid.Controls.Add(actions, 0, 6);
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        apply.Click += delegate { if (UpdateRequested != null) UpdateRequested(); };
        later.Click += delegate { if (Deferred != null) Deferred(false); };
        skip.Click += delegate { if (Deferred != null) Deferred(true); };
        ActiveControl = later;
    }

    internal void ShowChecking()
    {
        WaitingForCheck = true;
        apply.Visible = false;
        progress.Visible = true;
        status.Text = "正在檢查更新…";
    }

    internal void ShowCheckResult(string message, bool retry = false)
    {
        apply.Visible = retry;
        WaitingForCheck = false;
        progress.Visible = false;
        status.Text = message;
    }

    internal void SetBusy()
    {
        busy = true;
        apply.Enabled = later.Enabled = skip.Enabled = false;
        progress.Value = 0;
        progress.Visible = true;
        status.Text = "正在確認最新版本…";
    }

    internal static string ProgressText(int stage)
    {
        if (stage == UpdateWorker.Restarting) return "即將重新啟動…";
        if (stage == UpdateWorker.Installing) return "正在準備安裝…";
        return stage == 100 ? "正在驗證更新…" : "下載中  " + stage + "%";
    }

    internal void SetProgress(int percent)
    {
        if (!busy || IsDisposed) return;
        progress.Value = Math.Min(percent, 100);
        status.Text = ProgressText(percent);
    }

    internal void ShowFailure(string message)
    {
        busy = false;
        progress.Visible = false;
        status.Text = message;
        apply.Text = "重新嘗試";
        apply.Enabled = later.Enabled = skip.Enabled = true;
    }

    internal void Finish()
    {
        busy = false;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    private static Label Heading(string text, Color color, float size)
    {
        return new Label
        {
            Text = text, ForeColor = color, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft JhengHei UI", size, size >= 12 ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static Button MakeButton(string text, bool primary, int width)
    {
        var button = new Button
        {
            Text = text, Width = width, Height = 38, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Card, ForeColor = primary ? UiTheme.Contrast : Color.White,
            UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
}
