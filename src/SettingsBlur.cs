using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

// Keep WinForms controls and text on the regular window. Only the backdrop
// gets an unredirected HWND so the visual samples the desktop, not a GDI fill.
internal sealed class SettingsBlur : Form
{
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktop
    {
        DesktopWindowTarget CreateDesktopWindowTarget(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Options { internal int Size, ThreadType, Apartment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Glass { internal uint Flags; internal int Enable; internal IntPtr Region; internal int Transition; }
    [DllImport("coremessaging.dll")] private static extern int CreateDispatcherQueueController(Options options, out IntPtr queue);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref Glass glass);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
        int x, int y, int width, int height, int flags);

    [ThreadStatic] private static IntPtr queue;
    private Compositor compositor;
    private DesktopWindowTarget target;
    private SpriteVisual background, shade;
    private ContainerVisual root;
    private CompositionBackdropBrush source;
    private CompositionColorBrush tint;
    private readonly CompositionEffectBrush[] effects = new CompositionEffectBrush[UiTheme.BlurRadii.Length];
    private bool placing;

    private SettingsBlur()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x00200000 | 0x08000000 | 0x80 | 0x20; // no redirection, no activation, tool, transparent
            return p;
        }
    }
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; }
        base.WndProc(ref m);
    }

    internal static bool EffectsEnabled()
    {
        try { return new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return false; }
    }

    internal static SettingsBlur TryCreate(Form window)
    {
        SettingsBlur surface = null;
        try
        {
            surface = new SettingsBlur();
            surface.Connect();
            surface.RefreshTheme();
            if (!Transparent(window.Handle, true)) throw new InvalidOperationException("DWM alpha unavailable");
            return surface;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            if (surface != null) surface.Dispose();
            return null;
        }
    }

    internal static bool Transparent(IntPtr hwnd, bool on)
    {
        var glass = new Glass { Flags = 1, Enable = on ? 1 : 0 };
        // Enable per-pixel alpha without asking DWM to add another tinted
        // full-window material on top of the composition surface.
        if (on)
        {
            glass.Region = CreateRectRgn(0, 0, -1, -1);
            if (glass.Region == IntPtr.Zero) return false;
            glass.Flags |= 2;
        }
        try { return DwmEnableBlurBehindWindow(hwnd, ref glass) >= 0; }
        finally { if (glass.Region != IntPtr.Zero) DeleteObject(glass.Region); }
    }

    private void Connect()
    {
        if (queue == IntPtr.Zero && Windows.System.DispatcherQueue.GetForCurrentThread() == null)
        {
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(
                new Options { Size = 12, ThreadType = 2, Apartment = 2 }, out queue));
            Application.ThreadExit += ReleaseQueue;
        }
        int on = 1;
        if (DwmSetWindowAttribute(Handle, 17, ref on, 4) < 0)
            SettingsGlass.EnableHost(Handle); // older Windows can still support visual backdrops
        compositor = new Compositor();
        target = ((IDesktop)(object)compositor).CreateDesktopWindowTarget(Handle, false);
        source = compositor.CreateBackdropBrush();
        root = compositor.CreateContainerVisual();
        background = compositor.CreateSpriteVisual();
        shade = compositor.CreateSpriteVisual();
        tint = compositor.CreateColorBrush();
        shade.Brush = tint;
        root.Children.InsertAtTop(background);
        root.Children.InsertAtTop(shade);
        target.Root = root;
    }

    private static void ReleaseQueue(object sender, EventArgs e)
    {
        Application.ThreadExit -= ReleaseQueue;
        if (queue != IntPtr.Zero) Marshal.Release(queue);
        queue = IntPtr.Zero;
    }

    internal void RefreshTheme()
    {
        int i = UiTheme.Blur;
        if (effects[i] == null)
        {
            using (var factory = compositor.CreateEffectFactory(new BlurEffect(UiTheme.BlurRadii[i])))
                effects[i] = factory.CreateBrush();
            effects[i].SetSourceParameter("Backdrop", source);
        }
        background.Brush = effects[i];
        tint.Color = Windows.UI.Color.FromArgb((byte)(SettingsGlass.Gradient >> 24), 24, 24, 26);
    }

    private static void ResizeVisual(Visual visual, Size size)
    {
        var property = typeof(Visual).GetProperty("Size");
        property.SetValue(visual, Activator.CreateInstance(property.PropertyType, (float)size.Width, (float)size.Height), null);
    }

    internal void Follow(Form window)
    {
        if (placing) return;
        if (IsDisposed) throw new ObjectDisposedException("SettingsBlur");
        placing = true;
        try
        {
            if (!window.Visible || window.WindowState == FormWindowState.Minimized || !window.IsHandleCreated)
            {
                Hide();
                return;
            }
            Rectangle area = window.RectangleToScreen(window.ClientRectangle);
            if (area.Width < 1 || area.Height < 1) return;
            if (area.Size != Size || !Visible)
            {
                ResizeVisual(root, area.Size);
                ResizeVisual(background, area.Size);
                ResizeVisual(shade, area.Size);
            }
            if (!Visible) { Bounds = area; Show(); }
            if (!SetWindowPos(Handle, window.Handle, area.X, area.Y, area.Width, area.Height, 0x10 | 0x200))
                throw new InvalidOperationException("Backdrop positioning failed");
        }
        finally { placing = false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            if (target != null) target.Root = null;
            if (root != null) { root.Children.RemoveAll(); root.Dispose(); }
            if (background != null) background.Dispose();
            if (shade != null) shade.Dispose();
            if (tint != null) tint.Dispose();
            foreach (var effect in effects) if (effect != null) effect.Dispose();
            if (source != null) source.Dispose();
            if (target != null) target.Dispose();
            if (compositor != null) compositor.Dispose();
        }
        base.Dispose(disposing);
    }
}
