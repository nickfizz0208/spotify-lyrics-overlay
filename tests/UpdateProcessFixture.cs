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
        if (args.Length > 0 && args[0] == "--update-ready") return 7;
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
