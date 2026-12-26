using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Only the settings HWND gets an accent. No Form.Opacity or layered-window changes.
internal static class SettingsGlass
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        internal int State, Flags;
        internal uint GradientColor;
        internal int Animation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionData
    {
        internal int Attribute;
        internal IntPtr Data;
        internal UIntPtr Size;
    }

    // RTL_OSVERSIONINFOW has a fixed 128-WCHAR service-pack buffer.
    [StructLayout(LayoutKind.Sequential, Size = 284)]
    private struct OsVersion { internal int Size, Major, Minor, Build; }

    [DllImport("ntdll.dll")] private static extern int RtlGetVersion(ref OsVersion version);
    [DllImport("dwmapi.dll")] private static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("user32.dll")] private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionData data);
    [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(IntPtr dc, int x, int y, int width, int height,
        int sourceX, int sourceY, int start, int lines, IntPtr pixels, ref Native.BitmapHeader header, int usage);

    internal static bool Supported(int build, bool remote, bool highContrast, bool composition)
    {
        return build >= 17134 && !remote && !highContrast && composition;
    }

    internal static bool Available()
    {
        try
        {
            var v = new OsVersion { Size = Marshal.SizeOf(typeof(OsVersion)) };
            bool composition;
            return RtlGetVersion(ref v) == 0 && v.Major >= 10 && DwmIsCompositionEnabled(out composition) == 0 &&
                Supported(v.Build, SystemInformation.TerminalServerSession, SystemInformation.HighContrast, composition);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    internal static unsafe bool Apply(IntPtr hwnd, bool enabled)
    {
        var policy = new AccentPolicy
        {
            State = enabled ? ACCENT_ENABLE_ACRYLICBLURBEHIND : 0,
            GradientColor = enabled ? 0xbf1a1818u : 0u // ABGR, 75% #18181A
        };
        var data = new CompositionData { Attribute = WCA_ACCENT_POLICY,
            Data = (IntPtr)(&policy), Size = (UIntPtr)sizeof(AccentPolicy) };
        try { return SetWindowCompositionAttribute(hwnd, ref data); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    // GDI's text renderer does not preserve alpha. Restore opaque ink and
    // premultiply just the three material fills before blitting the client DIB.
    internal static uint Material(uint pixel)
    {
        uint rgb = pixel & 0xffffffu;
        if (rgb == 0x18181au) return 0;
        if (rgb == 0x2a2a2eu) return 0x78141416u;
        if (rgb == 0x101012u) return 0xa30a0a0cu;
        return 0xff000000u | rgb;
    }

    internal static unsafe void Paint(Control control, PaintEventArgs e, Action<PaintEventArgs> draw)
    {
        var owner = control.FindForm() as SettingsWindow;
        int width = control.ClientSize.Width, height = control.ClientSize.Height;
        if (owner == null || !owner.GlassActive || width < 1 || height < 1)
        {
            draw(e);
            return;
        }
        using (var image = new Bitmap(width, height, PixelFormat.Format32bppRgb))
        {
            using (var g = Graphics.FromImage(image))
            using (var args = new PaintEventArgs(g, control.ClientRectangle))
            {
                g.Clear(control.BackColor);
                draw(args);
            }
            var bits = image.LockBits(control.ClientRectangle, ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
            try
            {
                uint* pixels = (uint*)bits.Scan0;
                for (int i = 0; i < width * height; i++) pixels[i] = Material(pixels[i]);
                var header = new Native.BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitsPerPixel = 32 };
                IntPtr dc = e.Graphics.GetHdc();
                try
                {
                    if (SetDIBitsToDevice(dc, 0, 0, width, height, 0, 0, 0, height, bits.Scan0, ref header, 0) != 0) return;
                }
                finally { e.Graphics.ReleaseHdc(dc); }
            }
            finally { image.UnlockBits(bits); }
        }
        draw(e);
    }
}
