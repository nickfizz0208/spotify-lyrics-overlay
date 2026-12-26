using System;
using System.Drawing;
using System.Windows.Forms;

// Lets the user correct the title and artist used to look up the current song,
// e.g. when the player's spelling differs from the lyric catalogs.
internal sealed class SearchDialog : Form
{
    private static readonly Color Surface = Color.FromArgb(25, 25, 25);
    private static readonly Color Card = Color.FromArgb(37, 37, 37);
    private static readonly Color Muted = Color.FromArgb(183, 183, 183);
    private static Color Accent { get { return UiTheme.Accent; } }
    private readonly TextBox title, artist;
    internal string SongTitle { get { return title.Text.Trim(); } }
    internal string SongArtist { get { return artist.Text.Trim(); } }
    internal bool Restore { get; private set; }

    internal SearchDialog(string currentTitle, string currentArtist, string playerTitle, string playerArtist)
    {
        Text = "手動搜尋歌詞";
        Font = new Font("Microsoft JhengHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Surface;
        ForeColor = Color.White;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = true;
        Padding = new Padding(22, 16, 22, 18);
        ClientSize = new Size(520, 300);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var hint = Label("播放器顯示：" + playerTitle + " － " + playerArtist, Muted, 9.5f, false);
        AddRow(grid, hint, null, 30);
        var note = Label("歌名或歌手跟曲庫寫法不同時（例如羅馬拼音），改成曲庫的寫法再搜尋。只會用在這首歌。", Muted, 9.5f, false);
        AddRow(grid, note, null, 46);
        title = Box(currentTitle);
        artist = Box(currentArtist);
        AddRow(grid, Label("歌名", Color.White, 10, true), title, 40);
        AddRow(grid, Label("歌手", Color.White, 10, true), artist, 40);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var cancel = MakeButton("取消", false, 90);
        cancel.DialogResult = DialogResult.Cancel;
        var search = MakeButton("搜尋", true, 110);
        search.Click += delegate { if (SongTitle.Length > 0) DialogResult = DialogResult.OK; else title.Focus(); };
        var restore = MakeButton("恢復原本", false, 110);
        restore.Click += delegate { Restore = true; DialogResult = DialogResult.OK; };
        actions.Controls.AddRange(new Control[] { cancel, search, restore });
        AddRow(grid, actions, null, 56);
        Controls.Add(grid);
        AcceptButton = search;
        CancelButton = cancel;
        ActiveControl = title;
    }

    private static TextBox Box(string text)
    {
        return new TextBox
        {
            Text = text ?? "", Dock = DockStyle.Fill, MaxLength = 200, BorderStyle = BorderStyle.FixedSingle,
            BackColor = Card, ForeColor = Color.White, Margin = new Padding(0, 6, 0, 6),
        };
    }

    private static void AddRow(TableLayoutPanel grid, Control first, Control second, int height)
    {
        int row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        grid.Controls.Add(first, 0, row);
        if (second != null) grid.Controls.Add(second, 1, row);
        else grid.SetColumnSpan(first, 2);
    }

    private static Label Label(string text, Color color, float size, bool bold)
    {
        return new Label
        {
            Text = text, ForeColor = color, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, Font = new Font("Microsoft JhengHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static Button MakeButton(string text, bool primary, int width)
    {
        var button = new Button
        {
            Text = text, Width = width, Height = 38, FlatStyle = FlatStyle.Flat, Margin = new Padding(8, 8, 0, 0),
            BackColor = primary ? Accent : Card, ForeColor = primary ? UiTheme.Contrast : Color.White,
            UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
}
