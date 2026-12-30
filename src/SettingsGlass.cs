using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal abstract class GlassDialog : Form
{
    private bool glassActive, applyingGlass;
    internal bool GlassEnabled { get { return glassActive; } }

    private void UpdateGlass()
    {
        if (!IsHandleCreated || IsDisposed || Disposing || applyingGlass) return;
        applyingGlass = true;
        try
        {
            bool enable = SettingsGlass.Available();
            if (enable == glassActive) return;
            bool applied = SettingsGlass.Apply(Handle, enable);
            glassActive = enable && applied;
            Invalidate(true);
        }
        finally { applyingGlass = false; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        glassActive = false;
        UpdateGlass();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        UpdateGlass();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x031E || m.Msg == 0x001A || m.Msg == 0x02B1) UpdateGlass();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Expose the acrylic behind the client area. Child controls keep their native text.
        if (glassActive) e.Graphics.Clear(Color.Black);
        else base.OnPaintBackground(e);
    }

}

internal static class UiTheme
{
    internal static readonly int[] Colors = { 0x1ed760, 0xff9ec8, 0x76baff, 0xbf9aff, 0xffffff };
    internal static readonly int[] Levels = { 100, 80, 75, 60, 40 };
    internal static readonly float[] BlurRadii = { 1, 6, 16, 32 };
    internal static int Rgb = Colors[0], Opacity = 75, Blur = 1;
    internal static Color Accent { get { return CaptionInk.ColorOf(Rgb); } }
    internal static Color Contrast { get { return Accent.GetBrightness() < 0.36f ? Color.White : Color.Black; } }
    internal static Color Tint(Color background, int percent)
    {
        Color a = Accent;
        int b = 100 - percent;
        return Color.FromArgb((a.R * percent + background.R * b) / 100,
            (a.G * percent + background.G * b) / 100, (a.B * percent + background.B * b) / 100);
    }
    internal static void Load(Microsoft.Win32.RegistryKey key)
    {
        int rgb = key.GetValue("AccentRgb") as int? ?? Colors[0];
        Rgb = rgb >= 0 && rgb <= 0xffffff ? rgb : Colors[0];
        int blur = key.GetValue("GlassBlur") as int? ?? 1;
        Blur = blur >= 0 && blur < BlurRadii.Length ? blur : 1;
        int level = key.GetValue("GlassOpacity") as int? ?? 75;
        Opacity = Array.IndexOf(Levels, level) >= 0 ? level : 75;
    }
    internal static void Save(Microsoft.Win32.RegistryKey key)
    {
        key.SetValue("AccentRgb", Rgb);
        key.SetValue("GlassOpacity", Opacity);
        key.SetValue("GlassBlur", Blur);
    }
}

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

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int StretchDIBits(IntPtr dc, int x, int y, int width, int height,
        int sourceX, int sourceY, int sourceWidth, int sourceHeight, ref uint pixel, ref Native.BitmapHeader header, int usage, int operation);

    // ORs full alpha into a native control's pixels without changing their colours.
    internal static void MakeOpaque(Control control)
    {
        IntPtr dc = GetDC(control.Handle);
        if (dc == IntPtr.Zero) return;
        try
        {
            uint pixel = 0xff000000;
            var header = new Native.BitmapHeader { Size = 40, Width = 1, Height = 1, Planes = 1, BitsPerPixel = 32 };
            StretchDIBits(dc, 0, 0, control.ClientSize.Width, control.ClientSize.Height, 0, 0, 1, 1,
                ref pixel, ref header, 0, 0x00EE0086); // SRCPAINT
        }
        finally { ReleaseDC(control.Handle, dc); }
    }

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

    internal static uint Gradient { get { return ((uint)((UiTheme.Opacity * 255 + 50) / 100) << 24) | 0x1a1818u; } }

    internal static bool Apply(IntPtr hwnd, bool enabled)
    {
        return SetAccent(hwnd, enabled ? ACCENT_ENABLE_ACRYLICBLURBEHIND : 0, enabled ? Gradient : 0u);
    }

    internal static bool EnableHost(IntPtr hwnd)
    {
        return SetAccent(hwnd, 5, 0); // ACCENT_ENABLE_HOSTBACKDROP
    }

    private static unsafe bool SetAccent(IntPtr hwnd, int state, uint color)
    {
        var policy = new AccentPolicy { State = state, GradientColor = color };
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
                // Grid-fit small glyphs at the target DPI. Glass needs grayscale alpha, not RGB subpixels.
                layer.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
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
