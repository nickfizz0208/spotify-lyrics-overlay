using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// Changes are staged here until Apply.
internal sealed class InkDialog : Form
{
    private readonly TextBox[] fields = new TextBox[2];
    private readonly CheckBox gradient = new CheckBox();
    private readonly Panel sample = new Panel();
    private readonly Label hint = new Label();
    internal CaptionInk Value { get; private set; }

    internal InkDialog(string title, CaptionInk initial)
    {
        Text = title;
        Value = initial;
        BackColor = SettingsWindow.Surface;
        ForeColor = SettingsWindow.Ink;
        Font = new Font(SettingsWindow.FontName, 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 338);
        sample.SetBounds(20, 18, 400, 50);
        sample.Paint += delegate(object sender, PaintEventArgs e)
        {
            using (var b = new LinearGradientBrush(sample.ClientRectangle, CaptionInk.ColorOf(Value.Left),
                CaptionInk.ColorOf(Value.Right), 0f)) e.Graphics.FillRectangle(b, sample.ClientRectangle);
        };
        Controls.Add(sample);
        gradient.Text = "水平漸層（左 → 右）";
        gradient.SetBounds(20, 78, 250, 30);
        gradient.Checked = initial.Left != initial.Right;
        Controls.Add(gradient);
        Control second = null;
        for (int i = 0; i < 2; i++)
        {
            int index = i;
            var row = new Panel();
            row.SetBounds(20, 114 + 48 * i, 400, 44);
            Controls.Add(row);
            if (i == 1) second = row;
            var label = new Label { Text = i == 0 ? "起色" : "終色", TextAlign = ContentAlignment.MiddleLeft };
            label.SetBounds(0, 0, 50, 36);
            row.Controls.Add(label);
            var field = new TextBox { BackColor = SettingsWindow.CardColor, ForeColor = ForeColor,
                Text = CaptionInk.Hex(i == 0 ? initial.Left : initial.Right), MaxLength = 7 };
            fields[i] = field;
            field.SetBounds(52, 5, 112, 30);
            field.TextChanged += delegate { RefreshSample(); };
            row.Controls.Add(field);
            var pick = MakeButton("選色…", 294, 0);
            pick.Click += delegate
            {
                int rgb;
                if (!CaptionInk.Parse(field.Text, out rgb)) rgb = index == 0 ? Value.Left : Value.Right;
                using (var dialog = new ColorDialog { FullOpen = true, Color = CaptionInk.ColorOf(rgb) })
                    if (dialog.ShowDialog(this) == DialogResult.OK) field.Text = CaptionInk.Hex(dialog.Color.ToArgb() & 0xffffff);
            };
            row.Controls.Add(pick);
        }
        second.Enabled = gradient.Checked;
        gradient.CheckedChanged += delegate { second.Enabled = gradient.Checked; RefreshSample(); };
        hint.SetBounds(20, 215, 404, 55);
        Controls.Add(hint);
        var apply = MakeButton("套用", 314, 284);
        apply.ForeColor = SettingsWindow.Green;
        apply.Click += delegate { if (RefreshSample()) DialogResult = DialogResult.OK; };
        var cancel = MakeButton("取消", 196, 284);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(apply);
        Controls.Add(cancel);
        AcceptButton = apply;
        CancelButton = cancel;
        RefreshSample();
    }

    private bool glassActive, applyingGlass;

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

    private static Button MakeButton(string caption, int x, int y)
    {
        var button = new Button { Text = caption, BackColor = SettingsWindow.CardColor, FlatStyle = FlatStyle.Flat };
        button.FlatAppearance.BorderColor = SettingsWindow.Rule;
        button.SetBounds(x, y, 106, 36);
        return button;
    }

    private bool RefreshSample()
    {
        int a, b = 0;
        if (!CaptionInk.Parse(fields[0].Text, out a) || (gradient.Checked && !CaptionInk.Parse(fields[1].Text, out b)))
        {
            hint.Text = "請輸入六位十六進位色號，例如 #252525。";
            return false;
        }
        hint.Text = "輸入 #RRGGBB，或按「選色…」挑顏色。";
        Value = new CaptionInk(a, gradient.Checked ? b : a);
        sample.Invalidate();
        return true;
    }
}
