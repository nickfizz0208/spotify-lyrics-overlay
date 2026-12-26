using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

// A short offline cheat sheet. The full guide stays on GitHub, one click away.
internal sealed class HelpDialog : Form
{
    internal const string GuidePage = "https://github.com/" + OverlayRelease.Repository + "#%E5%BF%AB%E9%80%9F%E4%B8%8A%E6%89%8B";
    private static readonly Color Surface = Color.FromArgb(25, 25, 25);
    private static readonly Color Card = Color.FromArgb(37, 37, 37);
    private static Color Accent { get { return UiTheme.Accent; } }

    // Section title, then key and action pairs.
    internal static readonly string[][] FixedSections =
    {
        new[] { "滑鼠",
            "右鍵綠色圖示", "設定、重新同步歌詞、換一個歌詞版本、匯入 LRC",
            "雙擊綠色圖示", "顯示／隱藏歌詞" },
        new[] { "調整工具列",
            "方向鍵／Shift + 方向鍵", "微調 1／10 像素",
            "Enter／Esc", "套用／全部還原" },
        new[] { "YouTube Music",
            "安裝成 App", "用 Chrome／Edge 開 music.youtube.com，按「安裝」",
            "讀取瀏覽器播放", "在「設定」的「播放器」區打開" },
    };

    internal static IEnumerable<string[]> Sections(ShortcutMap shortcuts)
    {
        var keys = new List<string> { "快捷鍵（設定 → 快捷鍵可變更）" };
        for (int i = 1; i <= ShortcutMap.Game; i++)
        {
            keys.Add(shortcuts.Describe(i));
            keys.Add(ShortcutMap.Titles[i]);
        }
        yield return keys.ToArray();
        foreach (var section in FixedSections) yield return section;
    }

    internal HelpDialog(ShortcutMap shortcuts)
    {
        Text = "使用說明";
        Font = new Font("Microsoft JhengHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Surface;
        ForeColor = Color.White;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = true;
        Padding = new Padding(22, 16, 22, 18);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 285));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        int height = 0;
        foreach (string[] section in Sections(shortcuts))
        {
            AddRow(grid, Label(section[0], Accent, 11, true), null, 34);
            height += 34;
            for (int i = 1; i + 1 < section.Length; i += 2)
            {
                AddRow(grid, Key(section[i]), Label(section[i + 1], Color.White, 10, false), 28);
                height += 28;
            }
        }

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var close = MakeButton("關閉", false, 100);
        close.Click += delegate { Close(); };
        var online = MakeButton("線上完整說明", true, 150);
        online.Click += delegate
        {
            try { Process.Start(new ProcessStartInfo(GuidePage) { UseShellExecute = true }); }
            catch (Win32Exception) { online.Text = "無法開啟瀏覽器"; }
        };
        actions.Controls.AddRange(new Control[] { close, online });
        AddRow(grid, actions, null, 54);
        grid.SetColumnSpan(actions, 2);
        Controls.Add(grid);
        CancelButton = close;
        ClientSize = new Size(760, height + 54 + Padding.Vertical + 8);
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

    // Keys in bold so they stand apart from the descriptions.
    private static Label Key(string text)
    {
        return Label(text, Color.White, 10, true);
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
