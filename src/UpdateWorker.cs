using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

internal static class UpdateWorker
{
    internal const string ExeName = "SpotifyLyricsOverlay.exe";
    internal const string NewName = "candidate.exe";
#if ISOLATED_TESTS
    internal const string SettingsKey = @"Software\SpotifyLyricsOverlay.Tests\" + TestIdentity.Id;
    internal const string RunKey = SettingsKey + @"\Run";
    internal const string InstanceMutex = @"Local\SpotifyLyricsOverlay.Tests.Instance." + TestIdentity.Id;
    private const string UpdateMutex = @"Local\SpotifyLyricsOverlay.Tests.Update." + TestIdentity.Id;
#else
    internal const string SettingsKey = @"Software\SpotifyLyricsOverlay";
    internal const string InstanceMutex = @"Local\SpotifyLyricsOverlay.Instance";
    private const string UpdateMutex = @"Local\SpotifyLyricsOverlay.Update";
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
#endif
    private const string Prefix = ".SpotifyLyricsOverlay-update-";
    private const string HelperName = "updater.exe";
    private const string BackupName = "previous.exe";
    private const string Complete = "complete";
    private const string Failure = "failure.txt";
    internal const string RunValue = "SpotifyLyricsOverlay";

    internal static string Executable
    {
        get { return typeof(UpdateWorker).Assembly.Location; }
    }

    internal static string StartupCommand(string executable)
    {
        return Quote(executable) + " --startup";
    }

    internal static bool StartupEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && string.Equals(key.GetValue(RunValue) as string, StartupCommand(Executable),
                StringComparison.OrdinalIgnoreCase);
    }

    // The executable named by the startup entry, or null when there is none.
    internal static string StartupTarget(string command)
    {
        if (string.IsNullOrEmpty(command) || command[0] != '"') return null;
        int end = command.IndexOf('"', 1);
        return end > 1 ? command.Substring(1, end - 1) : null;
    }

    // After the EXE was moved or its folder deleted, the entry points nowhere.
    // Move it to the running copy so startup keeps working; never touch an entry
    // that names another copy which still exists.
    internal static bool RepairStartup(string executable, Func<string, bool> exists)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            string target = key == null ? null : StartupTarget(key.GetValue(RunValue) as string);
            if (target == null || exists(target) ||
                string.Equals(target, executable, StringComparison.OrdinalIgnoreCase)) return false;
        }
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            key.SetValue(RunValue, StartupCommand(executable), RegistryValueKind.String);
        return true;
    }

    internal static void SetStartup(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (enabled) key.SetValue(RunValue, StartupCommand(Executable), RegistryValueKind.String);
            else key.DeleteValue(RunValue, false);
        }
    }

    private static string Quote(string path)
    {
        if (!Path.IsPathRooted(path) || path.IndexOf('"') >= 0) throw new InvalidDataException("程式路徑無效。");
        return "\"" + path + "\"";
    }

    private static string EventName(string phase, string id)
    {
        return @"Local\SpotifyLyricsOverlay." + phase + "." + id;
    }

    internal static bool TryEnter(Mutex mutex, int milliseconds = 0)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static bool AllowsStart(string[] args)
    {
        using (var gate = new Mutex(false, UpdateMutex))
        {
            if (TryEnter(gate))
            {
                gate.ReleaseMutex();
                return true;
            }
            return IsChild(args);
        }
    }

    internal static bool IsChild(string[] args)
    {
        if (args.Length != 2 || !ValidId(args[1]) || !Directory.Exists(StageFor(Executable, args[1])))
            return false;
        if (args[0] == "--update-failed") return true;
        if (args[0] != "--update-ready") return false;
        EventWaitHandle ready;
        if (!EventWaitHandle.TryOpenExisting(EventName("healthy", args[1]), out ready)) return false;
        using (ready) return true;
    }

    private static bool ValidId(string id)
    {
        Guid parsed;
        return Guid.TryParseExact(id, "N", out parsed) && parsed.ToString("N") == id;
    }

    private static string StageFor(string target, string id)
    {
        return Path.Combine(Path.GetDirectoryName(target), Prefix + id);
    }

    // The updater marks the candidate as downloaded so Windows treats it as such
    // while it is checked. Once this verified copy is running as the update child,
    // drop the mark: an unsigned EXE with it shows "開啟檔案 - 安全性警告" on every
    // later launch from Explorer or at sign-in. Decided with the user on 2026-12-25.
    internal static bool ClearDownloadMark(string[] args)
    {
        if (!IsChild(args) || args[0] != "--update-ready") return false;
        return DeleteFile(Executable + ":Zone.Identifier");
    }

    internal static void SignalReady(string[] args)
    {
        if (!IsChild(args) || args[0] != "--update-ready") return;
        EventWaitHandle ready;
        if (EventWaitHandle.TryOpenExisting(EventName("healthy", args[1]), out ready))
            using (ready) ready.Set();
    }

    internal static void ScheduleCleanup()
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                using (var gate = new Mutex(false, UpdateMutex))
                {
                    bool entered;
                    try { entered = gate.WaitOne(TimeSpan.FromSeconds(160)); }
                    catch (AbandonedMutexException) { entered = true; }
                    if (!entered) return;
                    gate.ReleaseMutex();
                }
                string root = Path.GetDirectoryName(Executable);
                foreach (string stage in Directory.GetDirectories(root, Prefix + "*"))
                {
                    if (!File.Exists(Path.Combine(stage, Complete)) ||
                        !ValidId(Path.GetFileName(stage).Substring(Prefix.Length))) continue;
                    for (int attempt = 0; attempt < 10 && !TryDeleteStage(stage); attempt++)
                        Thread.Sleep(500);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        });
    }

    private static bool TryDeleteStage(string stage)
    {
        try
        {
            if (!Directory.Exists(stage)) return true;
            if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0) return true;
            foreach (string name in new[] { HelperName, NewName, "release.zip", BackupName, Failure, Complete })
                File.Delete(Path.Combine(stage, name));
            Directory.Delete(stage, false);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Values 0..100 describe transfer progress. Installation starts after validation.
    internal const int Installing = 101;
    internal const int Restarting = 102;

    internal static void Begin(OverlayRelease release, Action<int> progress)
    {
        Begin(release.Version, folder => release.Prepare(folder, progress), (helper, args) =>
        {
            if (progress != null) progress(Installing);
            return Start(helper, args);
        });
    }

    internal static void Begin(Version version, Func<string, string> prepare, Func<string, string, Process> launch)
    {
        string id = Guid.NewGuid().ToString("N");
        string stage = StageFor(Executable, id);
        Directory.CreateDirectory(stage);
        bool handedOff = false;
        try
        {
            EnsureRegular(stage);
            string digest = prepare(stage);
            string candidate = Path.Combine(stage, NewName);
            Authenticode.VerifyUpdate(Executable, candidate);
            MarkInternet(candidate);
            string helper = Path.Combine(stage, HelperName);
            // CopyFile preserves the installed program's streams. Only the
            // downloaded candidate receives a fresh Internet zone mark.
            File.Copy(Executable, helper);
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName("prepared", id)))
            using (var current = Process.GetCurrentProcess())
            using (var worker = launch(helper, "--update-worker " + id + " " + current.Id + " " + version + " " + digest))
            {
                var wait = Stopwatch.StartNew();
                while (!ready.WaitOne(100))
                {
                    if (worker.HasExited || wait.Elapsed > TimeSpan.FromSeconds(20))
                    {
                        string details = ReadFailure(stage);
                        throw new IOException("無法安全啟動更新程式。" + (details ?? ""));
                    }
                }
                handedOff = true;
            }
        }
        finally
        {
            if (!handedOff && !TryDeleteStage(stage))
            {
                MarkComplete(stage);
                ScheduleCleanup();
            }
        }
    }

    private static Process Start(string file, string args)
    {
        var info = new ProcessStartInfo(file, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(file) };
        var completion = new TaskCompletionSource<Process>();
        // ShellExecute uses an STA. A pending Windows security prompt must
        // not keep the updater process alive after our startup deadline.
        var shell = new Thread(delegate()
        {
            try { completion.SetResult(Process.Start(info)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        shell.SetApartmentState(ApartmentState.STA);
        shell.Start();
        Task<Process> start = completion.Task;
        if (Task.WhenAny(start, Task.Delay(args.StartsWith("--update-ready ", StringComparison.Ordinal) ? 90000 : 25000)).GetAwaiter().GetResult() != start)
        {
            start.ContinueWith(late =>
            {
                if (late.IsFaulted) GC.KeepAlive(late.Exception);
                else if (late.Result != null) late.Result.Dispose();
            });
            throw new TimeoutException("Windows 尚未允許啟動更新中的程式。請查看 Windows 的安全提示。");
        }
        Process process = start.GetAwaiter().GetResult();
        if (process == null) throw new IOException("Windows 未傳回程式的啟動狀態。");
        return process;
    }

    internal static int Run(string[] args)
    {
        return Run(args, Start);
    }

    internal static int Run(string[] args, Func<string, string, Process> launch)
    {
        int pid;
        if (args.Length != 5 || !ValidId(args[1]) || !int.TryParse(args[2], out pid) || pid <= 0) return 1;
        Version version = OverlayRelease.ParseVersion(args[3]);
        if (!OverlayRelease.CanUpgrade(version, OverlayRelease.CurrentVersion, OverlayRelease.IsPreview) || args[4].Length != 64) return 1;

        string stage = Path.GetDirectoryName(Executable);
        string targetDirectory = Path.GetDirectoryName(stage);
        if (targetDirectory == null || Path.GetFileName(stage) != Prefix + args[1] ||
            Path.GetFileName(Executable) != HelperName) return 1;

        using (var gate = new Mutex(false, UpdateMutex))
        {
            if (!TryEnter(gate)) return 1;
            bool canRestart = false, keepBackup = false;
            string target = null;
            try
            {
                EnsureRegular(stage);
                using (var old = Process.GetProcessById(pid))
                {
                    target = old.MainModule.FileName;
                    if (!string.Equals(Path.GetDirectoryName(target), targetDirectory, StringComparison.OrdinalIgnoreCase))
                        return 1;
                    EnsureRegular(target);
                    OverlayRelease.VerifyExecutable(target, OverlayRelease.CurrentVersion, OverlayRelease.IsPreview);
                    OverlayRelease.VerifyDigest(OverlayRelease.HashFile(Executable), OverlayRelease.HashFile(target));

                    string candidate = Path.Combine(stage, NewName);
                    EnsureRegular(candidate);
                    OverlayRelease.VerifyDigest(OverlayRelease.HashFile(candidate), args[4]);
                    OverlayRelease.VerifyExecutable(candidate, version);
                    Authenticode.VerifyUpdate(target, candidate);

                    using (var ready = EventWaitHandle.OpenExisting(EventName("prepared", args[1])))
                        ready.Set();
                    if (!old.WaitForExit(25000)) return 1;
                    canRestart = true;
                    string backup = Path.Combine(stage, BackupName);
                    ReplaceAndConfirm(target, candidate, backup, delegate { LaunchAndConfirm(target, args[1], launch); },
                        MarkInternet);
                }
                return 0;
            }
            catch (Exception ex)
            {
                RecordFailure(stage, ex);
                if (canRestart && launch == (Func<string, string, Process>)Start) SaveDiagnostic(ex);
                if (canRestart)
                {
                    keepBackup = File.Exists(Path.Combine(stage, BackupName));
                    if (!keepBackup)
                    {
                        try { StartRestored(target, args[1], launch); }
                        catch (Exception restartError)
                        {
                            RecordFailure(stage, restartError);
                            if (launch == (Func<string, string, Process>)Start) SaveDiagnostic(restartError);
                        }
                    }
                }
                return 1;
            }
            finally
            {
                if (!keepBackup) MarkComplete(stage);
                gate.ReleaseMutex();
            }
        }
    }

    // Antivirus and the just-exited image can briefly hold an NTFS file lock.
    // Never retry after a process has actually started or a security prompt was declined.
    internal static bool RetryFileLock(int code, int attempt)
    {
        return attempt < 8 && (code == 32 || code == 33 || code == 1224);
    }

    private static void StartRestored(string target, string id, Func<string,string,Process> launch)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using (launch(target, "--update-failed " + id)) { }
                return;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (!RetryFileLock(error.NativeErrorCode, attempt)) throw;
                Thread.Sleep(250);
            }
        }
    }

    internal static void ReplaceAndConfirm(string target, string candidate, string backup, Action confirm, Action<string> mark)
    {
        try
        {
            var retry = Stopwatch.StartNew();
            while (true)
            {
                try { File.Replace(candidate, target, backup); break; }
                catch (IOException ex)
                {
                    int code = Marshal.GetHRForException(ex) & 0xffff;
                    if ((code != 32 && code != 33 && code != 1224) || retry.ElapsedMilliseconds >= 2000 ||
                        File.Exists(backup) || !File.Exists(candidate)) throw;
                    Thread.Sleep(150);
                }
            }
            mark(target);
            confirm();
        }
        catch
        {
            if (File.Exists(backup))
            {
                // Restore the original file and its streams without merging
                // the rejected candidate's Windows download mark into it.
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    for (int attempt = 0; !MoveFileEx(backup, target, 0x1 | 0x8); attempt++)
                    {
                        int code = Marshal.GetLastWin32Error();
                        if (!RetryFileLock(code, attempt)) throw new IOException("無法回復舊程式，已保留備份。",
                            new System.ComponentModel.Win32Exception(code));
                        Thread.Sleep(250);
                    }
                }
                else if (File.Exists(target)) File.Replace(backup, target, null);
                else File.Move(backup, target);
            }
            throw;
        }
    }

    private static void LaunchAndConfirm(string target, string id, Func<string, string, Process> launch)
    {
        using (var healthy = new EventWaitHandle(false, EventResetMode.ManualReset, EventName("healthy", id)))
        using (var child = launch(target, "--update-ready " + id))
        {
            try
            {
                var timeout = Stopwatch.StartNew();
                while (!healthy.WaitOne(100))
                {
                    if (child.HasExited || timeout.Elapsed > TimeSpan.FromSeconds(45))
                        throw new IOException("新版本未能完成啟動。");
                }
                if (child.WaitForExit(500)) throw new IOException("新版本已結束。");
            }
            catch
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(5000);
                }
                throw;
            }
        }
    }

    private static void EnsureRegular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("更新路徑不能是連結或重新解析點。");
    }

    internal static string FailureKind(Exception error)
    {
        var native = error as System.ComponentModel.Win32Exception;
        if (native != null && native.NativeErrorCode == 1223) return "Windows 啟動確認已取消";
        if (error is TimeoutException) return "等待 Windows 啟動確認逾時";
        if (error is UnauthorizedAccessException) return "無法寫入安裝位置";
        return "檔案替換或新版啟動失敗";
    }

    // Store only a bounded diagnostic, never paths, exception text or arguments.
    private static void SaveDiagnostic(Exception error)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
                key.SetValue("LastUpdateFailure", DateTime.UtcNow.ToString("u") + " " +
                    FailureKind(error) + " 0x" + error.HResult.ToString("X8"));
        }
        catch (Exception) { } // logging cannot block rollback
    }

    private static void RecordFailure(string stage, Exception error)
    {
        try { File.WriteAllText(Path.Combine(stage, Failure), error.Message); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string ReadFailure(string stage)
    {
        try { return File.ReadAllText(Path.Combine(stage, Failure)); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void MarkComplete(string stage)
    {
        try { File.WriteAllText(Path.Combine(stage, Complete), ""); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void MarkInternet(string path)
    {
        // PowerShell/managed file APIs reject NTFS stream syntax on some .NET Framework versions.
        // Use the Windows API to preserve downloaded-file handling, including SmartScreen.
        using (var stream = CreateFile(path + ":Zone.Identifier", 0x40000000, 1, IntPtr.Zero, 2, 0x80, IntPtr.Zero))
        {
            if (stream.IsInvalid)
                throw new IOException("無法保留 Windows 的下載安全標記，請將程式放在可寫入的 NTFS 資料夾。",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            using (var file = new FileStream(stream, FileAccess.Write))
            using (var writer = new StreamWriter(file, System.Text.Encoding.ASCII))
                writer.Write("[ZoneTransfer]\r\nZoneId=3\r\n");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string source, string target, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFile(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access,
        uint share, IntPtr security, uint disposition, uint attributes, IntPtr template);
}

internal static class Authenticode
{
    private const uint NoSignature = 0x800b0100;
    private static readonly Guid Policy = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

    internal static void VerifyUpdate(string installed, string candidate)
    {
        uint result = Verify(candidate);
        string oldPublisher = Publisher(installed);
        string newPublisher = Publisher(candidate);
        if (result == NoSignature && oldPublisher == null && newPublisher == null) return;
        if (result != 0 || newPublisher == null ||
            (oldPublisher != null && !string.Equals(oldPublisher, newPublisher, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("更新程式的 Windows 數位簽章無效或發行者不同。");
    }

    private static string Publisher(string path)
    {
        try
        {
            using (var certificate = X509Certificate.CreateFromSignedFile(path))
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(certificate.GetRawCertData()));
        }
        catch (CryptographicException) { return null; }
    }

    private static uint Verify(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf(typeof(TrustFile)), Path = path };
        IntPtr info = Marshal.AllocHGlobal((int)file.Size);
        try
        {
            Marshal.StructureToPtr(file, info, false);
            Guid policy = Policy;
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf(typeof(TrustData)), UiChoice = 2, Revocation = 1,
                UnionChoice = 1, File = info, Action = 1, Flags = 0x80
            };
            uint result = WinVerifyTrust(new IntPtr(-1), ref policy, ref data);
            data.Action = 2;
            WinVerifyTrust(new IntPtr(-1), ref policy, ref data);
            return result;
        }
        finally
        {
            Marshal.DestroyStructure(info, typeof(TrustFile));
            Marshal.FreeHGlobal(info);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
        internal IntPtr Handle, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal IntPtr CallbackData, ClientData;
        internal uint UiChoice, Revocation, UnionChoice;
        internal IntPtr File;
        internal uint Action;
        internal IntPtr State, Url;
        internal uint Flags, Context;
        internal IntPtr Settings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern uint WinVerifyTrust(IntPtr window, ref Guid policy, ref TrustData data);
}
