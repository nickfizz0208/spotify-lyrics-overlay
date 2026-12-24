using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

internal sealed partial class PlacementGuide
{
    private const int BarWidth = 493, BarHeight = 50;
    private static readonly Color Mint = Color.FromArgb(126, 232, 190);
    private static readonly Color Ink = Color.FromArgb(243, 246, 248);
    private static readonly Color Soft = Color.FromArgb(178, 186, 195);

    // Button geometry is shared by painting and pointer hit tests, in 96 DPI units.
    private static Rectangle ButtonBox(DragRegion action)
    {
        switch (action)
        {
            case DragRegion.AlignLeft: return new Rectangle(104, 9, 35, 32);
            case DragRegion.AlignCenter: return new Rectangle(139, 9, 35, 32);
            case DragRegion.Rows1: return new Rectangle(182, 9, 35, 32);
            case DragRegion.Rows3: return new Rectangle(217, 9, 35, 32);
            case DragRegion.Rows5: return new Rectangle(252, 9, 35, 32);
            case DragRegion.Translate: return new Rectangle(295, 9, 48, 32);
            case DragRegion.Cancel: return new Rectangle(357, 9, 50, 32);
            case DragRegion.Apply: return new Rectangle(414, 9, 70, 32);
            default: return Rectangle.Empty;
        }
    }

    internal Rectangle ButtonArea(DragRegion action)
    {
        Rectangle box = ButtonBox(action);
        return Rectangle.FromLTRB(bar.Left + Px(box.Left), bar.Top + Px(box.Top),
            bar.Left + Px(box.Right), bar.Top + Px(box.Bottom));
    }

    private static GraphicsPath Rounded(RectangleF box, float radius)
    {
        var path = new GraphicsPath();
        float d = 2 * radius;
        path.AddArc(box.Left, box.Top, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void Fill(Graphics g, RectangleF box, float radius, Color color)
    {
        using (var path = Rounded(box, radius))
        using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
    }

    internal void PaintGuide(Graphics g)
    {
        var original = g.Save();
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);
        var bounds = new RectangleF(frame.X / scale, frame.Y / scale, frame.Width / scale, frame.Height / scale);
        DrawFrame(g, bounds);
        g.TranslateTransform(bar.X / scale, bar.Y / scale);
        DrawBar(g);
        g.Restore(original);
    }

    private void DrawFrame(Graphics g, RectangleF bounds)
    {
        // A nonzero alpha keeps a generous grab area without covering the game.
        using (var grab = new SolidBrush(Color.FromArgb(1, Color.Black)))
            g.FillRectangle(grab, RectangleF.Inflate(bounds, 7, 7));
        using (var path = Rounded(bounds, 10))
        using (var shadow = new Pen(Color.FromArgb(105, 4, 12, 18), 3))
        using (var edge = new Pen(Color.FromArgb(185, 217, 238, 238), 1))
        {
            g.DrawPath(shadow, path);
            g.DrawPath(edge, path);
        }
        DragRegion active = drag == DragRegion.None ? hover : drag;
        foreach (DragRegion x in new[] { DragRegion.Left, DragRegion.Right })
        {
            float px = x == DragRegion.Left ? bounds.Left : bounds.Right;
            float middleY = bounds.Top + bounds.Height / 2;
            DrawHandle(g, new RectangleF(px - 2, middleY - 11, 4, 22), active == x);
            foreach (DragRegion y in new[] { DragRegion.Top, DragRegion.Bottom })
            {
                float py = y == DragRegion.Top ? bounds.Top : bounds.Bottom;
                float middleX = bounds.Left + bounds.Width / 2;
                if (x == DragRegion.Left)
                    DrawHandle(g, new RectangleF(middleX - 11, py - 2, 22, 4), active == y);
                float cx = px + (x == DragRegion.Left ? 3 : -3);
                float cy = py + (y == DragRegion.Top ? 3 : -3);
                DrawHandle(g, new RectangleF(cx - 4, cy - 4, 8, 8), active == (x | y));
            }
        }
    }

    private static void DrawHandle(Graphics g, RectangleF box, bool active)
    {
        float radius = Math.Min(box.Width, box.Height) / 2;
        Fill(g, RectangleF.Inflate(box, 1.25f, 1.25f), radius + 1.25f, Color.FromArgb(186, 13, 23, 27));
        Fill(g, box, radius, active ? Mint : Ink);
    }

    private void DrawBar(Graphics g)
    {
        var box = new RectangleF(0, 0, BarWidth, BarHeight);
        for (int step = 6; step >= 1; step--)
        {
            RectangleF shadow = RectangleF.Inflate(box, step, step);
            shadow.Offset(0, 2);
            Fill(g, shadow, 14 + step, Color.FromArgb(15, Color.Black));
        }
        using (var path = Rounded(box, 14))
        using (var surface = new LinearGradientBrush(box, Color.FromArgb(252, 39, 43, 49),
            Color.FromArgb(252, 26, 29, 34), LinearGradientMode.Vertical))
        using (var rim = new Pen(Color.FromArgb(55, 255, 255, 255)))
        {
            g.FillPath(surface, path);
            g.DrawPath(rim, path);
            g.DrawLine(rim, 349.5f, 15, 349.5f, 35);
        }
        using (var dots = new SolidBrush(Soft))
        using (var label = new Font("Microsoft JhengHei UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var align = new StringFormat { Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        {
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 2; column++)
                    g.FillEllipse(dots, 15 + column * 5, 18 + row * 6, 2.6f, 2.6f);
            g.DrawString("拖曳移動", label, Brushes.White, new RectangleF(29, 0, 68, BarHeight), align);
            Fill(g, new RectangleF(104, 9, 70, 32), 9, Color.FromArgb(18, 21, 25));
            Fill(g, new RectangleF(182, 9, 105, 32), 9, Color.FromArgb(18, 21, 25));
            foreach (DragRegion action in Buttons)
            {
                RectangleF rect = ButtonBox(action);
                bool over = hover == action;
                bool pressed = over && drag == action;
                if (action == DragRegion.AlignCenter || action == DragRegion.AlignLeft)
                {
                    bool center = action == DragRegion.AlignCenter;
                    bool selected = center == Centered;
                    if (over || selected)
                        Fill(g, RectangleF.Inflate(rect, -2, -2), 7,
                            selected ? Color.FromArgb(50, 78, 71) : Color.FromArgb(49, 54, 62));
                    using (var pen = new Pen(selected ? Mint : over ? Ink : Soft, 1.65f))
                    {
                        pen.StartCap = pen.EndCap = LineCap.Round;
                        for (int i = 0; i < 4; i++)
                        {
                            float length = i % 2 == 0 ? 15 : 9;
                            float left = rect.Left + (center ? (rect.Width - length) / 2 : 10);
                            float y = 19 + i * 4;
                            g.DrawLine(pen, left, y, left + length, y);
                        }
                    }
                }
                else if (RowsOf(action) > 0)
                {
                    // Draw as many bars as lyric rows; the middle bar is the current line.
                    int rows = RowsOf(action);
                    bool selected = rows == RowCount;
                    if (over || selected)
                        Fill(g, RectangleF.Inflate(rect, -2, -2), 7,
                            selected ? Color.FromArgb(50, 78, 71) : Color.FromArgb(49, 54, 62));
                    Color color = selected ? Mint : over ? Ink : Soft;
                    using (var pen = new Pen(color, 1.65f))
                    using (var thin = new Pen(Color.FromArgb(150, color), 1.65f))
                    {
                        pen.StartCap = pen.EndCap = thin.StartCap = thin.EndCap = LineCap.Round;
                        for (int i = 0; i < rows; i++)
                        {
                            int distance = Math.Abs(i - rows / 2);
                            float length = distance == 0 ? 17 : distance == 1 ? 12 : 8;
                            float left = rect.Left + (rect.Width - length) / 2;
                            float y = 25 + (i - rows / 2) * 4;
                            g.DrawLine(distance == 0 ? pen : thin, left, y, left + length, y);
                        }
                    }
                }
                else if (action == DragRegion.Translate)
                {
                    // Lit while the translation is on.
                    bool on = Translated;
                    Fill(g, RectangleF.Inflate(rect, -2, -2), 7, on ? Color.FromArgb(50, 78, 71) :
                        over ? Color.FromArgb(49, 54, 62) : Color.FromArgb(18, 21, 25));
                    using (var text = new SolidBrush(on ? Mint : over ? Ink : Soft))
                        g.DrawString("翻譯", label, text, rect, align);
                }
                else if (action == DragRegion.Cancel)
                {
                    if (over) Fill(g, rect, 8, Color.FromArgb(pressed ? 18 : 32, Color.White));
                    g.DrawString("取消", label, Brushes.White, rect, align);
                }
                else
                {
                    Fill(g, rect, 9, pressed ? Color.FromArgb(90, 199, 160) :
                        over ? Color.FromArgb(159, 244, 207) : Mint);
                    using (var dark = new SolidBrush(Color.FromArgb(13, 43, 34)))
                    using (var pen = new Pen(dark, 1.8f))
                    {
                        pen.StartCap = pen.EndCap = LineCap.Round;
                        pen.LineJoin = LineJoin.Round;
                        g.DrawLines(pen, new[] { new Point(427, 25), new Point(431, 29), new Point(438, 21) });
                        g.DrawString("套用", label, dark, new RectangleF(441, 9, 34, 32), align);
                    }
                }
                if (action == focused)
                {
                    using (var outline = Rounded(RectangleF.Inflate(rect, 1, 1), 9))
                    using (var pen = new Pen(Ink, 1.5f)) g.DrawPath(pen, outline);
                }
            }
        }
    }
}
