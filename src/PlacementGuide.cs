using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// The transparent guide surrounds the actual overlay. The toolbar and handles
// are outside Target and must never be included in the saved lyric bounds.
internal sealed partial class PlacementGuide : Form
{
    private readonly Size minimum;
    private readonly ToolTip tip = new ToolTip { InitialDelay = 400, ShowAlways = true };
    private Rectangle frame, bar;
    private float scale = 1;
    private DragRegion drag, hover, focused;
    private Point dragStart;
    private Rectangle dragBounds;
    private bool arranging;

    internal event Action PreviewChanged;
    internal Rectangle Target { get; private set; }
    internal bool Centered { get; private set; }
    internal int RowCount { get; private set; }
    internal bool Translated { get; private set; }
    internal bool SurfaceReady { get; private set; }
    internal Rectangle Frame { get { return frame; } }
    internal Rectangle Toolbar { get { return bar; } }

    [Flags]
    internal enum DragRegion
    {
        None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Move = 16,
        AlignLeft = 32, AlignCenter = 64, Cancel = 128, Apply = 256,
        Rows1 = 512, Rows3 = 1024, Rows5 = 2048, Translate = 4096
    }

    private static readonly DragRegion[] Buttons = { DragRegion.AlignLeft, DragRegion.AlignCenter,
        DragRegion.Rows1, DragRegion.Rows3, DragRegion.Rows5, DragRegion.Translate, DragRegion.Cancel, DragRegion.Apply };

    internal static int RowsOf(DragRegion action)
    {
        return action == DragRegion.Rows1 ? 1 : action == DragRegion.Rows3 ? 3 : action == DragRegion.Rows5 ? 5 : 0;
    }

    internal PlacementGuide(Rectangle bounds, Size minimumSize, bool centered, int rows = 3, bool translated = false)
    {
        RowCount = rows;
        Translated = translated;
        Text = "調整歌詞浮窗";
        AccessibleDescription = "拖曳移動，拉邊框調整大小。方向鍵微調，Enter 套用，Esc 取消。";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        minimum = minimumSize;
        Target = Bounds = bounds;
        Centered = centered;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x80000; // WS_EX_LAYERED, with alpha hit testing
            return parameters;
        }
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr handle);
    private int Px(float value) { return (int)Math.Round(value * scale); }

    protected override void OnShown(EventArgs e)
    {
        Arrange(Screen.FromRectangle(Target).WorkingArea, (int)GetDpiForWindow(Handle));
        base.OnShown(e);
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        const int dpiChanged = 0x02e0;
        if (message.Msg == dpiChanged && !arranging && Visible)
            Arrange(Screen.FromRectangle(Target).WorkingArea, (int)GetDpiForWindow(Handle));
    }

    internal void Arrange(Rectangle work, int dpi)
    {
        if (arranging) return;
        arranging = true;
        try
        {
            scale = Math.Max(1, dpi / 96f);
            int width = Px(BarWidth), height = Px(BarHeight), padding = Px(10);
            int x = Target.Left + (Target.Width - width) / 2;
            x = Math.Max(work.Left + padding, Math.Min(x, work.Right - width - padding));
            int y = Target.Top - height - Px(14);
            if (y < work.Top + padding)
                y = Target.Bottom + height + Px(24) <= work.Bottom ? Target.Bottom + Px(14) : Target.Top + Px(12);
            y = Math.Max(work.Top + padding, Math.Min(y, work.Bottom - height - padding));
            Rectangle toolbar = new Rectangle(x, y, width, height);
            Rectangle window = Rectangle.Union(Target, toolbar);
            window.Inflate(padding, padding);
            Rectangle oldFrame = frame, oldBar = bar;
            frame = Target;
            bar = toolbar;
            frame.Offset(-window.Left, -window.Top);
            bar.Offset(-window.Left, -window.Top);
            Bounds = window;
            if (oldFrame != frame || oldBar != bar) RefreshGuide();
        }
        finally { arranging = false; }
    }

    private void RefreshGuide()
    {
        if (IsHandleCreated && !IsDisposed)
            SurfaceReady = LyricsFrame.PresentLayer(Handle, ClientSize, 255, PaintGuide);
    }

    internal DragRegion RegionAt(Point mouse)
    {
        if (bar.Contains(mouse))
        {
            foreach (DragRegion action in Buttons)
                if (ButtonArea(action).Contains(mouse)) return action;
            return DragRegion.Move;
        }
        int side = Px(7), corner = Px(14);
        if (!Rectangle.Inflate(frame, side, side).Contains(mouse)) return DragRegion.None;
        bool nearTop = Math.Abs(mouse.Y - frame.Top) <= corner;
        bool nearBottom = Math.Abs(mouse.Y - frame.Bottom) <= corner;
        int edge = nearTop || nearBottom ? corner : side;
        DragRegion region = DragRegion.None;
        if (Math.Abs(mouse.X - frame.Left) <= edge) region = DragRegion.Left;
        else if (Math.Abs(mouse.X - frame.Right) <= edge) region = DragRegion.Right;
        edge = region == DragRegion.None ? side : corner;
        if (Math.Abs(mouse.Y - frame.Top) <= edge) region |= DragRegion.Top;
        else if (Math.Abs(mouse.Y - frame.Bottom) <= edge) region |= DragRegion.Bottom;
        return region == DragRegion.None ? DragRegion.Move : region;
    }

    private void ChangeTarget(Rectangle target)
    {
        if (Target == target) return;
        Target = target;
        Arrange(Screen.FromRectangle(Target).WorkingArea, (int)GetDpiForWindow(Handle));
        if (PreviewChanged != null) PreviewChanged();
    }

    private void ActivateButton(DragRegion action)
    {
        if (action == DragRegion.Apply) { DialogResult = DialogResult.OK; return; }
        if (action == DragRegion.Cancel) { DialogResult = DialogResult.Cancel; return; }
        // Row count and translation preview like alignment: Apply keeps them, Cancel restores.
        if (RowsOf(action) > 0) RowCount = RowsOf(action);
        else if (action == DragRegion.Translate) Translated = !Translated;
        else if (action == DragRegion.AlignLeft || action == DragRegion.AlignCenter) Centered = action == DragRegion.AlignCenter;
        else return;
        if (PreviewChanged != null) PreviewChanged();
        RefreshGuide();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        switch (key)
        {
            case Keys.Escape: ActivateButton(DragRegion.Cancel); return true;
            case Keys.Enter:
            case Keys.Space:
                ActivateButton(focused == DragRegion.None ? DragRegion.Apply : focused);
                return true;
            case Keys.Tab:
                int i = Array.IndexOf(Buttons, focused);
                if (i < 0 && (keyData & Keys.Shift) != 0) i = 0;
                focused = Buttons[(i + ((keyData & Keys.Shift) != 0 ? -1 : 1) + Buttons.Length) % Buttons.Length];
                RefreshGuide();
                return true;
            case Keys.Left:
            case Keys.Right:
            case Keys.Up:
            case Keys.Down:
                int step = (keyData & Keys.Shift) != 0 ? 10 : 1;
                ChangeTarget(DraggedBounds(Target, DragRegion.Move,
                    key == Keys.Left ? -step : key == Keys.Right ? step : 0,
                    key == Keys.Up ? -step : key == Keys.Down ? step : 0, minimum));
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        drag = RegionAt(e.Location);
        if (drag == DragRegion.None) return;
        focused = DragRegion.None;
        dragStart = PointToScreen(e.Location);
        dragBounds = Target;
        Capture = true;
        RefreshGuide();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (drag != DragRegion.None && drag <= DragRegion.Move)
        {
            Point position = PointToScreen(e.Location);
            ChangeTarget(DraggedBounds(dragBounds, drag, position.X - dragStart.X, position.Y - dragStart.Y, minimum));
            return;
        }
        SetHover(RegionAt(e.Location));
    }

    private void SetHover(DragRegion region)
    {
        if (region == hover) return;
        hover = region;
        switch (region)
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
            default: Cursor = region == DragRegion.None ? Cursors.Default : Cursors.Hand; break;
        }
        tip.SetToolTip(this, region == DragRegion.AlignLeft ? "靠左" : region == DragRegion.AlignCenter ? "置中" :
            RowsOf(region) > 0 ? "顯示 " + RowsOf(region) + " 行歌詞" :
            region == DragRegion.Translate ? (Translated ? "繁中翻譯已開啟，點一下關閉" : "繁中翻譯已關閉，點一下開啟") :
            region == DragRegion.Cancel ? "取消 (Esc)" : region == DragRegion.Apply ? "套用 (Enter)" : null);
        RefreshGuide();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (drag == DragRegion.None) SetHover(DragRegion.None);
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
        if (e.Button != MouseButtons.Left || drag == DragRegion.None) return;
        DragRegion pressed = drag;
        Capture = false;
        if (pressed == RegionAt(e.Location)) ActivateButton(pressed);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) { drag = DragRegion.None; RefreshGuide(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) tip.Dispose();
        base.Dispose(disposing);
    }
}
