using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// Read aggregate 3D engine utilization on a worker. Missing counters are normal
// on some remote desktops. No process names or samples are persisted.
internal sealed class GameLoad
{
    [DllImport("pdh.dll", CharSet=CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet=CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll", CharSet=CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes,
        out uint count, IntPtr buffer);

    internal static double Sample()
    {
        IntPtr query, counter;
        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return -1;
        try
        {
            if (PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter) != 0 ||
                PdhCollectQueryData(query) != 0) return -1;
            Thread.Sleep(350);
            if (PdhCollectQueryData(query) != 0) return -1;
            uint bytes = 0, count;
            const uint format = 0x200; // PDH_FMT_DOUBLE
            if (PdhGetFormattedCounterArray(counter, format, ref bytes, out count, IntPtr.Zero) != 0x800007d2 ||
                bytes == 0 || bytes > 4194304 || IntPtr.Size != 8) return -1;
            IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
            try
            {
                uint capacity = bytes;
                if (PdhGetFormattedCounterArray(counter, format, ref bytes, out count, buffer) != 0 ||
                    count > capacity / 24) return -1;
                // x64 PDH_FMT_COUNTERVALUE_ITEM_W has a pointer, status, padding and double.
                var totals = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
                double peak = -1;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = IntPtr.Add(buffer, i*24);
                    if ((uint)Marshal.ReadInt32(item, 8) > 1) continue;
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                    if (name == null || !name.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;
                    int start = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                    if (start < 0) continue;
                    string engine = name.Substring(start);
                    double total;
                    totals.TryGetValue(engine, out total);
                    total += BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    totals[engine] = total;
                    peak = Math.Max(peak, total);
                }
                return Math.Min(100, peak);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { PdhCloseQuery(query); }
    }

    private Task<double> sample;
    private int load;
    internal bool Active { get; private set; }
    internal double Last { get; private set; }
    internal static int Limit(int requested, bool active, int score)
    {
        if (!active || score < 2) return requested;
        int cap = score >= 4 ? 60 : 90;
        return requested == 0 ? cap : Math.Min(cap, requested);
    }

    internal int Cap(int requested) { return Limit(requested, Active, load); }
    internal void Observe(double utilization)
    {
        Last = utilization;
        load = Last < 0 ? 0 : Math.Max(0, Math.Min(4, load + (Last >= 94 ? 2 : Last >= 85 ? 1 : -1)));
    }

    internal void Poll(bool active)
    {
        Active = active;
        if (!active) { load = 0; Last = -1; sample = null; return; }
        if (sample != null && !sample.IsCompleted) return;
        if (sample != null)
        {
            Observe(sample.Result);
        }
        sample = Task.Run(() =>
        {
            try { return Sample(); }
            catch (Exception) { return -1.0; }
        });
    }
}
