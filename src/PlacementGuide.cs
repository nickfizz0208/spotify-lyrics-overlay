using System;
using System.Drawing;
using System.Windows.Forms;

internal sealed class PlacementGuide : Form
{
    private static readonly Color Cutout = Color.Magenta;
    private static readonly Color Accent = Color.FromArgb(73, 239, 150);
    private const int Edge = 6, Corner = 14;
    private readonly Button apply, cancel;
    private int ToolbarHeight { get { return Math.Max(42, Font.Height * 2 + 10); } }
    private DragRegion drag;
    private Point dragStart;
    private Rectangle dragBounds;

    [Flags]
    internal enum DragRegion { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Move = 16 }

    internal PlacementGuide(Rectangle bounds, Size minimumSize, Font font)
    {
        Text = "調整歌詞浮窗";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Cutout;
        TransparencyKey = Cutout;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Font = font;
        MinimumSize = minimumSize;
        Bounds = bounds;

        apply = CreateButton("套用", DialogResult.OK, Accent, Color.FromArgb(14, 30, 23));
        cancel = CreateButton("取消", DialogResult.Cancel, Color.FromArgb(44, 52, 51), Color.White);
        Controls.Add(apply);
        Controls.Add(cancel);
        AcceptButton = apply;
        CancelButton = cancel;
        PositionButtons();
    }

    private static Button CreateButton(string label, DialogResult result, Color background, Color text)
    {
        var button = new Button
        {
            Text = label, DialogResult = result, BackColor = background, ForeColor = text,
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    private void PositionButtons()
    {
        if (apply == null || cancel == null) return;
        int buttonWidth = Math.Max(58, TextRenderer.MeasureText(apply.Text, Font).Width + 18);
        int buttonHeight = ToolbarHeight - 15;
        apply.Bounds = new Rectangle(ClientSize.Width - buttonWidth - 10, 7, buttonWidth, buttonHeight);
        cancel.Bounds = new Rectangle(apply.Left - buttonWidth - 6, 7, buttonWidth, buttonHeight);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        PositionButtons();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int width = ClientSize.Width, height = ClientSize.Height;
        using (var toolbar = new SolidBrush(Color.FromArgb(22, 29, 28)))
        using (var frame = new SolidBrush(Color.FromArgb(13, 26, 22)))
        using (var handle = new SolidBrush(Accent))
        {
            e.Graphics.FillRectangle(toolbar, 0, 0, width, ToolbarHeight);
            e.Graphics.FillRectangle(frame, 0, ToolbarHeight, Edge, height - ToolbarHeight);
            e.Graphics.FillRectangle(frame, width - Edge, ToolbarHeight, Edge, height - ToolbarHeight);
            e.Graphics.FillRectangle(frame, 0, height - Edge, width, Edge);
            e.Graphics.FillRectangle(handle, 2, ToolbarHeight, 2, height - ToolbarHeight);
            e.Graphics.FillRectangle(handle, width - 4, ToolbarHeight, 2, height - ToolbarHeight);
            e.Graphics.FillRectangle(handle, 0, height - 4, width, 2);
            DrawCorner(e.Graphics, frame, handle, 0, 0);
            DrawCorner(e.Graphics, frame, handle, width - Corner, 0);
            DrawCorner(e.Graphics, frame, handle, 0, height - Corner);
            DrawCorner(e.Graphics, frame, handle, width - Corner, height - Corner);
        }
        if (cancel != null)
            TextRenderer.DrawText(e.Graphics, "拖曳移動 · 拉邊框縮放", Font,
                new Rectangle(12, Edge, Math.Max(1, cancel.Left - 20), ToolbarHeight - Edge),
                Color.FromArgb(220, 237, 228), TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static void DrawCorner(Graphics graphics, Brush edge, Brush accent, int x, int y)
    {
        graphics.FillRectangle(edge, x, y, Corner, Corner);
        graphics.FillRectangle(accent, x + 2, y + 2, Corner - 4, Corner - 4);
    }

    private DragRegion RegionAt(Point mouse)
    {
        bool corner = mouse.Y < Corner || mouse.Y >= ClientSize.Height - Corner;
        int side = corner ? Corner : Edge;
        DragRegion region = DragRegion.None;
        if (mouse.X < side) region |= DragRegion.Left;
        else if (mouse.X >= ClientSize.Width - side) region |= DragRegion.Right;
        int height = corner && region != DragRegion.None ? Corner : Edge;
        if (mouse.Y < height) region |= DragRegion.Top;
        else if (mouse.Y >= ClientSize.Height - height) region |= DragRegion.Bottom;
        return region == DragRegion.None && mouse.Y < ToolbarHeight ? DragRegion.Move : region;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        drag = RegionAt(e.Location);
        if (drag == DragRegion.None) return;
        dragStart = PointToScreen(e.Location);
        dragBounds = Bounds;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (drag == DragRegion.None)
        {
            switch (RegionAt(e.Location))
            {
                case DragRegion.Move: Cursor = Cursors.SizeAll; break;
                case DragRegion.Left:
                case DragRegion.Right: Cursor = Cursors.SizeWE; break;
                case DragRegion.Top:
                case DragRegion.Bottom: Cursor = Cursors.SizeNS; break;
                case DragRegion.Left | DragRegion.Top:
                case DragRegion.Right | DragRegion.Bottom: Cursor = Cursors.SizeNWSE; break;
                case DragRegion.Right | DragRegion.Top:
                case DragRegion.Left | DragRegion.Bottom: Cursor = Cursors.SizeNESW; break;
                default: Cursor = Cursors.Default; break;
            }
            return;
        }
        Point position = PointToScreen(e.Location);
        Bounds = DraggedBounds(dragBounds, drag, position.X - dragStart.X, position.Y - dragStart.Y, MinimumSize);
    }

    internal static Rectangle DraggedBounds(Rectangle original, DragRegion region, int x, int y, Size minimum)
    {
        if (region == DragRegion.Move) return new Rectangle(original.X + x, original.Y + y, original.Width, original.Height);
        int left = original.Left, top = original.Top, right = original.Right, bottom = original.Bottom;
        if ((region & DragRegion.Left) != 0) left = Math.Min(left + x, right - minimum.Width);
        if ((region & DragRegion.Right) != 0) right = Math.Max(right + x, left + minimum.Width);
        if ((region & DragRegion.Top) != 0) top = Math.Min(top + y, bottom - minimum.Height);
        if ((region & DragRegion.Bottom) != 0) bottom = Math.Max(bottom + y, top + minimum.Height);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && drag != DragRegion.None) Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) drag = DragRegion.None;
    }
}
