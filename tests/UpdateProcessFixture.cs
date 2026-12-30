using System;
using System.IO;
using System.Diagnostics;
using System.Threading;

internal static class UpdateProcessFixture
{
    // Hosted Windows runners have no user to respond to attachment prompts.
    // This fixture launches only the local test binaries built in the job.
    private static Process StartBuildOutput(string path, string args)
    {
        return Process.Start(new ProcessStartInfo(path, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)
        });
    }

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--update-worker") return UpdateWorker.Run(args, StartBuildOutput);
#if HEALTHY_FIXTURE && ISOLATED_TESTS
        // The parent checks the exact process handle and registry value before interrupting us.
        if (args.Length == 2 && args[0] == "--hold-startup" && args[1] == TestIdentity.Id)
        {
            using (var mutex = new Mutex(false, UpdateWorker.InstanceMutex))
            {
                if (!UpdateWorker.TryEnter(mutex)) return 8;
                UpdateWorker.SetStartup(true);
                Thread.Sleep(30000);
                return 9;
            }
        }
#endif
#if HEALTHY_FIXTURE
        if (args.Length == 1 && args[0] == "--startup")
        {
            using (var mutex = new Mutex(false, UpdateWorker.InstanceMutex))
                return UpdateWorker.TryEnter(mutex) ? 8 : 0;
        }
        if (args.Length > 0 && args[0] == "--update-ready")
        {
            if (!UpdateWorker.ClearDownloadMark(args)) return 7;
            UpdateWorker.SignalReady(args);
            Thread.Sleep(2000);
            return 0;
        }
#else
        if (args.Length > 0 && args[0] == "--update-ready") return 7;
#endif
        if (args.Length > 0 && args[0] == "--update-failed")
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(UpdateWorker.Executable), "rollback-confirmed"), "");
            UpdateWorker.ScheduleCleanup();
            return 0;
        }

        try
        {
            using (var instance = new Mutex(false, UpdateWorker.InstanceMutex))
            {
                if (!UpdateWorker.TryEnter(instance)) return 8;
                try
                {
                    string candidate = args[0];
                    Version version = OverlayRelease.ParseVersion(args[1]);
                    UpdateWorker.Begin(version, stage =>
                    {
                        string path = Path.Combine(stage, UpdateWorker.NewName);
                        File.Copy(candidate, path);
                        OverlayRelease.VerifyExecutable(path, version);
                        return OverlayRelease.HashFile(path);
                    }, StartBuildOutput);
                    return 0;
                }
                finally { instance.ReleaseMutex(); }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
    }
}
