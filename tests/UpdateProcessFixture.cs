using System;
using System.IO;
using System.Threading;

internal static class UpdateProcessFixture
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--update-worker") return UpdateWorker.Run(args);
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
                    });
                    return 0;
                }
                finally { instance.ReleaseMutex(); }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 9; }
    }
}
