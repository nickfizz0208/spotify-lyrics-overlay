using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Run in an isolated Windows desktop against the verified release binary.
// OpenSettings uses the test player so no user settings are written.
internal static class PublishedGlass
{
    private const BindingFlags Member = BindingFlags.Instance | BindingFlags.NonPublic;
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd,
        int attribute, out Rectangle edges, int size);

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    private static void Settle()
    {
        var timer = Stopwatch.StartNew();
        do { Application.DoEvents(); System.Threading.Thread.Sleep(15); } while (timer.ElapsedMilliseconds < 800);
    }

    private static Control Find(Control root, string title)
    {
        foreach (Control child in root.Controls)
        {
            var field = child.GetType().GetField("Title", Member);
            if (field != null && title.Equals(field.GetValue(child)))
                return (Control)child.GetType().GetField("Control", Member).GetValue(child);
            var found = Find(child, title);
            if (found != null) return found;
        }
        return null;
    }

    private static void Choose(Control selector, int index)
    {
        if (selector == null || !selector.Enabled) throw new Exception("Missing or disabled selector");
        selector.GetType().GetMethod("Choose", Member).Invoke(selector, new object[] { index });
        Settle();
        if ((int)selector.GetType().GetProperty("Selected", Member).GetValue(selector, null) != index)
            throw new Exception("Selection failed");
    }

    private static Bitmap Frame(Form window, Form foreground)
    {
        foreground.Activate();
        Settle();
        if (GetForegroundWindow() != foreground.Handle) throw new Exception("Cannot verify foreground");
        Rectangle edges; // Native RECT holds right/bottom in the last two fields.
        Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(window.Handle, 9, out edges, 16));
        var area = Rectangle.FromLTRB(edges.X, edges.Y, edges.Width, edges.Height);
        if (!Screen.PrimaryScreen.Bounds.Contains(area)) throw new Exception("Frame outside screen");
        DwmFlush();
        Console.WriteLine("Frame area {0}, client {1}, window {2}", area, window.RectangleToScreen(window.ClientRectangle), window.Bounds);
        if (foreground != window && foreground.Bounds.IntersectsWith(area))
            throw new Exception("Focus helper overlaps settings: " + foreground.Bounds);
        foreach (Point sample in new[] { new Point(area.Left+16,area.Top), new Point(area.Right-1,area.Bottom-125), new Point(area.Left+400,area.Top+5) })
            if (GetAncestor(WindowFromPoint(sample), 2) != window.Handle)
                throw new Exception("Frame sample obstructed at " + sample);
        var image = new Bitmap(area.Width, area.Height);
        using (var g = Graphics.FromImage(image)) g.CopyFromScreen(area.Location, Point.Empty, image.Size);
        return image;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var app = Assembly.LoadFrom(args[0]);
            var type = app.GetType("Overlay", true);
            using (var panel = new Form { FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual, Bounds = Screen.PrimaryScreen.WorkingArea, BackColor = Color.White })
            using (var player = (Form)Activator.CreateInstance(type, Member, null,
                new object[] { new IntPtr(1), new string[0], null }, null))
            {
                PaintEventHandler stripes = delegate(object sender, PaintEventArgs e)
                {
                    for (int x = 0; x < panel.Width; x += 96)
                        e.Graphics.FillRectangle(Brushes.Black, x, 0, 48, panel.Height);
                };
                panel.Paint += stripes;
                panel.Show();
                using (var window = (Form)type.GetMethod("OpenSettings", Member).Invoke(player, null))
                {
                    window.Location = new Point(panel.Left + 20, panel.Top + 40);
                    window.Activate();
                    Settle();
                    Choose(Find(window, "毛玻璃透明度"), 4);
                    var blur = Find(window, "毛玻璃模糊度");
                    double previous = double.MaxValue;
                    for (int i = 0; i < 4; i++)
                    {
                        Choose(blur, i);
                        using (var line = new Bitmap(384, 1))
                        {
                            using (var g = Graphics.FromImage(line))
                                g.CopyFromScreen(window.PointToScreen(new Point(320, 16)), Point.Empty, line.Size);
                            var values = Enumerable.Range(0, 384).Select(x => (double)line.GetPixel(x, 0).G).ToArray();
                            double mean = values.Average();
                            double sd = Math.Sqrt(values.Average(v => (v - mean) * (v - mean)));
                            Console.WriteLine("Published blur {0} deviation {1:F2}", i, sd);
                            if (previous - sd <= 1 || (i == 0 && sd <= 3)) throw new Exception("Indistinct blur levels");
                            previous = sd;
                        }
                    }
                    Console.WriteLine("PASS four selectable blur levels in " + app.GetName().Version);
                    // Isolate frame colour from the high-contrast input used for blur.
                    // Keep both sizes clear of the focus helper and taskbar.
                    panel.Paint -= stripes;
                    panel.BackColor = Color.FromArgb(58, 96, 139);
                    panel.Refresh();

                    Choose(blur, 1);
                    Choose(Find(window, "毛玻璃透明度"), 2);
                    using (var other = new Form { FormBorderStyle = FormBorderStyle.None,
                        StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(panel.Left, panel.Top, 12, 12) })
                    {
                        other.Show();
                        int failures = 0;
                        foreach (var bounds in new[] { window.Bounds, new Rectangle(panel.Left+20, panel.Top+40,780,520) })
                        {
                            window.Bounds = bounds;
                            Settle();
                            using (var a = Frame(window, window))
                            using (var b = Frame(window, other))
                            {
                                if (a.Size != b.Size) throw new Exception("Unexpected frame size");
                                int changes = 0, bright = 0;
                                for (int y = 0; y < a.Height; y++)
                                for (int x = 0; x < a.Width; x++)
                                {
                                    if (!((x >= 16 && x < a.Width - 16 && (y < 9 || y == a.Height - 1)) ||
                                        (y >= 16 && y < a.Height - 16 && (x == 0 || x == a.Width - 1)))) continue;
                                    var p = a.GetPixel(x,y);
                                    var q = b.GetPixel(x,y);
                                    if (p.GetBrightness() > .8f || q.GetBrightness() > .8f) bright++;
                                    if (Math.Abs(p.R-q.R) > 3 || Math.Abs(p.G-q.G) > 3 || Math.Abs(p.B-q.B) > 3)
                                    {
                                        if (changes < 4) Console.WriteLine("Frame mismatch at {0},{1}: {2} vs {3}", x, y, p, q);
                                        changes++;
                                    }
                                }
                                Console.WriteLine("Frame changes {0}, bright pixels {1}", changes, bright);
                                failures += changes + bright;
                            }
                        }
                        if (failures != 0) throw new Exception("Frame mismatch");
                        Console.WriteLine("PASS published frame stays dark on focus loss");
                    }
                    window.Close();
                }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
