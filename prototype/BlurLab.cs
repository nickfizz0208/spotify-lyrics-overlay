using System;
using System.Diagnostics;
using System.Linq;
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
    private readonly float[] levels = UiTheme.BlurRadii;
    private int selected;
    private IntPtr queue;
    private Compositor compositor;
    private DesktopWindowTarget target;
    private SpriteVisual sprite;
    private CompositionBackdropBrush backdrop;
    private readonly CompositionEffectBrush[] brushes = new CompositionEffectBrush[4];
    private InkLayer labels = new InkLayer();
    private readonly bool measure;
    private bool composition, ready;
    private bool hideInk;
    // The visual must see the desktop, not WinForms' opaque redirection surface.
    private bool direct = SettingsGlass.Available();
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            if (direct) p.ExStyle |= 0x00200000; // WS_EX_NOREDIRECTIONBITMAP
            return p;
        }
    }
    protected override void OnPaintBackground(PaintEventArgs e) { if (!direct) base.OnPaintBackground(e); }
    protected override void OnPaint(PaintEventArgs e) { if (!direct) base.OnPaint(e); }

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
            if (composition && ready && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D4) SelectLevel(e.KeyValue - 49);
        };
    }

    private static void Dimensions(Visual visual, string name, params object[] values)
    {
        var property = typeof(Visual).GetProperty(name);
        property.SetValue(visual, Activator.CreateInstance(property.PropertyType, values), null);
    }

    private void Connect()
    {
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new Options { Size = 12, ThreadType = 2, Apartment = 2 }, out queue));
        int on = 1;
        int hr = DwmSetWindowAttribute(Handle, 17, ref on, 4);
        Console.WriteLine("PROBE host flag HRESULT 0x{0:X8}, attempting brush regardless", hr);
        if (hr < 0) Console.WriteLine("PROBE host policy " + SettingsGlass.EnableHost(Handle));
        compositor = new Compositor();
        target = ((IDesktop)(object)compositor).CreateDesktopWindowTarget(Handle, false);
        backdrop = compositor.CreateBackdropBrush();
        sprite = compositor.CreateSpriteVisual();
        // Avoid a dependency on a particular projection of Windows.Foundation.Numerics.
        Dimensions(sprite, "Size", (float)ClientSize.Width, (float)ClientSize.Height);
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

    private void RestoreWinForms()
    {
        if (target != null)
        {
            target.Root = null;
            target.Dispose();
            target = null;
        }
        if (!direct) return;
        // Owned layered windows must follow the new HWND. Don't retain the
        // native owner or cached position of a hidden layer across recreation.
        bool restoreLabels = labels.IsHandleCreated;
        labels.Dispose();
        labels = new InkLayer();
        direct = false;
        StartPosition = FormStartPosition.Manual;
        RecreateHandle();
        if (restoreLabels)
        {
            labels.Bounds = RectangleToScreen(ClientRectangle);
            labels.Show(this);
            labels.Location = PointToScreen(Point.Empty);
        }
    }

    private void Fallback(bool available)
    {
        composition = false;
        RestoreWinForms();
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
        if (!hideInk) DrawInk(g);
    }

    private void DrawInk(Graphics g)
    {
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
            try { Console.WriteLine("PROBE advanced effects " + new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled); }
            catch (Exception ex) { Console.WriteLine("PROBE advanced effects unavailable " + ex.GetType().Name); }
            bool available = direct && SettingsGlass.Available();
            Console.WriteLine("PROBE acrylic eligible {0}", available);
            if (available)
            {
                try { Connect(); }
                catch (Exception ex) { Console.WriteLine("PROBE composition failed " + ex); Fallback(true); }
            }
            else Fallback(false);
            labels.Bounds = RectangleToScreen(ClientRectangle);
            labels.Show(this);
            SelectLevel(0);
            await Task.Delay(350);
            await Measure();
            if (measure)
            {
                labels.Hide();
                Hide();
                await CaptionTest(Owner);
                Close();
            }
            else
            {
                var pattern = Owner;
                Owner = null;
                pattern.Hide();
                ready = true;
                Activate();
            }
        }
        catch (Exception ex) { Console.WriteLine("PROBE failed " + ex); Environment.ExitCode = 1; Close(); }
    }

    private static Bitmap CaptureHeading(Control control, Size size)
    {
        var result = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(result))
            g.CopyFromScreen(control.PointToScreen(Point.Empty), Point.Empty, size);
        return result;
    }

    // Compare the real settings heading against one pass over its blank background.
    private static async Task CheckHeading(SettingsWindow window)
    {
        var heading = window.Content.Controls.Cast<Control>().SelectMany(c => c.Controls.Cast<Control>())
            .OfType<Label>().Single(l => l.Text == "外觀");
        string text = heading.Text;
        var size = new Size(112, heading.Height);
        heading.Text = "";
        heading.Refresh();
        await Task.Delay(250);
        DwmFlush();
        using (var reference = CaptureHeading(heading, size))
        {
            heading.Text = text;
            heading.Refresh();
            await Task.Delay(250);
            DwmFlush();
            using (var actual = CaptureHeading(heading, size))
            using (var mask = new Bitmap(size.Width, size.Height))
            {
                using (var device = heading.CreateGraphics())
                {
                    mask.SetResolution(device.DpiX, device.DpiY);
                    reference.SetResolution(device.DpiX, device.DpiY);
                }
                foreach (var image in new[] { reference, mask })
                    using (var g = Graphics.FromImage(image))
                        SettingsGlass.DrawInk(g, text, heading.Font, heading.ClientRectangle, heading.ForeColor, TextFormatFlags.EndEllipsis);
                CompareInk(actual, reference, mask, "integrated");
            }
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute,
        out Native.Rect bounds, int size);

    private static async Task<Bitmap> FocusFrame(SettingsWindow window, Form foreground, string name)
    {
        foreground.Activate();
        await Task.Delay(850);
        DwmFlush();
        if (GetForegroundWindow() != foreground.Handle || !window.BlurActive)
            throw new InvalidOperationException("Unexpected foreground or glass state for " + name);
        Native.Rect rect;
        Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(window.Handle, 9, out rect, Marshal.SizeOf(typeof(Native.Rect))));
        var area = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (!Screen.PrimaryScreen.Bounds.Contains(area) || (foreground != window && foreground.Bounds.IntersectsWith(area)))
            throw new InvalidOperationException("Frame is not fully visible");
        var image = new Bitmap(area.Width, area.Height);
        using (var g = Graphics.FromImage(image))
            g.CopyFromScreen(area.Location, Point.Empty, area.Size);
        image.Save(name + ".png", System.Drawing.Imaging.ImageFormat.Png);
        Console.WriteLine("FOCUS {0} foreground={1} visible={2} window={3} client={4}",
            name, foreground == window ? "settings" : "other", area, window.Bounds, window.RectangleToScreen(window.ClientRectangle));
        return image;
    }

    private static async Task FocusTest(SettingsWindow window, Form panel)
    {
        panel.Tag = Color.FromArgb(58, 96, 139);
        panel.Refresh();
        using (var other = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None,
            Bounds = new Rectangle(panel.Left, panel.Top, 12, 12), ShowInTaskbar = false })
        {
            other.Show();
            using (var active = await FocusFrame(window, window, "active"))
            using (var inactive = await FocusFrame(window, other, "inactive"))
            {
                if (active.Size != inactive.Size) throw new InvalidOperationException("Focus resized the window");
                int w = active.Width, h = active.Height;
                int failed = 0;
                for (int side = 0; side < 4; side++)
                {
                    int length = side < 2 ? w : h;
                    int changed = 0, white = 0;
                    for (int i = 16; i < length - 16; i++)
                    {
                        int x = side < 2 ? i : (side == 2 ? 0 : w - 1);
                        int y = side >= 2 ? i : (side == 0 ? 0 : h - 1);
                        Color a = active.GetPixel(x, y), b = inactive.GetPixel(x, y);
                        if (Math.Abs(a.R - b.R) > 3 || Math.Abs(a.G - b.G) > 3 || Math.Abs(a.B - b.B) > 3) changed++;
                        if (a.GetBrightness() > 0.8f || b.GetBrightness() > 0.8f) white++;
                    }
                    Console.WriteLine("FOCUS side {0} changed {1} white {2} count {3}", side, changed, white, length - 32);
                    failed += changed + white;
                }
                for (int y = 1; y < 9; y++)
                {
                    Color a = active.GetPixel(w / 2, y), b = inactive.GetPixel(w / 2, y);
                    Console.WriteLine("FOCUS top {0} green {1}/{2}", y, a.G, b.G);
                    for (int x = 16; x < w - 16; x++)
                    {
                        var c = active.GetPixel(x, y);
                        var d = inactive.GetPixel(x, y);
                        if (c.GetBrightness() > .8f || d.GetBrightness() > .8f ||
                            c.GetBrightness() < .02f || d.GetBrightness() < .02f ||
                            Math.Abs(c.GetBrightness() - d.GetBrightness()) > .02f) failed++;
                    }
                }
                if (failed > 0) throw new InvalidOperationException("Frame changes on deactivation");
            }
        }
        window.Activate();
        await Task.Delay(350);
    }

    // Run the actual settings form with a fake player, no saved settings.
    private static async Task CaptionTest(Form panel)
    {
        panel.Bounds = Screen.PrimaryScreen.WorkingArea;
        using (var overlay = new Overlay(new IntPtr(1), new string[0], new SyncedLyrics((t, ct) => null, key => null)))
        using (var window = overlay.OpenSettings())
        {
            window.Location = new Point(panel.Left + 20, panel.Top + 40);
            window.Activate();
            Console.WriteLine("PROBE OS transparency preference {0}", Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", "unspecified"));
            // Avoid measuring the startup transition or the previous test scene.
            panel.Tag = Color.Black;
            panel.Refresh();
            await Task.Delay(1500);
            DwmFlush();
            if (Environment.GetEnvironmentVariable("BLUR_FOCUS_TEST") == "1") await FocusTest(window, panel);
            var appearance = window.Content.Controls.OfType<SettingsWindow.Card>().First();
            var blur = (SettingsWindow.Segmented)appearance.Rows.Single(r => r.Title == "毛玻璃模糊度").Control;
            ((SettingsWindow.Segmented)appearance.Rows.Single(r => r.Title == "毛玻璃透明度").Control).Choose(4);
            panel.Tag = null;
            panel.Refresh();
            Console.WriteLine("PROBE integrated active " + window.BlurActive);
            double previous = double.MaxValue;
            bool distinct = window.BlurActive;
            for (int b = 0; b < 4; b++)
            {
                blur.Choose(b);
                await Task.Delay(500);
                DwmFlush();
                using (var pixels = new Bitmap(384, 120))
                {
                    using (var g = Graphics.FromImage(pixels))
                        g.CopyFromScreen(window.PointToScreen(new Point(320, 0)), Point.Empty, pixels.Size);
                    foreach (int y in new[] { 4, 16, 42 })
                    {
                        double mean = Enumerable.Range(0, 384).Average(x => (double)pixels.GetPixel(x, y).G);
                        double sd = Math.Sqrt(Enumerable.Range(0, 384).Average(x => Math.Pow(pixels.GetPixel(x, y).G - mean, 2)));
                        if (y == 4)
                        {
                            distinct &= previous - sd > 1 && (b != 0 || sd > 3);
                            previous = sd;
                        }
                        else distinct &= Math.Abs(sd - previous) < 1;
                        Console.WriteLine("PROBE integrated {0} y={1} mean {2:F2} deviation {3:F2}", b, y, mean, sd);
                    }
                }
                await CheckHeading(window);
            }
            Console.WriteLine("PROBE integrated four levels " + distinct);
            RequireInCI(distinct, "four distinct settings blur levels");
            await Moves(window, "integrated");
            double lastDelta = -10;
            foreach (int opacity in UiTheme.Levels)
            {
                var selector = window.Content.Controls.OfType<SettingsWindow.Card>().First().Rows.Single(r => r.Title == "毛玻璃透明度");
                ((SettingsWindow.Segmented)selector.Control).Choose(Array.IndexOf(UiTheme.Levels, opacity));
                window.Refresh();
                await Task.Delay(450);
                double[] means = new double[3];
                for (int i = 0; i < 3; i++)
                {
                    panel.Tag = i == 1 ? Color.White : Color.Black;
                    panel.Refresh();
                    await Task.Delay(650);
                    DwmFlush();
                    var p = window.PointToScreen(new Point(window.ClientSize.Width / 2 - 32,
                        window.Content.Top == 0 ? -SystemInformation.CaptionHeight / 2 : window.Content.Top / 2));
                    using (var patch = new Bitmap(64, 4))
                    {
                        using (var g = Graphics.FromImage(patch))
                            g.CopyFromScreen(p, Point.Empty, patch.Size);
                        for (int x = 0; x < 64; x++) means[i] += patch.GetPixel(x, 2).G / 64.0;
                    }
                }
                double delta = means[1] - Math.Max(means[0], means[2]);
                bool stable = Math.Abs(means[0] - means[2]) <= 3;
                Console.WriteLine("PROBE tint {0} background response {1}", opacity, !stable ? "inconclusive" :
                    (delta > 3 ? "detected" : "flat"));
                RequireInCI(stable && (opacity == 100 ? Math.Abs(delta) <= 3 : delta > lastDelta + 3),
                    "independent settings tint " + opacity);
                lastDelta = delta;
                Console.WriteLine("PROBE caption " + opacity + " active={0} black/white/black {1:F1}/{2:F1}/{3:F1}, client inset {4}",
                    window.GlassActive, means[0], means[1], means[2], window.Content.Top);
            }
            window.Close();
            overlay.Close();
        }
    }

    // Only sample rectangles inside the synthetic test scene.
    private async Task<Bitmap> Sample(Rectangle rect)
    {
        await Task.Delay(240);
        DwmFlush();
        var bitmap = new Bitmap(rect.Width, rect.Height);
        using (var g = Graphics.FromImage(bitmap))
            g.CopyFromScreen(PointToScreen(rect.Location), Point.Empty, rect.Size);
        return bitmap;
    }

    private async Task<double> Pattern(string name, bool meanOnly = false)
    {
        using (var sample = await Sample(new Rectangle(68, 190, 384, 24)))
        {
            double sum = 0, squares = 0;
            for (int x = 0; x < sample.Width; x++)
            {
                int value = sample.GetPixel(x, 12).G;
                sum += value;
                squares += value * value;
            }
            double mean = sum / sample.Width;
            double sd = Math.Sqrt(Math.Max(0, squares / sample.Width - mean * mean));
            Console.WriteLine("PROBE {0} mean {1:F2} deviation {2:F2}", name, mean, sd);
            return meanOnly ? mean : sd;
        }
    }

    // Compare the displayed text to one source-over pass on a copy of the
    // same background. A second glyph, opaque surround or lost alpha changes pixels.
    private async Task CheckInk()
    {
        var rect = new Rectangle(0, 0, 480, 112);
        hideInk = true;
        SelectLevel(selected);
        using (var reference = await Sample(rect))
        {
            hideInk = false;
            SelectLevel(selected);
            using (var actual = await Sample(rect))
            using (var mask = new Bitmap(rect.Width, rect.Height))
            {
                using (var g = Graphics.FromImage(mask)) DrawInk(g);
                using (var g = Graphics.FromImage(reference)) DrawInk(g);
                CompareInk(actual, reference, mask, "lab");
            }
        }
    }

    private static void RequireInCI(bool result, string description)
    {
        if (!result && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            throw new InvalidOperationException(description);
    }

    private static void CompareInk(Bitmap actual, Bitmap reference, Bitmap mask, string route)
    {
        int edges = 0, mismatch = 0, halos = 0;
        for (int y = 0; y < actual.Height; y++)
            for (int x = 0; x < actual.Width; x++)
            {
                var a = actual.GetPixel(x, y);
                var b = reference.GetPixel(x, y);
                int alpha = mask.GetPixel(x, y).A;
                int error = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
                if (alpha == 0 && error > 8) halos++;
                if (alpha > 0 && alpha < 255)
                {
                    edges++;
                    if (error > 8) mismatch++;
                }
            }
        Console.WriteLine("PROBE " + route + " ink edge mismatches {0}/{1}, outside changes {2}", mismatch, edges, halos);
        if (route == "integrated") RequireInCI(edges > 0 && mismatch == 0 && halos == 0, "settings heading pixels");
    }

    private async Task<bool> Sweep(string route, CompositionBrush source)
    {
        foreach (var brush in brushes) brush.SetSourceParameter("Backdrop", source);
        double previous = double.MaxValue;
        bool distinct = true;
        for (int i = 0; i < brushes.Length; i++)
        {
            SelectLevel(i);
            double sd = await Pattern(route + " level " + (i + 1));
            distinct &= previous - sd > 1 && (i != 0 || sd > 3);
            previous = sd;
        }
        Console.WriteLine("PROBE {0} levels {1}", route, distinct ? "distinct" : "NOT verified");
        return distinct;
    }

    // Drive the SAME effect brushes with known in-window pixels, independent of the
    // desktop. Never use the control as a substitute for desktop blur.
    private async Task ControlScene()
    {
        using (var group = compositor.CreateContainerVisual())
        using (var black = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0)))
        using (var white = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255)))
        using (var local = compositor.CreateBackdropBrush())
        {
            var strips = new System.Collections.Generic.List<SpriteVisual>();
            target.Root = null;
            try
            {
                Dimensions(group, "Size", (float)ClientSize.Width, (float)ClientSize.Height);
                for (int x = 0; x < ClientSize.Width; x += 48)
                {
                    var stripe = compositor.CreateSpriteVisual();
                    strips.Add(stripe);
                    Dimensions(stripe, "Size", 48f, (float)ClientSize.Height);
                    Dimensions(stripe, "Offset", (float)x, 0f, 0f);
                    stripe.Brush = x % 96 == 0 ? black : white;
                    group.Children.InsertAtTop(stripe);
                }
                target.Root = group;
                double reference = await Pattern("control direct");
                sprite.Brush = local;
                group.Children.InsertAtTop(sprite);
                double raw = await Pattern("control unfiltered");
                bool distinct = await Sweep("control", local);
                Console.WriteLine("PROBE effect control " +
                    (reference > 40 && raw > 40 && distinct ? "PASS" : "INCONCLUSIVE"));
                await CheckInk();
            }
            finally
            {
                target.Root = null;
                group.Children.RemoveAll();
                foreach (var brush in brushes) brush.SetSourceParameter("Backdrop", backdrop);
                sprite.Brush = backdrop;
                foreach (var strip in strips) strip.Dispose();
            }
        }
    }

    // Reject a constant fill, stale frame or static pattern even if an API
    // reports success. Only change our own synthetic panel, never the desktop.
    private async Task<bool> Responds(Form pattern, string route)
    {
        var colors = new[] { Color.Black, Color.White, Color.Black };
        var means = new double[3];
        try
        {
            for (int i = 0; i < colors.Length; i++)
            {
                pattern.Tag = colors[i];
                pattern.Refresh();
                means[i] = await Pattern(route + " behind " + colors[i].Name, true);
            }
        }
        finally
        {
            pattern.Tag = null;
            pattern.Refresh();
        }
        return Math.Abs(means[0] - means[2]) <= 3 && means[1] > Math.Max(means[0], means[2]) + 3;
    }

    private async Task<bool> TestSource(Form pattern, string route, CompositionBrush input)
    {
        sprite.Brush = input;
        double raw = await Pattern(route + " raw stripes");
        bool distinct = await Sweep(route, input);
        // Verify the actual filtered output, not just the raw source.
        sprite.Brush = brushes[0];
        bool reacts = await Responds(pattern, route);
        bool ok = raw > 3 && distinct && reacts;
        Console.WriteLine("PROBE {0} output {1}", route, ok ? "PASS" : "NOT verified");
        SelectLevel(0);
        return ok;
    }

    private async Task Measure()
    {
        bool separated = false;
        if (composition)
        {
            separated = await TestSource(Owner, "desktop visual", backdrop);
            if (!separated && SettingsGlass.EnableHost(Handle))
                separated = await TestSource(Owner, "desktop visual policy", backdrop);
        }
        Console.WriteLine("PROBE desktop result " + (separated ? "distinct" : "NOT verified"));
        if (!measure)
        {
            if (composition && !separated) Fallback(true);
            SelectLevel(0);
            return;
        }
        if (separated)
        {
            for (int i = 0; i < levels.Length; i++)
            {
                Console.WriteLine("PROBE desktop ink level " + (i + 1));
                SelectLevel(i);
                await CheckInk();
            }
            await Moves(this, "composition");
        }
        if (composition)
        {
            // Keep the in-window reference on a regular redirected surface.
            // It must not affect the interactive desktop measurement above.
            RestoreWinForms();
            await Task.Delay(350);
            labels.Location = PointToScreen(Point.Empty);
            target = ((IDesktop)(object)compositor).CreateDesktopWindowTarget(Handle, true);
            SelectLevel(0);
            await ControlScene();
            Fallback(true);
        }
        SelectLevel(0);
        await Task.Delay(350);
        Console.WriteLine("PROBE fallback label visible={0} aligned={1}", labels.Visible, labels.Bounds == RectangleToScreen(ClientRectangle));
        await Pattern("fallback");
        await CheckInk();
        await Moves(this, "fallback");
    }

    // Optional WDDM counters, scoped to this process and its desktop compositor.
    // Missing counters are not evidence that the GPU was idle.
    private static PerformanceCounter[] GpuCounters(Process process)
    {
        var counters = new System.Collections.Generic.List<PerformanceCounter>();
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Engine")) return counters.ToArray();
            var ids = new System.Collections.Generic.List<int> { process.Id };
            foreach (var dwm in Process.GetProcessesByName("dwm"))
                using (dwm) { if (dwm.SessionId == process.SessionId) ids.Add(dwm.Id); }
            foreach (var name in new PerformanceCounterCategory("GPU Engine").GetInstanceNames())
            {
                if (!ids.Any(id => name.StartsWith("pid_" + id + "_", StringComparison.Ordinal))) continue;
                var c = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                counters.Add(c);
                c.NextValue();
            }
            return counters.ToArray();
        }
        catch (Exception ex)
        {
            foreach (var counter in counters) counter.Dispose();
            Console.WriteLine("PROBE counter setup unavailable " + ex.GetType().Name);
            return new PerformanceCounter[0];
        }
    }

    private static async Task Moves(Form window, string route)
    {
        using (var process = Process.GetCurrentProcess())
        {
            var gpu = GpuCounters(process);
            var cpu = process.TotalProcessorTime;
            var elapsed = Stopwatch.StartNew();
            long worst = 0;
            int origin = window.Left;
            for (int i = 0; i < 60; i++)
            {
                long start = elapsed.ElapsedMilliseconds;
                window.Left = origin + (i <= 30 ? i : 60 - i);
                DwmFlush();
                await Task.Delay(16);
                worst = Math.Max(worst, elapsed.ElapsedMilliseconds - start);
            }
            Console.WriteLine("PROBE {0}, 60 moves, wall {1} ms, CPU {2:F0} ms, max step {3} ms incl 16ms timer",
                route, elapsed.ElapsedMilliseconds, (process.TotalProcessorTime - cpu).TotalMilliseconds, worst);
            try
            {
                if (gpu.Length == 0) Console.WriteLine("PROBE GPU unavailable");
                else Console.WriteLine("PROBE highest mean GPU engine (app or DWM) {0:F2}%", gpu.Max(c => c.NextValue()));
            }
            catch (Exception ex) { Console.WriteLine("PROBE GPU unavailable " + ex.GetType().Name); }
            finally { foreach (var c in gpu) c.Dispose(); }
        }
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
                if (pattern.Tag is Color) { e.Graphics.Clear((Color)pattern.Tag); return; }
                for (int x = 0; x < pattern.Width; x += 96) e.Graphics.FillRectangle(Brushes.Black, x, 0, 48, pattern.Height);
            };
            pattern.Show(); lab.Owner = pattern;
            Application.Run(lab);
        }
    }
}
