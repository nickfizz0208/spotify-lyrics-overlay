using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Only the five envelopes cross the worker/UI boundary. Never open a microphone
// or an endpoint mix, even on systems without process loopback support.
public sealed class CardSpectrum
{
    internal sealed class Bands
    {
        // Five log-spaced constant-Q bandpass sections, independent per channel.
        private readonly double[] gain = new double[5], a1 = new double[5], a2 = new double[5];
        private readonly double[] s1 = new double[10], s2 = new double[10], energy = new double[5];
        internal readonly float[] Level = new float[5];
        private int frames;

        internal Bands()
        {
            int[] centers = { 90, 300, 1000, 3200, 9600 };
            for (int i = 0; i < 5; i++)
            {
                double w = 2 * Math.PI * centers[i] / 48000, alpha = Math.Sin(w) / 2;
                gain[i] = alpha / (1 + alpha);
                a1[i] = -2 * Math.Cos(w) / (1 + alpha);
                a2[i] = (1 - alpha) / (1 + alpha);
            }
        }

        internal void Sample(short left, short right)
        {
            frames++;
            for (int c = 0; c < 2; c++)
            {
                double x = (c == 0 ? left : right) / 32768.0;
                for (int i = 0; i < 5; i++)
                {
                    int j = c * 5 + i;
                    double y = gain[i] * x + s1[j];
                    s1[j] = s2[j] - a1[i] * y;
                    s2[j] = -gain[i] * x - a2[i] * y;
                    energy[i] += y * y;
                }
            }
        }

        internal bool Step(double seconds)
        {
            bool changed = false;
            for (int i = 0; i < 5; i++)
            {
                double rms = Math.Sqrt(energy[i] / Math.Max(1, frames * 2));
                energy[i] = 0;
                double target = rms < 0.002 ? 0 : Math.Min(1, Math.Sqrt((rms - 0.002) * 5));
                double k = 1 - Math.Exp(-seconds / (target > Level[i] ? 0.035 : 0.16));
                float next = (float)(Level[i] + k * (target - Level[i]));
                if (next < 0.006f) next = 0;
                changed |= next != Level[i];
                Level[i] = next;
            }
            frames = 0;
            return changed;
        }
    }

    private readonly ManualResetEvent stop = new ManualResetEvent(false);
    private readonly Action<CardSpectrum> notify;
    private readonly float[] latest = new float[5];
    private bool queued;

    internal CardSpectrum(Action<CardSpectrum> notify) { this.notify = notify; }

    internal void Stop()
    {
        lock (stop) if (!finished) stop.Set();
    }
    private bool finished;
#if ISOLATED_TESTS
    internal volatile bool Started;
#endif

    internal void CopyTo(float[] destination)
    {
        lock (latest) { latest.CopyTo(destination, 0); queued = false; }
    }

    private void Publish(float[] levels)
    {
        lock (latest)
        {
            levels.CopyTo(latest, 0);
            if (queued) return;
            queued = true;
        }
        notify(this);
    }

    private const string StoreId = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify";
    internal static bool Supported(string app)
    {
        return string.Equals(app, StoreId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(app, "Spotify.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(app, "Spotify", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref int size, StringBuilder name);

    private static Process Resolve(string app)
    {
        if (!Supported(app)) return null;
        Process found = null;
        using (var self = Process.GetCurrentProcess())
        {
            var candidates = Process.GetProcessesByName("Spotify");
            try
            {
                foreach (var p in candidates)
                {
                    if (p.SessionId != self.SessionId || p.MainWindowHandle == IntPtr.Zero) continue;
                    int length = 512;
                    var name = new StringBuilder(length);
                    int result = GetApplicationUserModelId(p.Handle, ref length, name);
                    if (string.Equals(app, StoreId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (result != 0 || !string.Equals(name.ToString(), app, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else
                    {
                        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Spotify", "Spotify.exe");
                        if (!string.Equals(p.MainModule.FileName, expected, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    if (found != null) { found = null; return null; }
                    found = p;
                }
                return found;
            }
            catch { found = null; throw; }
            finally { foreach (var p in candidates) if (p != found) p.Dispose(); }
        }
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();

    internal void Start(string app)
    {
        var worker = new Thread(delegate()
        {
            int init = CoInitializeEx(IntPtr.Zero, 0);
            try
            {
                Marshal.ThrowExceptionForHR(init);
#if ISOLATED_TESTS
                using (var process = Process.GetCurrentProcess())
#else
                using (var process = Resolve(app))
#endif
                    if (process != null && !stop.WaitOne(0)) Capture(process);
            }
            catch (Exception error)
            {
#if ISOLATED_TESTS
                Console.WriteLine(error);
#else
                Debug.WriteLine(error.GetType().Name);
#endif
            }
            finally
            {
                if (init >= 0) CoUninitialize();
                lock (stop)
                {
                    finished = true;
                    if (!stop.WaitOne(0)) Publish(new float[5]);
                    stop.Dispose();
                }
            }
        });
        worker.SetApartmentState(ApartmentState.MTA);
        worker.IsBackground = true;
        worker.Start();
    }

    // Windows build 20348+, VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK.
    [StructLayout(LayoutKind.Sequential)]
    private struct Parameters { internal int Type, Pid, Mode; }
    [StructLayout(LayoutKind.Explicit)]
    private struct Variant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal int Size;
        [FieldOffset(16)] internal IntPtr Data;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct Format
    {
        internal ushort Tag, Channels;
        internal int Rate, Bytes;
        internal ushort Align, Bits, Extra;
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IOperation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    // The enclosing class and callback must be public for COM to query IAgileObject.
    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICompletion { void ActivateCompleted(IOperation operation); }

    [ComVisible(true), Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Completion : ICompletion, IAgileObject
    {
        internal volatile bool Done;
        public void ActivateCompleted(IOperation operation) { Done = true; }
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(string device, ref Guid iid, ref Variant options,
        ICompletion completion, out IOperation operation);

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClient
    {
        void Initialize(int share, uint flags, long duration, long period, ref Format format, IntPtr session);
        void BufferSize(); void Latency(); void Padding(); void Supported(); void Mix(); void Period();
        void Start(); void Stop(); void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IReader
    {
        void GetBuffer(out IntPtr samples, out int count, out int flags, IntPtr device, IntPtr clock);
        void ReleaseBuffer(int count);
        void GetNextPacketSize(out int frames);
    }

    private unsafe void Capture(Process process)
    {
        var parameters = new Parameters { Type = 1, Pid = process.Id, Mode = 0 };
        var options = new Variant { Type = 65, Size = sizeof(Parameters), Data = (IntPtr)(&parameters) };
        Guid id = typeof(IClient).GUID;
        var completion = new Completion();
        IOperation op;
        ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref id, ref options, completion, out op);
        object client = null, reader = null;
        using (var ready = new AutoResetEvent(false))
        try
        {
            for (int i = 0; !completion.Done; i++) if (i >= 100 || stop.WaitOne(20)) return;
            int hr;
            op.GetActivateResult(out hr, out client);
            Marshal.ThrowExceptionForHR(hr);
            if (process.HasExited || stop.WaitOne(0)) return;
            var audio = (IClient)client;
            var format = new Format { Tag = 1, Channels = 2, Rate = 48000, Bytes = 192000, Align = 4, Bits = 16 };
            // Shared PCM, process loopback and event callback only.
            audio.Initialize(0, 0x00060000, 1000000, 0, ref format, IntPtr.Zero);
            audio.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            id = typeof(IReader).GUID;
            audio.GetService(ref id, out reader);
            audio.Start();
#if ISOLATED_TESTS
            Started = true;
#endif
            try { Pump((IReader)reader, ready, process); }
            finally { audio.Stop(); }
        }
        finally
        {
            if (reader != null) Marshal.ReleaseComObject(reader);
            if (client != null) Marshal.ReleaseComObject(client);
            Marshal.ReleaseComObject(op);
        }
    }

    private unsafe void Pump(IReader reader, AutoResetEvent ready, Process process)
    {
        var bands = new Bands();
        var events = new WaitHandle[] { stop, ready };
        var clock = Stopwatch.StartNew();
        int interval = 33;
        while (WaitHandle.WaitAny(events, 200) != 0 && !process.HasExited)
        {
            if (stop.WaitOne(Math.Max(0, interval - (int)clock.ElapsedMilliseconds))) break;
            int frames;
            while (!stop.WaitOne(0))
            {
                reader.GetNextPacketSize(out frames);
                if (frames == 0) break;
                IntPtr data;
                int flags;
                reader.GetBuffer(out data, out frames, out flags, IntPtr.Zero, IntPtr.Zero);
                try
                {
                    if ((flags & 2) == 0 && data != IntPtr.Zero)
                    {
                        short* pcm = (short*)data;
                        for (int j = 0; j < frames; j++) bands.Sample(pcm[2*j], pcm[2*j+1]);
                    }
                }
                finally { reader.ReleaseBuffer(frames); }
            }
            if (bands.Step(clock.Elapsed.TotalSeconds)) Publish(bands.Level);
            // Back off while silent. Keep the delay below the 100 ms client buffer.
            interval = 75;
            for (int i = 0; i < 5; i++) if (bands.Level[i] > 0) { interval = 33; break; }
            clock.Restart();
        }
    }
}
