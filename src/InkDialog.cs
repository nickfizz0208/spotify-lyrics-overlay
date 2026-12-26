using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// Changes are staged here until Apply. The dropper samples only one pixel on release.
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
            var pick = MakeButton("選色…", 176, 0);
            pick.Click += delegate
            {
                int rgb;
                if (!CaptionInk.Parse(field.Text, out rgb)) rgb = index == 0 ? Value.Left : Value.Right;
                using (var dialog = new ColorDialog { FullOpen = true, Color = CaptionInk.ColorOf(rgb) })
                    if (dialog.ShowDialog(this) == DialogResult.OK) field.Text = CaptionInk.Hex(dialog.Color.ToArgb() & 0xffffff);
            };
            row.Controls.Add(pick);
            var drop = MakeButton("拖曳取色", 294, 0);
            drop.Cursor = Cursors.Cross;
            drop.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left || drop.ClientRectangle.Contains(e.Location)) return;
                try
                {
                    using (var pixel = new Bitmap(1, 1))
                    {
                        using (var g = Graphics.FromImage(pixel)) g.CopyFromScreen(Cursor.Position, Point.Empty, pixel.Size);
                        field.Text = CaptionInk.Hex(pixel.GetPixel(0, 0).ToArgb() & 0xffffff);
                    }
                }
                catch (System.ComponentModel.Win32Exception) { hint.Text = "無法讀取螢幕，請改用選色或輸入色號。"; }
            };
            row.Controls.Add(drop);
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
        hint.Text = "輸入 #RRGGBB，或按住「拖曳取色」移到螢幕上想取色的位置再放開。";
        Value = new CaptionInk(a, gradient.Checked ? b : a);
        sample.Invalidate();
        return true;
    }
}
