using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using RegionId = PlacementGuide.DragRegion;

internal static partial class OverlayUpdateTests
{
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr flags, IntPtr coordinates);

    private static Point Midpoint(Rectangle area)
    {
        return new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
    }

    // Send mouse input to just the test guide, without moving the desktop cursor.
    private static void Mouse(PlacementGuide guide, int message, Point point)
    {
        SendMessage(guide.Handle, message, message == 0x202 ? IntPtr.Zero : new IntPtr(1),
            new IntPtr((point.X & 65535) | (point.Y << 16)));
    }

    private static void ClickGuide(PlacementGuide guide, RegionId button)
    {
        var point = Midpoint(guide.ButtonArea(button));
        Assert(guide.RegionAt(point) == button, "toolbar hit test for " + button);
        Mouse(guide, 0x201, point);
        Mouse(guide, 0x202, point);
    }

    private static void DragGuide(PlacementGuide guide, Point start, int dx, int dy)
    {
        var end = guide.PointToScreen(new Point(start.X + dx, start.Y + dy));
        Mouse(guide, 0x201, start);
        Mouse(guide, 0x200, guide.PointToClient(end));
        Mouse(guide, 0x202, guide.PointToClient(end));
    }

    private static async Task EditGuide(Overlay overlay, SyncedLyrics engine, bool accept)
    {
        await Task.Delay(100);
        var guide = Application.OpenForms.OfType<PlacementGuide>().Single();
        try
        {
            var original = guide.Target;
            Assert(guide.SurfaceReady && guide.Visible && !guide.Frame.IntersectsWith(guide.Toolbar) && guide.Target == overlay.Bounds,
                "the editing toolbar has its own space outside the overlay");
            ClickGuide(guide, RegionId.AlignLeft);
            Assert(!engine.Centered && !guide.Centered, "preview alignment immediately without committing");
            ClickGuide(guide, RegionId.Rows5);
            Assert(engine.RowCount == 5 && guide.RowCount == 5, "one click previews five-line mode");
            ClickGuide(guide, RegionId.Rows1);
            Assert(engine.Single && guide.RowCount == 1, "one click previews single-line mode");
            ClickGuide(guide, RegionId.Translate);
            Assert(guide.Translated && engine.Translation == SyncedLyrics.ExistingTranslation,
                "one click previews existing translations without asking for online consent");
            ClickGuide(guide, RegionId.Rows3);
            Assert(engine.RowCount == 3, "one click returns to three lines");
            ClickGuide(guide, RegionId.Rows1);
            var handle = new Point(guide.Toolbar.Left + 20, Midpoint(guide.Toolbar).Y);
            DragGuide(guide, handle, 12, 9);
            Assert(guide.Target.Left == original.Left + 12 && guide.Target.Top == original.Top + 9,
                "move via the toolbar grip without changing the lyric area");
            DragGuide(guide, new Point(guide.Frame.Right, guide.Frame.Bottom), 28, 22);
            Assert(guide.Target.Size == new Size(original.Width + 28, original.Height + 22) &&
                guide.Target == overlay.Bounds, "corner resizing previews the new size in the overlay");
            ClickGuide(guide, accept ? RegionId.Apply : RegionId.Cancel);
            Assert(guide.DialogResult == (accept ? DialogResult.OK : DialogResult.Cancel),
                "the toolbar returns the requested dialog result");
        }
        finally
        {
            // WinForms processes the result after this callback returns.
            if (guide.DialogResult == DialogResult.None) guide.DialogResult = DialogResult.Cancel;
        }
    }

    private static void CheckPlacement()
    {
        var min = new Size(300, 150);
        var screen = new Rectangle(0, 0, 1920, 1080);
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            using (var guide = new PlacementGuide(new Rectangle(0, 0, 300, 150), min, true))
            {
                guide.Arrange(screen, dpi);
                var bar = guide.Toolbar;
                bar.Offset(guide.Location);
                Assert(screen.Contains(bar) && !bar.IntersectsWith(guide.Target) && bar.Top > guide.Target.Bottom,
                    "toolbar moves below the lyrics at the top of the screen at " + dpi + " DPI");
                Assert(guide.RegionAt(Midpoint(guide.ButtonArea(RegionId.AlignCenter))) == RegionId.AlignCenter &&
                    guide.RegionAt(Midpoint(guide.ButtonArea(RegionId.Rows1))) == RegionId.Rows1 &&
                    guide.RegionAt(Midpoint(guide.ButtonArea(RegionId.Rows5))) == RegionId.Rows5 &&
                    !guide.ButtonArea(RegionId.Rows5).IntersectsWith(guide.ButtonArea(RegionId.Translate)) &&
                    guide.RegionAt(Midpoint(guide.ButtonArea(RegionId.Translate))) == RegionId.Translate &&
                    guide.RegionAt(Midpoint(guide.ButtonArea(RegionId.Apply))) == RegionId.Apply &&
                    !guide.ButtonArea(RegionId.Translate).IntersectsWith(guide.ButtonArea(RegionId.Cancel)) &&
                    guide.Toolbar.Contains(guide.ButtonArea(RegionId.Apply)),
                    "the paint and hit areas agree at " + dpi + " DPI");
                var r = guide.Frame;
                Assert(guide.RegionAt(new Point(r.Left, r.Top)) == (RegionId.Left | RegionId.Top) &&
                    guide.RegionAt(new Point(r.Left, r.Top + 60)) == RegionId.Left &&
                    guide.RegionAt(Midpoint(r)) == RegionId.Move, "grab areas at " + dpi + " DPI");
            }
        }
        Assert(PlacementGuide.DraggedBounds(new Rectangle(50, 80, 400, 300), RegionId.Top | RegionId.Left,
            900, 900, min) == new Rectangle(150, 230, 300, 150), "clamp to the minimum size and pin the opposite corner");
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => SyncedLyrics.Parse("[00:00]Test\n[00:09]Next"), key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            {
                overlay.Bounds = new Rectangle(52, 130, 470, 230);
                overlay.Show();
                try
                {
                    await source.ApplyTrack(Sample("Move", 1, DateTimeOffset.UtcNow));
                    await WaitForFrame(overlay, true, "show the live frame before entering placement mode");
                    var original = overlay.Bounds;
                    foreach (bool accept in new[] { false, true })
                    {
                        Task edits = EditGuide(overlay, source, accept);
                        overlay.PlaceOverlay();
                        await edits;
                        var expected = accept ? new Rectangle(original.X + 12, original.Y + 9,
                            original.Width + 28, original.Height + 22) : original;
                        Assert(overlay.Bounds == expected && source.Centered == !accept,
                            accept ? "apply both alignment and overlay bounds" : "cancel restores both alignment and overlay bounds");
                        Assert(source.Single == accept && source.Translation == (accept ? SyncedLyrics.ExistingTranslation : 0),
                            accept ? "apply keeps the row count and translation" : "cancel restores the row count and translation");
                    }
                    var align = overlay.MenuView.Settings.DropDownItems.OfType<ToolStripMenuItem>().Single(x => x.Text == "歌詞對齊");
                    Assert(((ToolStripMenuItem)align.DropDownItems[0]).Checked &&
                        !((ToolStripMenuItem)align.DropDownItems[1]).Checked, "toolbar alignment matches the tray menu");
                    var settings = overlay.MenuView.Settings.DropDownItems.OfType<ToolStripMenuItem>().ToArray();
                    var rows = settings.Single(x => x.Text == "歌詞行數");
                    var language = settings.Single(x => x.Text == "繁中翻譯");
                    Assert(((ToolStripMenuItem)rows.DropDownItems[0]).Checked && !((ToolStripMenuItem)rows.DropDownItems[1]).Checked &&
                        ((ToolStripMenuItem)language.DropDownItems[1]).Checked && !((ToolStripMenuItem)language.DropDownItems[0]).Checked,
                        "toolbar row count and translation match the tray menu");
                }
                finally { overlay.Close(); }
            }
        });
    }

    private static List<Rectangle> ReadBands(Bitmap image, int minimumAlpha = 60)
    {
        var bands = new List<Rectangle>();
        for (int y = 0; y < image.Height; y++)
        {
            int left = image.Width, right = -1;
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).A < minimumAlpha) continue;
                left = Math.Min(x, left);
                right = x;
            }
            if (right < left) continue;
            var row = new Rectangle(left, y, right - left + 1, 1);
            if (bands.Count == 0 || y - bands.Last().Bottom >= 4) bands.Add(row);
            else bands[bands.Count - 1] = Rectangle.Union(bands.Last(), row);
        }
        return bands;
    }

    private static void CheckAlignment()
    {
        var rows = SyncedLyrics.Parse("[00:00]We meet at dawn\n[00:04]We follow the river through the city\n[00:10]The road is quiet");
        rows[1].Chinese = "我們沿著河流穿過城市";
        var engine = new SyncedLyrics((track, token) => rows, key => null);
        var now = DateTimeOffset.UtcNow;
        var trackSample = Sample("Layout", 5, now);
        engine.Remember(trackSample.Key, rows, now.UtcDateTime);
        engine.ApplyTrack(trackSample).GetAwaiter().GetResult();
        var size = new Size(690, 308);
        foreach (bool centered in new[] { false, true })
        foreach (bool single in new[] { false, true })
        foreach (int translation in new[] { 0, 1 })
        {
            engine.Single = single;
            engine.Centered = centered;
            engine.Translation = translation;
            using (var mask = engine.Render(size, 1))
            {
                var bands = ReadBands(mask);
                Rectangle area = LyricsFrame.Fit(size, mask, 1, true, centered);
                bool correct = bands.Count == (single ? 1 : 3) + translation;
                foreach (var band in bands)
                {
                    int position = area.Left + (centered ? Midpoint(band).X : band.Left);
                    correct &= Math.Abs(position - (centered ? size.Width / 2 : 10)) <= 4;
                }
                Assert(correct, "align every visible row " + (centered ? "at center" : "on the left") +
                    " for " + (single ? "one" : "three") + " with translation mode " + translation);
                if (!single && translation == 0)
                    Assert(bands[0].Height < bands[1].Height * 0.8 && bands[2].Height < bands[1].Height * 0.8,
                        "context is smaller than the active line");
            }
        }
        engine.Single = false;
        engine.Translation = 0;
        engine.Centered = true;
        if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request") SaveGuidePreview(engine, size);
    }

    // Render the actual layer painters over a neutral test surface, without screen capture.
    private static void SaveGuidePreview(SyncedLyrics engine, Size size)
    {
        var padding = new Size(28, 26);
        using (var guide = new PlacementGuide(new Rectangle(new Point(150, 150), size), new Size(300, 150), true))
        {
            guide.Arrange(new Rectangle(0, 0, 1600, 900), 96);
            using (var image = new Bitmap(guide.Width + 2 * padding.Width, guide.Height + 2 * padding.Height))
            using (var g = Graphics.FromImage(image))
            using (var background = new LinearGradientBrush(new Rectangle(0, 0, image.Width, image.Height),
                Color.FromArgb(12, 30, 43), Color.FromArgb(54, 74, 108), 27f))
            using (var frame = engine.Render(size, 1))
            {
                g.FillRectangle(background, 0, 0, image.Width, image.Height);
                g.TranslateTransform(padding.Width, padding.Height);
                var r = LyricsFrame.Fit(size, frame, 1, true, engine.Centered);
                g.DrawImageUnscaled(frame, guide.Frame.Left + r.X, guide.Frame.Top + r.Y);
                guide.PaintGuide(g);
                image.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "placement-preview.png"), ImageFormat.Png);
            }
        }
    }
}
