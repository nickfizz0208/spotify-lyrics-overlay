using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

internal sealed class BlurLab : Form
{
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktop
    {
        DesktopWindowTarget CreateDesktopWindowTarget(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool top);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Options { internal int Size, ThreadType, Apartment; }
    [DllImport("coremessaging.dll")] private static extern int CreateDispatcherQueueController(Options options, out IntPtr queue);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    private readonly float[] levels = { 1, 6, 16, 32 };
    private int selected;
    private IntPtr queue;
    private Compositor compositor;
    private DesktopWindowTarget target;
    private SpriteVisual sprite;
    private CompositionBackdropBrush backdrop;
    private readonly CompositionEffectBrush[] brushes = new CompositionEffectBrush[4];
    private readonly InkLayer labels = new InkLayer();
    private readonly bool measure;
    private bool composition;

    private sealed class InkLayer : Form
    {
        internal InkLayer()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x80000 | 0x20 | 0x08000000; return p; }
        }
    }

    private BlurLab(bool test)
    {
        measure = test;
        Text = "毛玻璃測試 · 1–4 切換 · Esc 離開";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 300);
        BackColor = Color.Black;
        Move += delegate { if (labels.Visible) labels.Location = PointToScreen(Point.Empty); };
        KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            if (composition && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D4) SelectLevel(e.KeyValue - 49);
        };
    }

    private void Connect()
    {
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new Options { Size = 12, ThreadType = 2, Apartment = 2 }, out queue));
        int on = 1;
        int hr = DwmSetWindowAttribute(Handle, 17, ref on, 4);
        Console.WriteLine("PROBE host flag HRESULT 0x{0:X8}, attempting brush regardless", hr);
        compositor = new Compositor();
        target = ((IDesktop)(object)compositor).CreateDesktopWindowTarget(Handle, true);
        backdrop = compositor.CreateHostBackdropBrush();
        sprite = compositor.CreateSpriteVisual();
        // Avoid a dependency on a particular projection of Windows.Foundation.Numerics.
        var size = typeof(Visual).GetProperty("Size");
        size.SetValue(sprite, Activator.CreateInstance(size.PropertyType, (float)ClientSize.Width, (float)ClientSize.Height), null);
        for (int i = 0; i < levels.Length; i++)
        {
            using (var factory = compositor.CreateEffectFactory(new BlurEffect(levels[i])))
                brushes[i] = factory.CreateBrush();
            brushes[i].SetSourceParameter("Backdrop", backdrop);
        }
        sprite.Brush = brushes[0];
        target.Root = sprite;
        composition = true;
    }

    private void Fallback(bool available)
    {
        composition = false;
        if (target != null) target.Root = null;
        int off = 0;
        if (available) DwmSetWindowAttribute(Handle, 17, ref off, 4);
        bool acrylic = available && SettingsGlass.Apply(Handle, true);
        BackColor = acrylic ? Color.Black : SettingsWindow.Surface;
        Text = acrylic ? "備援 · Windows Acrylic" : "備援 · 純色";
        Console.WriteLine("PROBE fallback " + Text);
        Invalidate();
    }

    private void SelectLevel(int level)
    {
        selected = level;
        if (composition) sprite.Brush = brushes[level];
        if (!LyricsFrame.PresentLayer(labels.Handle, ClientSize, 255, DrawLabels))
            throw new InvalidOperationException("alpha layer failed");
    }

    private void DrawLabels(Graphics g)
    {
        g.CompositingMode = CompositingMode.SourceOver;
        using (var tint = new SolidBrush(Color.FromArgb(108, SettingsWindow.Surface))) g.FillRectangle(tint, ClientRectangle);
        using (var font = new Font(SettingsWindow.FontName, 10.5f, FontStyle.Bold))
        {
            SettingsGlass.DrawInk(g, "設定    字幕描邊    歌詞透明度", font, new Rectangle(24, 18, 460, 38), Color.White, TextFormatFlags.VerticalCenter);
            SettingsWindow.Rounded(g, new RectangleF(24, 68, 84, 32), 16, UiTheme.Accent);
            SettingsGlass.DrawInk(g, "關閉", font, new Rectangle(24, 68, 84, 32), Color.Black,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            SettingsGlass.DrawInk(g, composition ? "模糊強度   " + new[] { "輕微", "標準", "強烈", "極強" }[selected] : Text,
                font, new Rectangle(126, 68, 350, 32), Color.White, TextFormatFlags.VerticalCenter);
        }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            bool available = SettingsGlass.Available();
            Console.WriteLine("PROBE OS {0}, acrylic eligible {1}", Environment.OSVersion, available);
            if (available)
            {
                try { Connect(); }
                catch (Exception ex) { Console.WriteLine("PROBE composition failed " + ex); Fallback(true); }
            }
            else Fallback(false);
            labels.Bounds = RectangleToScreen(ClientRectangle);
            labels.Show(this);
            SelectLevel(0);
            if (measure)
            {
                await Task.Delay(350);
                await Measure();
                Close();
            }
        }
        catch (Exception ex) { Console.WriteLine("PROBE failed " + ex); Environment.ExitCode = 1; Close(); }
    }

    // Sample only the synthetic pattern under this window. No images are saved.
    private async Task Measure()
    {
        double previous = double.MaxValue;
        bool separated = true;
        for (int i = 0; i < (composition ? 4 : 1); i++)
        {
            SelectLevel(i);
            await Task.Delay(240);
            DwmFlush();
            using (var sample = new Bitmap(384, 24))
            {
                using (var g = Graphics.FromImage(sample))
                    g.CopyFromScreen(PointToScreen(new Point(68, 190)), Point.Empty, sample.Size);
                double sum = 0, squares = 0;
                for (int x = 0; x < sample.Width; x++)
                {
                    int value = sample.GetPixel(x, 12).G;
                    sum += value;
                    squares += value * value;
                }
                double mean = sum / sample.Width;
                double sd = Math.Sqrt(Math.Max(0, squares / sample.Width - mean * mean));
                Console.WriteLine("PROBE level {0} mean {1:F2} deviation {2:F2}", i + 1, mean, sd);
                separated &= mean > 12 && previous - sd > 1;
                previous = sd;
            }
        }
        Console.WriteLine("PROBE four levels " + (composition && separated ? "distinct" : "NOT verified"));
        if (composition && !separated) { Fallback(true); SelectLevel(0); }
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        long worst = 0;
        int origin = Left;
        for (int i = 0; i < 60; i++)
        {
            long start = elapsed.ElapsedMilliseconds;
            Left = origin + (i <= 30 ? i : 60 - i);
            DwmFlush();
            await Task.Delay(16);
            worst = Math.Max(worst, elapsed.ElapsedMilliseconds - start);
        }
        Console.WriteLine("PROBE {0}, 60 moves, wall {1} ms, CPU {2:F0} ms, max step {3} ms incl 16ms timer",
            composition ? "composition" : "fallback", elapsed.ElapsedMilliseconds, (process.TotalProcessorTime - cpu).TotalMilliseconds, worst);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        labels.Dispose();
        if (target != null) target.Root = null;
        if (sprite != null) sprite.Dispose();
        foreach (var brush in brushes) if (brush != null) brush.Dispose();
        if (backdrop != null) backdrop.Dispose();
        if (target != null) target.Dispose();
        if (compositor != null) compositor.Dispose();
        if (queue != IntPtr.Zero) Marshal.Release(queue);
        base.OnFormClosed(e);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        bool test = Array.IndexOf(args, "--measure") >= 0;
        using (var pattern = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(760, 480), BackColor = Color.White })
        using (var lab = new BlurLab(test))
        {
            pattern.Paint += delegate(object sender, PaintEventArgs e)
            {
                for (int x = 0; x < pattern.Width; x += 96) e.Graphics.FillRectangle(Brushes.Black, x, 0, 48, pattern.Height);
            };
            if (test) { pattern.Show(); lab.Owner = pattern; }
            Application.Run(lab);
        }
    }
}
