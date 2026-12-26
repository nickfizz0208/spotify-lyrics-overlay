using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// The accent belongs only to the settings and colour dialogs.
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

    // Assign alpha only to known background fills, before drawing the glyphs.
    // Never infer transparency from the colours of antialiased text pixels.
    [ThreadStatic] private static Graphics glassCanvas;

    internal static Color Material(Color fill)
    {
        if (fill == SettingsWindow.Surface) return Color.FromArgb(0, 0, 0, 0);
        if (fill == SettingsWindow.CardColor) return Color.FromArgb(120, fill);
        if (fill == SettingsWindow.Side) return Color.FromArgb(163, fill);
        return fill;
    }

    internal static Color Fill(Graphics g, Color color)
    {
        return g == glassCanvas ? Material(color) : color;
    }

    internal static void DrawText(Graphics g, string text, Font font, Rectangle box, Color color, TextFormatFlags flags)
    {
        if (g != glassCanvas)
        {
            TextRenderer.DrawText(g, text, font, box, color, flags);
            return;
        }
        DrawInk(g, text, font, box, color, flags);
    }

    internal static void DrawInk(Graphics g, string text, Font font, Rectangle box, Color color, TextFormatFlags flags)
    {
        if (string.IsNullOrEmpty(text) || box.Width <= 0 || box.Height <= 0) return;
        const int pad = 4;
        using (var format = new StringFormat(StringFormatFlags.NoWrap))
        using (var glyphs = new Bitmap(box.Width + 2 * pad, box.Height + 2 * pad, PixelFormat.Format32bppPArgb))
        {
            format.Alignment = (flags & TextFormatFlags.HorizontalCenter) != 0 ? StringAlignment.Center :
                (flags & TextFormatFlags.Right) != 0 ? StringAlignment.Far : StringAlignment.Near;
            format.LineAlignment = (flags & TextFormatFlags.VerticalCenter) != 0 ? StringAlignment.Center :
                (flags & TextFormatFlags.Bottom) != 0 ? StringAlignment.Far : StringAlignment.Near;
            format.Trimming = (flags & TextFormatFlags.EndEllipsis) != 0 ? StringTrimming.EllipsisCharacter : StringTrimming.None;
            glyphs.SetResolution(g.DpiX, g.DpiY);
            using (var layer = Graphics.FromImage(glyphs))
            using (var ink = new SolidBrush(color))
            {
                layer.TextRenderingHint = TextRenderingHint.AntiAlias;
                layer.DrawString(text, font, ink, new RectangleF(pad, pad, box.Width, box.Height), format);
            }
            int x = box.X - pad, y = box.Y - pad;
            using (var shade = SoftShade(glyphs)) g.DrawImageUnscaled(shade, x, y);
            g.DrawImageUnscaled(glyphs, x, y);
        }
    }

    // Separable binomial blur of coverage only. No offset, stroke or sharpening.
    private static readonly int[] kernel = { 1, 6, 15, 20, 15, 6, 1 };
    internal static unsafe Bitmap SoftShade(Bitmap glyphs)
    {
        int w = glyphs.Width, h = glyphs.Height;
        var area = new Rectangle(0, 0, w, h);
        var horizontal = new byte[w * h];
        var bits = glyphs.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* row = (byte*)bits.Scan0 + y * bits.Stride;
                for (int x = 3; x < w - 3; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 7; k++) sum += row[(x + k - 3) * 4 + 3] * kernel[k];
                    horizontal[y * w + x] = (byte)((sum + 32) / 64);
                }
            }
        }
        finally { glyphs.UnlockBits(bits); }
        var result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        bits = result.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 3; y < h - 3; y++)
            {
                uint* row = (uint*)((byte*)bits.Scan0 + y * bits.Stride);
                for (int x = 0; x < w; x++)
                {
                    int sum = 0;
                    for (int k = 0; k < 7; k++) sum += horizontal[(y + k - 3) * w + x] * kernel[k];
                    row[x] = (uint)((sum + 128) / 256) << 24; // 25% black at full coverage
                }
            }
        }
        finally { result.UnlockBits(bits); }
        return result;
    }

    internal static void Paint(Control control, PaintEventArgs e, Action<PaintEventArgs> draw)
    {
        var owner = control.FindForm() as SettingsWindow;
        int width = control.ClientSize.Width, height = control.ClientSize.Height;
        if (owner == null || !owner.GlassActive || width < 1 || height < 1)
        {
            draw(e);
            return;
        }
        using (var image = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        {
            image.SetResolution(e.Graphics.DpiX, e.Graphics.DpiY);
            using (var g = Graphics.FromImage(image))
            using (var args = new PaintEventArgs(g, control.ClientRectangle))
            {
                g.Clear(Material(control.BackColor));
                var previous = glassCanvas;
                glassCanvas = g;
                try { draw(args); }
                finally { glassCanvas = previous; }
            }
            var bits = image.LockBits(control.ClientRectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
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
