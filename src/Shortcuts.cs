using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

// Stable action numbers. A binding stores a virtual key in the low byte and
// Win32 modifier flags in the next nibble. Zero means explicitly disabled.
internal sealed class ShortcutMap
{
    internal const int Edit = 7, Lock = 8, Game = 9;
    internal static readonly string[] Titles = { "", "顯示／隱藏歌詞", "上一首", "播放／暫停", "下一首",
        "歌詞提早 0.5 秒", "歌詞延後 0.5 秒", "移動／調整大小", "鎖定字幕編輯", "遊戲模式" };
    internal static readonly string[] Names = { "", "Visibility", "Previous", "PlayPause", "Next",
        "Earlier", "Later", "Edit", "Lock", "Game" };
    private static readonly int[] Defaults = { 0, 0x300 | (int)Keys.L, 0x300 | (int)Keys.Left,
        0x300 | (int)Keys.Space, 0x300 | (int)Keys.Right, 0x300 | (int)Keys.OemOpenBrackets,
        0x300 | (int)Keys.OemCloseBrackets, (int)Keys.MButton, 0, 0 };
    internal static readonly List<Keys> Keyboard = KeyList();
    private readonly int[] bindings = (int[])Defaults.Clone();
    private readonly int[] ids = new int[Game + 1];
    private readonly Func<int, int, bool> register;
    private readonly Action<int> unregister;
    private readonly Func<bool, bool> hook;
    private bool hooked, started;
    internal bool Locked { get; private set; }
    internal int this[int action] { get { return bindings[action]; } }
    internal bool ManualGameMode { get; private set; }
    // AutoGameMode is the legacy opt-in for configured executables.
    internal bool AutoGameMode { get; private set; }
    internal bool DetectGames { get; private set; }
    internal void SetDetection(bool detect, bool enabled)
    {
        DetectGames = detect && enabled;
        AutoGameMode = !detect && enabled;
    }
    private int registeredGame;
    internal int ProfileKey { get; private set; }
    internal string GameKeyError(int value)
    {
        if (value > 0 && value < 256 && (value < (int)Keys.F1 || value > (int)Keys.F24))
            return "請使用組合鍵或 F1 至 F24，避免占用一般按鍵。";
        if (!Valid(Game, value)) return "請選擇有效的按鍵。";
        for (int i = 1; i < Game; ++i)
            if (value != 0 && bindings[i] == value) return "按鍵已用於「" + Titles[i] + "」。";
        return null;
    }

    internal bool UseGameKey(int value)
    {
        bool valid = GameKeyError(value) == null;
        if (!valid) value = 0;
        ProfileKey = value;
        if (!started || needsKeyboardRestore) return valid;
        if (Activate(Game, value == 0 ? bindings[Game] : value)) return valid;
        // Never leave the previous game's key registered on a different foreground.
        ProfileKey = 0;
        if (value == 0 || !Activate(Game, bindings[Game])) Release(Game);
        return false;
    }
    internal bool ForegroundGame { get; private set; }
    private bool? localGame;
    internal bool GameMode { get { return localGame ?? (ManualGameMode || ForegroundGame); } }
    internal bool ToggleProfileMode()
    {
        localGame = !GameMode;
        return !Mouse(bindings[Edit]) || RefreshEdit();
    }

    internal bool UpdateForeground(string processName, bool configured, bool verified = false)
    {
        bool enabled = !string.IsNullOrEmpty(processName) && (DetectGames ? verified : AutoGameMode && configured);
        bool before = GameMode;
        localGame = null;
        ForegroundGame = enabled;
        return before == GameMode || !Mouse(bindings[Edit]) || RefreshEdit();
    }
    private bool Suspended(int action, int value)
    {
        return action == Edit && (Locked || (GameMode && Mouse(value)));
    }
    internal int MouseKey { get { return hooked && !Locked && !GameMode ? bindings[Edit] : 0; } }

    internal ShortcutMap(Func<int, int, bool> register, Action<int> unregister, Func<bool, bool> hook)
    {
        this.register = register;
        this.unregister = unregister;
        this.hook = hook;
    }

    private static List<Keys> KeyList()
    {
        var keys = new List<Keys>();
        foreach (int first in new[] { 65, 48, 112, 96 })
        {
            int count = first == 65 ? 26 : first == 112 ? 24 : 10;
            for (int i = 0; i < count; i++) keys.Add((Keys)(first + i));
        }
        keys.AddRange(new[] { Keys.Space, Keys.Left, Keys.Up, Keys.Right, Keys.Down, Keys.OemOpenBrackets,
            Keys.OemCloseBrackets, Keys.OemMinus, Keys.Oemplus, Keys.Oemcomma, Keys.OemPeriod,
            Keys.OemQuestion, Keys.OemPipe, Keys.OemSemicolon, Keys.OemQuotes, Keys.Oemtilde, Keys.OemBackslash,
            Keys.PageUp, Keys.PageDown, Keys.Home, Keys.End, Keys.Insert, Keys.Delete, Keys.Back, Keys.Tab,
            Keys.Enter, Keys.Escape, Keys.Pause, Keys.Scroll, Keys.Add, Keys.Subtract, Keys.Multiply, Keys.Divide,
            Keys.Decimal, Keys.MediaNextTrack, Keys.MediaPreviousTrack, Keys.MediaPlayPause, Keys.MediaStop,
            Keys.VolumeDown, Keys.VolumeUp, Keys.VolumeMute });
        return keys;
    }

    internal static bool Mouse(int value)
    {
        return value == (int)Keys.MButton || value == (int)Keys.XButton1 || value == (int)Keys.XButton2 ||
            value == (int)Keys.LButton || value == (int)Keys.RButton;
    }

    private static bool Valid(int action, int value)
    {
        return value == 0 || (action == Edit && Mouse(value)) ||
            (value > 0 && value <= 0xfff && Keyboard.Contains((Keys)(value & 255)));
    }

    internal static string Label(int value)
    {
        if (value == 0) return "已停用";
        string name;
        switch ((Keys)(value & 255))
        {
            case Keys.MButton: return "在歌詞上按中鍵";
            case Keys.LButton: return "在歌詞上按左鍵";
            case Keys.RButton: return "在歌詞上按右鍵";
            case Keys.XButton1: return "在歌詞上按側鍵 1";
            case Keys.XButton2: return "在歌詞上按側鍵 2";
            case Keys.Left: name = "←"; break;
            case Keys.Right: name = "→"; break;
            case Keys.Up: name = "↑"; break;
            case Keys.Down: name = "↓"; break;
            case Keys.Space: name = "空白鍵"; break;
            case Keys.OemOpenBrackets: name = "["; break;
            case Keys.OemCloseBrackets: name = "]"; break;
            case Keys.OemMinus: name = "-"; break;
            case Keys.Oemplus: name = "="; break;
            case Keys.Oemcomma: name = ","; break;
            case Keys.OemPeriod: name = "."; break;
            default:
                int key = value & 255;
                name = key >= 48 && key <= 57 ? ((char)key).ToString() : ((Keys)key).ToString();
                break;
        }
        return ((value & 512) != 0 ? "Ctrl + " : "") + ((value & 256) != 0 ? "Alt + " : "") +
            ((value & 1024) != 0 ? "Shift + " : "") + ((value & 2048) != 0 ? "Win + " : "") + name;
    }

    internal string Describe(int action)
    {
        int value = bindings[action];
        if (value == 0) return Label(value);
        if (action == Edit && Locked) return Label(value) + "（已鎖定）";
        if (action == Edit && GameMode && Mouse(value)) return Label(value) + "（遊戲模式）";
        return Label(value) + (started && ids[action] == 0 && !(action == Edit && hooked) ? "（未啟用）" : "");
    }

    internal void Load(RegistryKey root)
    {
        ForegroundGame = false;
        bool detect = object.Equals(root.GetValue("DetectPackagedGames"), 1);
        SetDetection(detect, detect || object.Equals(root.GetValue("AutoGameMode"), 1));
        ManualGameMode = object.Equals(root.GetValue("GameMode"), 1);
        Locked = object.Equals(root.GetValue("EditLocked"), 1);
        using (var key = root.OpenSubKey("Shortcuts"))
        {
            if (key == null) return;
            for (int i = 1; i <= Game; i++)
            {
                int value = key.GetValue(Names[i]) as int? ?? Defaults[i];
                if (Valid(i, value)) bindings[i] = value;
            }
        }
    }

    internal void Save(RegistryKey root)
    {
        root.SetValue("AutoGameMode", AutoGameMode ? 1 : 0);
        if (DetectGames) root.SetValue("DetectPackagedGames", 1);
        else root.DeleteValue("DetectPackagedGames", false);
        root.SetValue("GameMode", ManualGameMode ? 1 : 0);
        root.SetValue("EditLocked", Locked ? 1 : 0);
        using (var key = root.CreateSubKey("Shortcuts"))
            for (int i = 1; i <= Game; i++) key.SetValue(Names[i], bindings[i]);
    }

    internal string Start()
    {
        started = true;
        var failed = new List<string>();
        for (int i = 1; i < Game; i++)
            if (!Suspended(i, bindings[i]) && !Activate(i, bindings[i])) failed.Add(Titles[i]);
        if (!UseGameKey(ProfileKey)) failed.Add(Titles[Game]);
        return string.Join("、", failed);
    }

    // Windows releases keyboard registrations with their HWND. Mouse editing has a separate lifetime.
    private bool needsKeyboardRestore;

    internal void WindowDestroyed()
    {
        if (!started) return;
        Array.Clear(ids, 0, ids.Length);
        needsKeyboardRestore = true;
    }

    internal string RestoreKeyboard()
    {
        if (!started || !needsKeyboardRestore) return "";
        needsKeyboardRestore = false;
        var failed = new List<string>();
        for (int i = 1; i < Game; i++)
            if (bindings[i] != 0 && !Mouse(bindings[i]) && !Suspended(i, bindings[i]) &&
                !Activate(i, bindings[i])) failed.Add(Titles[i]);
        if (!UseGameKey(ProfileKey)) failed.Add(Titles[Game]);
        return string.Join("、", failed);
    }

    internal void Stop()
    {
        needsKeyboardRestore = false;
        for (int i = 1; i <= Game; i++) Release(i);
        started = false;
    }

    private void Release(int action)
    {
        if (ids[action] != 0) { unregister(ids[action]); ids[action] = 0; }
        if (action == Edit && hooked) { hook(false); hooked = false; }
    }

    // Acquire a replacement before releasing the working combination.
    private bool Activate(int action, int value)
    {
        if (value == 0) { Release(action); return true; }
        if (Mouse(value))
        {
            if (hooked) return true;
            if (!hook(true)) return false;
            Release(action);
            hooked = true;
            return true;
        }
        if (value == (action == Game ? registeredGame : bindings[action]) && ids[action] != 0) return true;
        int id = ids[action] == action ? action + Game : action;
        if (!register(id, value)) return false;
        Release(action);
        ids[action] = id;
        if (action == Game) registeredGame = value;
        return true;
    }

    internal string Change(int action, int value)
    {
        if (!Valid(action, value)) return "請選擇有效的按鍵。";
        for (int i = 1; i <= Game; i++)
            if (i != action && value != 0 && bindings[i] == value) return "這組按鍵已用於「" + Titles[i] + "」。";
        if (action != Game && value != 0 && value == ProfileKey) return "按鍵已用於目前遊戲。";
        bool suspended = Suspended(action, value);
        if (started && !(suspended && Mouse(value)) && !Activate(action, value))
            return "無法啟用，可能是系統保留或其他程式已使用。原設定已保留。";
        if (suspended) Release(action);
        bindings[action] = value;
        if (action == Game && ProfileKey != 0) UseGameKey(ProfileKey);
        return null;
    }

    internal bool SetLocked(bool locked)
    {
        Locked = locked;
        return RefreshEdit();
    }

    internal bool SetGameMode(bool enabled)
    {
        localGame = null;
        ManualGameMode = enabled;
        return !Mouse(bindings[Edit]) || RefreshEdit();
    }

    private bool RefreshEdit()
    {
        if (Suspended(Edit, bindings[Edit])) { Release(Edit); return true; }
        return !started || Activate(Edit, bindings[Edit]);
    }

    internal int ActionFor(int id)
    {
        return id <= 0 ? 0 : Math.Max(0, Array.IndexOf(ids, id));
    }

    internal static bool Matches(int key, int message, int button, bool up)
    {
        if (key == (int)Keys.XButton1 || key == (int)Keys.XButton2)
            return message == (up ? 0x20c : 0x20b) && button == (key == (int)Keys.XButton1 ? 1 : 2);
        int down = key == (int)Keys.MButton ? 0x207 : key == (int)Keys.LButton ? 0x201 :
            key == (int)Keys.RButton ? 0x204 : 0;
        return down != 0 && message == down + (up ? 1 : 0);
    }

    internal bool CanPress(Point point, Rectangle area, Func<bool> fullscreen)
    {
        return MouseKey != 0 && area.Contains(point) && !fullscreen();
    }
}

// A selector also works when Windows or another program intercepts the desired key.
internal sealed class ShortcutDialog : GlassDialog
{
    private readonly ComboBox key = new ComboBox();
    private readonly List<int> values = new List<int>();
    private readonly CheckBox[] modifiers = new CheckBox[4];
    private readonly Label preview = new Label();
    private readonly int action;
    private readonly Overlay overlay;

    private readonly string profile;
    internal ShortcutDialog(Overlay overlay, int action, string profile = null)
    {
        this.overlay = overlay;
        this.action = action;
        this.profile = profile;
        Text = "快捷鍵 · " + ShortcutMap.Titles[action] + (profile == null ? "" : " · " + profile);
        Font = new Font(SettingsWindow.FontName, 10);
        ForeColor = SettingsWindow.Ink;
        BackColor = SettingsWindow.Surface;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(438, 248);
        int current = profile == null ? overlay.Shortcuts[action] : overlay.ProfileKey(profile);
        preview.SetBounds(20, 14, 398, 34);
        preview.ForeColor = SettingsWindow.Accent;
        Controls.Add(preview);
        key.DropDownStyle = ComboBoxStyle.DropDownList;
        key.SetBounds(20, 54, 398, 32);
        key.MaxDropDownItems = 14;
        Controls.Add(key);
        Add(0);
        if (action == ShortcutMap.Edit)
            foreach (Keys button in new[] { Keys.MButton, Keys.XButton1, Keys.XButton2, Keys.LButton, Keys.RButton })
                Add((int)button);
        foreach (Keys code in ShortcutMap.Keyboard) Add((int)code);
        string[] captions = { "Alt", "Ctrl", "Shift", "Win" };
        for (int i = 0; i < modifiers.Length; i++)
        {
            var check = new CheckBox { Text = captions[i], Checked = (current & (256 << i)) != 0 };
            check.SetBounds(20 + i * 100, 94, 96, 30);
            modifiers[i] = check;
            Controls.Add(check);
            check.CheckedChanged += delegate { RefreshChoice(); };
        }
        key.SelectedIndexChanged += delegate { RefreshChoice(); };
        key.SelectedIndex = values.IndexOf(current & 255);
        var hint = new Label { Text = profile != null ? "只在此遊戲位於前景時切換遊戲模式。離開後還原。若按鍵被占用，將嘗試沿用全域鍵。" : action == ShortcutMap.Edit ?
            "滑鼠按鍵只在歌詞範圍內生效，全螢幕或遊戲模式時放行。鍵盤組合全域生效。" :
            "全域快捷鍵會影響其他程式。建議搭配修飾鍵，避免占用一般輸入。", ForeColor = SettingsWindow.Muted };
        hint.SetBounds(20, 132, 398, 54);
        Controls.Add(hint);
        var disable = Button(profile == null ? "停用" : "沿用全域", 20);
        disable.Click += delegate { Apply(0); };
        var cancel = Button("取消", 222);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        var save = Button("套用", 324);
        save.ForeColor = SettingsWindow.Accent;
        save.Click += delegate { Apply(Choice()); };
        AcceptButton = save;
    }

    private Button Button(string text, int x)
    {
        var button = new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = SettingsWindow.CardColor };
        button.FlatAppearance.BorderColor = SettingsWindow.Rule;
        button.SetBounds(x, 194, 94, 36);
        Controls.Add(button);
        return button;
    }
    private void Add(int value)
    {
        values.Add(value);
        key.Items.Add(profile != null && value == 0 ? "沿用全域" : ShortcutMap.Label(value));
    }
    private int Choice()
    {
        int value = values[key.SelectedIndex];
        if (value == 0 || ShortcutMap.Mouse(value)) return value;
        for (int i = 0; i < modifiers.Length; i++) if (modifiers[i].Checked) value |= 256 << i;
        return value;
    }
    private void RefreshChoice()
    {
        int value = Choice();
        foreach (var check in modifiers) check.Enabled = value != 0 && !ShortcutMap.Mouse(value);
        preview.Text = profile != null && value == 0 ? "沿用全域 · " + ShortcutMap.Label(overlay.Shortcuts[action]) : ShortcutMap.Label(value);
    }
    private void Apply(int value)
    {
        string error = profile == null ? overlay.ChangeShortcut(action, value) : overlay.SetProfileKey(profile, value);
        if (error == null) DialogResult = DialogResult.OK;
        else MessageBox.Show(this, error, "無法設定快捷鍵", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
