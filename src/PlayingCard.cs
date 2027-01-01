using System;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading.Tasks;
using Microsoft.Win32;
using Api = SyncedLyrics.SpotifyQueueApi;
using Track = SyncedLyrics.Track;

internal sealed partial class Overlay
{
    private PlayingCard playingCard;
    private Point? cardPosition;
    internal int CardScale = 100;
    internal bool CardGradient = true;
    internal int CardTransparency = 21;
    internal const int MaxCardTransparency = 35;

    internal bool SetCardGradient(bool enabled)
    {
        CardGradient = enabled;
        SaveCardSurface();
        return enabled;
    }

    internal void SetCardTransparency(int percent)
    {
        if (CardTransparency == percent || percent < 0 || percent > MaxCardTransparency) return;
        CardTransparency = percent;
        SaveCardSurface();
    }

    private void SaveCardSurface()
    {
        if (playingCard != null && !playingCard.IsDisposed)
            playingCard.SetSurface(CardGradient, CardTransparency);
        SaveCard();
    }

    internal void SetCardScale(int percent)
    {
        if (CardScale == percent) return;
        CardScale = percent;
        if (playingCard != null && !playingCard.IsDisposed) playingCard.ResizeCard(percent);
        SaveCard();
    }

    internal bool CardEnabled { get { return syncedLyrics.WantArtwork; } }

    internal bool CardFollowsLyrics = true;

    internal bool SetCardFollowsLyrics(bool enabled)
    {
        CardFollowsLyrics = enabled;
        SaveCard();
        if (CardEnabled) RefreshCard();
        return enabled;
    }

    internal bool CardFollowsGame { get; private set; }

    internal bool SetCardFollowsGame(bool enabled)
    {
        CardFollowsGame = enabled;
        RefreshCardInput();
        SaveCard();
        return enabled;
    }

    private void RefreshCardInput()
    {
        if (playingCard != null && !playingCard.IsDisposed)
            playingCard.SetPassThrough(CardFollowsGame && Shortcuts.GameMode);
    }

    private void LoadCard()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey + @"\PlayingCard"))
            {
                if (key == null) return;
                CardFollowsLyrics = !object.Equals(key.GetValue("FollowLyrics"), 0);
                CardFollowsGame = object.Equals(key.GetValue("FollowGameMode"), 1);
                CardGradient = !object.Equals(key.GetValue("Gradient"), 0);
                object transparency = key.GetValue("Transparency");
                if (transparency is int && (int)transparency >= 0 && (int)transparency <= MaxCardTransparency)
                    CardTransparency = (int)transparency;
                object scale = key.GetValue("Scale");
                if (scale is int && (int)scale >= 70 && (int)scale <= 150) CardScale = (int)scale;
                syncedLyrics.WantArtwork = object.Equals(key.GetValue("Enabled"), 1);
                if (key.GetValue("X") is int && key.GetValue("Y") is int)
                    cardPosition = new Point((int)key.GetValue("X"), (int)key.GetValue("Y"));
            }
        }
        catch (Exception) { syncedLyrics.WantArtwork = false; }
    }

    private void SaveCard()
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey + @"\PlayingCard"))
            {
                key.SetValue("Enabled", CardEnabled ? 1 : 0);
                key.SetValue("Scale", CardScale);
                key.SetValue("Gradient", CardGradient ? 1 : 0);
                key.SetValue("Transparency", CardTransparency);
                key.SetValue("FollowLyrics", CardFollowsLyrics ? 1 : 0);
                key.SetValue("FollowGameMode", CardFollowsGame ? 1 : 0);
                if (cardPosition.HasValue)
                {
                    key.SetValue("X", cardPosition.Value.X);
                    key.SetValue("Y", cardPosition.Value.Y);
                }
            }
        }
        catch (Exception) { Hint("目前播放小卡", "無法儲存小卡設定"); }
    }

    internal bool SetCardEnabled(bool enabled)
    {
        syncedLyrics.WantArtwork = enabled;
        if (!enabled)
        {
            if (playingCard != null) playingCard.Dispose();
            playingCard = null;
        }
        SaveCard();
        if (enabled) RefreshCard();
        return enabled;
    }

    private void RefreshCard()
    {
        if (!CardEnabled) return;
        var current = syncedLyrics.CardTrack;
        if (CardFollowsLyrics)
        {
            // A skip can briefly lack metadata. Keep the existing frame until the
            // media clock settles, but never override an explicit hide or pause.
            if (Visible && current == null && syncedLyrics.CardTrackPending)
            {
                if (playingCard != null) playingCard.StopSpectrum();
                return;
            }
            bool ownPause = playingCard != null && !playingCard.IsDisposed && playingCard.KeepCardPause(current);
            if (!Visible || current == null || (!current.Playing && !ownPause))
            {
                if (playingCard != null && !playingCard.IsDisposed) playingCard.SetShown(false, true);
                return;
            }
        }
        if (playingCard == null || playingCard.IsDisposed)
        {
            playingCard = new PlayingCard(syncedLyrics, cardPosition, p => { cardPosition = p; SaveCard(); }, CardScale);
            playingCard.SetSurface(CardGradient, CardTransparency);
            RefreshCardInput();
        }
        playingCard.SetShown(true, CardFollowsLyrics);
        playingCard.UpdateTrack(current, Styled ? activeProfile[21] : syncedLyrics.Presentation[6], Shortcuts.GameMode);
    }
}

internal sealed class PlayingCard : Form
{
    private readonly SyncedLyrics source;
    private readonly Action<Point> moved;
    private readonly ToolTip tip = new ToolTip { ShowAlways = true };
    private Track track;
    private Bitmap cover;
    private CardPalette palette = CardPalette.Neutral, previousPalette = CardPalette.Neutral;
    private bool loadingCover, saving, dragging, adjusting;
    private Point dragStart;
    private int coverAttempts, lastCoverRevision;
    private long nextCoverRead;
    private Bitmap cachedCover;
    private Track cachedSong;
    private CardPalette cachedPalette;
    private volatile int generation, coverVersion;
    private int progress, pressed, hover = -1;
    private double progressFraction;
    private Api.LibraryState library, pressedState;
    private DateTime checkAt = DateTime.MaxValue, nextRead, retryAfter;
    private bool retriedAuth;
    private Point grab;
    private string status;

    protected override bool ShowWithoutActivation { get { return true; } }
    private bool passThrough;
    private int inputEpoch;

    private void CancelInteraction()
    {
        pressed = -1;
        pressedState = null;
        adjusting = false;
        Cursor = Cursors.Default;
        ClearHover();
        CancelPreview();
    }

    internal void SetPassThrough(bool enabled)
    {
        if (passThrough == enabled) return;
        passThrough = enabled;
        inputEpoch++;
        CancelInteraction();
        if (IsHandleCreated) UpdateStyles();
    }

    protected override CreateParams CreateParams
    {
        // Request TOPMOST at creation. Form.TopMost calls SetWindowPos without NOACTIVATE.
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00080000 | 0x80 | 0x08;
            if (passThrough) cp.ExStyle |= 0x20; // WS_EX_TRANSPARENT on a layered window
            return cp;
        }
    }

    private int cardDpi = 96, percent;
    private Point preferred;

    // Only an unplaced card avoids the taskbar. A saved point belongs to the full monitor.
    private bool placed;

    private static Size CardSize(int dpi, int value, Rectangle bounds)
    {
        double scale = Math.Min(dpi * value / 9600.0, Math.Min(bounds.Width / 440.0, bounds.Height / 76.0));
        return new Size((int)Math.Round(440 * scale), (int)Math.Round(76 * scale));
    }

    internal void ResizeCard(int value)
    {
        ClearHover();
        SetTimeX(-1);
        percent = value;
        var screen = Screen.FromPoint(dragging ? Cursor.Position : preferred);
        var area = placed || dragging ? screen.Bounds : screen.WorkingArea;
        FitCard(area);
        Location = Overlay.ClampLocation(dragging ? Location : preferred, Size, area);
        Invalidate();
    }

    private void FitCard(Rectangle area)
    {
        Size size = CardSize(cardDpi, percent, area);
        if (ClientSize == size) return;
        if (dragging && Width > 0 && Height > 0)
            grab = new Point(grab.X * size.Width / Width, grab.Y * size.Height / Height);
        progress = (int)(progressFraction * (size.Width - size.Height));
        ClientSize = size;
    }

    internal PlayingCard(SyncedLyrics lyrics, Point? position, Action<Point> remember, int scale = 100)
    {
        percent = scale;
        transition.Tick += AdvanceFade;
        source = lyrics;
        moved = remember;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        SetStyle(ControlStyles.Opaque, true);
        BackColor = Color.FromArgb(28, 28, 28);
        placed = position.HasValue;
        var area = placed ? Screen.FromPoint(position.Value).Bounds : Screen.PrimaryScreen.WorkingArea;
        preferred = position ?? area.Location;
        Location = area.Location;
        using (var graphics = CreateGraphics())
            cardDpi = (int)Math.Round(graphics.DpiX);
        FitCard(area);
        int margin = Height / 4;
        preferred = position ?? new Point(area.Left + margin, area.Bottom - Height - margin);
        Location = Overlay.ClampLocation(preferred, Size, area);
    }

    private readonly LyricsFrame.Layer cardLayer = new LyricsFrame.Layer();
    private Bitmap content;

    // Mask the complete frame once so the two sides of a crossfade share one smooth edge.
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 0 || Height <= 0 || IsDisposed) return;
        if (content == null || content.Size != ClientSize)
        {
            if (content != null) content.Dispose();
            content = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        }
        CardPalette colors = PaintContent(content);
        using (var g = Graphics.FromImage(content)) DrawCard(g, colors);
        LyricsFrame.PresentLayer(Handle, ClientSize, visibilityAlpha, PaintCapsule, null, cardLayer);
    }

    private void PaintCapsule(Graphics g)
    {
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (var texture = new TextureBrush(content, WrapMode.Clamp))
        using (var path = new GraphicsPath())
        {
            path.AddArc(0, 0, Height, Height, 90, 180);
            path.AddArc(Width - Height, 0, Height, Height, 270, 180);
            path.CloseFigure();
            g.FillPath(texture, path);
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x02e0 || m.Msg == 0x007e || m.Msg == 0x001a)
        {
            if (m.Msg == 0x02e0)
            {
                cardDpi = m.WParam.ToInt32() & 0xffff;
            }
            ResizeCard(percent);
        }
        if (m.Msg == 0x21) m.Result = (IntPtr)3; // MA_NOACTIVATE
    }

    private static bool Same(Track a, Track b)
    {
        return a == b || (a != null && b != null && a.Player == b.Player && a.Title == b.Title &&
            a.Artist == b.Artist && a.Album == b.Album && Math.Round(a.Length) == Math.Round(b.Length));
    }

    private readonly Timer transition = new Timer { Interval = 16 };
    private readonly System.Diagnostics.Stopwatch clock = new System.Diagnostics.Stopwatch();
    private Bitmap outgoing;
    private int fadeOutMs, fadeInMs;
    private bool artOnly;

    // Flatten the visible content before replacing it. Rapid skips never queue previous tracks.
    private void BeginFade(int speed, bool artwork)
    {
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        if (!artwork && outgoing != null && !artOnly && clock.ElapsedMilliseconds < fadeOutMs) return;
        var frame = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        previousPalette = PaintContent(frame);
        if (outgoing != null) outgoing.Dispose();
        outgoing = frame;
        artOnly = artwork;
        // A slow thumbnail never holds up the title. Fade in the placeholder after this bounded lead.
        fadeOutMs = artwork ? 0 : speed == 0 ? 65 : speed == 2 ? 140 : 100;
        fadeInMs = speed == 0 ? 90 : speed == 2 ? 196 : 140;
        clock.Restart();
        UpdateAnimation();
    }

    // The layer alpha is independent of the content crossfade and the glass material.
    private readonly Stopwatch visibilityClock = new Stopwatch();
    private byte visibilityAlpha = 255, visibilityFrom, visibilityTarget = 255;
    private int visibilityDuration;
    private bool followsLyrics;
    private Track pauseRequest;
    private long pauseDeadline;
    private bool pauseObserved;
    private int commandId;

    internal bool KeepCardPause(Track current)
    {
        if (pauseRequest == null) return false;
        if (current == null || !Same(pauseRequest, current) || pauseRequest.ArtworkSession != current.ArtworkSession ||
            (!pauseObserved && Stopwatch.GetTimestamp() > pauseDeadline) || (pauseObserved && current.Playing))
        {
            pauseRequest = null;
            return false;
        }
        if (!current.Playing && !current.Paused) { pauseRequest = null; return false; }
        if (current.Paused) pauseObserved = true;
        return pauseObserved;
    }

    internal void SetShown(bool show, bool linked)
    {
        if (!show || !linked) pauseRequest = null;
        followsLyrics = linked;
        byte target = show ? (byte)255 : (byte)0;
        if (target == visibilityTarget && (Visible || !show)) return;
        if (!show)
        {
            StopSpectrum();
            inputEpoch++;
            CancelInteraction();
        }
        visibilityFrom = Visible ? visibilityAlpha : linked ? (byte)0 : (byte)255;
        visibilityTarget = target;
        visibilityAlpha = visibilityFrom;
        visibilityDuration = Math.Max(1, 180 * Math.Abs(target - visibilityFrom) / 255);
        if (!show && visibilityAlpha == 0) { Hide(); return; }
        visibilityClock.Restart();
        UpdateAnimation();
        Invalidate();
    }

    private async Task CardCommand(int command)
    {
        var song = track;
        if (!followsLyrics || command != SyncedLyrics.TogglePlayback || song == null || song.ArtworkSession == null)
        {
            await source.SendCommand(command);
            return;
        }
        bool pausing = song.Playing;
        int id = pausing ? ++commandId : commandId;
        if (pausing)
        {
            // PlaybackChanged can precede the async result. Limit attribution to this request.
            pauseRequest = song;
            pauseObserved = false;
            pauseDeadline = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
        }
        bool sent = await source.SendCommand(command, song);
        if (!sent && id == commandId && pausing) pauseRequest = null;
    }

    private CardSpectrum spectrum;
    private readonly float[] bars = new float[5];
    private object audioSession;
    private string audioApp;

    internal void StopSpectrum()
    {
        if (spectrum == null) return;
        spectrum.Stop();
        spectrum = null;
        audioSession = null;
        audioApp = null;
        Array.Clear(bars, 0, bars.Length);
        if (Visible && !Disposing && !IsDisposed) Invalidate();
    }

    private void UpdateSpectrum()
    {
        if (Disposing || IsDisposed || !Visible || visibilityTarget == 0 || track == null || !track.Playing ||
            track.ArtworkSession == null || track.Player != SyncedLyrics.SpotifyPlayer || !CardSpectrum.Supported(track.AudioApp))
        {
            StopSpectrum();
            return;
        }
        if (spectrum != null && audioSession == track.ArtworkSession && audioApp == track.AudioApp) return;
        StopSpectrum();
        audioSession = track.ArtworkSession;
        audioApp = track.AudioApp;
        spectrum = new CardSpectrum(worker => {
            try
            {
                BeginInvoke(new Action(delegate {
                    if (worker != spectrum || IsDisposed) return;
                    worker.CopyTo(bars);
                    Invalidate();
                }));
            }
            catch (InvalidOperationException) { } // Card closed during notification.
        });
        spectrum.Start(audioApp);
    }

    private void UpdateAnimation()
    {
        if (Disposing || IsDisposed) return;
        if (!Visible || (outgoing == null && visibilityAlpha == visibilityTarget))
        {
            transition.Stop();
            return;
        }
        transition.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible && !Disposing && !IsDisposed)
        {
            inputEpoch++;
            CancelInteraction();
            EndFade();
        }
        base.OnVisibleChanged(e);
        UpdateSpectrum();
        UpdateAnimation();
    }

    private void AdvanceFade(object sender, EventArgs args)
    {
        if (visibilityAlpha != visibilityTarget)
        {
            double t = Math.Min(1, visibilityClock.Elapsed.TotalMilliseconds / visibilityDuration);
            visibilityAlpha = (byte)Math.Round(visibilityFrom + (visibilityTarget - visibilityFrom) * t * t * (3 - 2 * t));
        }
        if (visibilityAlpha == 0 && visibilityTarget == 0) { Refresh(); Hide(); return; }
        if (outgoing != null && clock.ElapsedMilliseconds >= fadeOutMs + fadeInMs) EndFade();
        UpdateAnimation();
        Invalidate();
    }

    private void EndFade()
    {
        transition.Stop();
        clock.Reset();
        if (outgoing != null) outgoing.Dispose();
        outgoing = null;
    }

    private bool gameMode;

    internal void UpdateTrack(Track next, int speed, bool game = false)
    {
        bool changed = !Same(track, next);
        bool sourceChanged = track != null && next != null && track.ArtworkSession != next.ArtworkSession;
        bool redraw = changed || sourceChanged || (next != null && track.Playing != next.Playing);
        if (gameMode != game || redraw) ClearHover();
        gameMode = game;
        if ((changed || sourceChanged) && Visible) BeginFade(speed, false);
        if (changed || next == null || track.Length != next.Length) SetTimeX(-1);
        if (changed || sourceChanged) ResetCover(next);
        track = next;
        if (scrubbing != null && !CanSeek(scrubbing)) CancelPreview();
        if (changed)
        {
            generation++;
            library = pressedState = null;
            retriedAuth = false;
            checkAt = DateTime.UtcNow.AddMilliseconds(400);
            pressed = -1;
            status = null;
        }
        if (!Visible) { Show(); redraw = true; }
        else if (redraw) UpdateAnimation();
        UpdateSpectrum();
        if (library != null && (!Api.CanSave || library.Version != Api.LibraryVersion))
        {
            library = null;
            ClearHover();
            redraw = true;
        }
        if (Eligible && !saving && Api.CanSave && DateTime.UtcNow >= checkAt &&
            DateTime.UtcNow >= nextRead && DateTime.UtcNow >= retryAfter) CheckHeart(null);
        if (track != null && track.Artwork != null && cover == null && !loadingCover &&
            (coverAttempts < 6 || track.ArtworkRevision != lastCoverRevision) &&
            Stopwatch.GetTimestamp() >= nextCoverRead)
            LoadCover(track.Artwork, coverVersion, speed);
        progressFraction = track == null || track.Length <= 0 ? 0 :
            Math.Max(0, Math.Min(1, track.PositionAt(DateTimeOffset.UtcNow) / track.Length));
        int value = (int)(progressFraction * (Width - Height));
        if (redraw || value != progress) { progress = value; Invalidate(); }
    }

    private sealed class CardPalette
    {
        internal readonly ColorBlend Surface;
        internal readonly Color Ink, Secondary, Accent, Tint;
        internal static readonly CardPalette Neutral = new CardPalette(.36, 0, 0, 0);

        private static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        // OKLCH sampling and album field adapted from Melos (see Melos.NOTICE.txt).
        private struct Sample
        {
            internal double L, C, H, Alpha;
            private static double Linear(byte channel)
            {
                double v = channel / 255.0;
                return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            internal Sample(Color color)
            {
                Alpha = color.A / 255.0;
                double r = Linear(color.R), g = Linear(color.G), b = Linear(color.B);
                double l = Math.Pow(.4122214708*r + .5363325363*g + .0514459929*b, 1.0/3);
                double m = Math.Pow(.2119034982*r + .6806995451*g + .1073969566*b, 1.0/3);
                double s = Math.Pow(.0883024619*r + .2817188376*g + .6299787005*b, 1.0/3);
                L = .2104542553*l + .793617785*m - .0040720468*s;
                double x = 1.9779984951*l - 2.428592205*m + .4505937099*s;
                double y = .0259040371*l + .7827717662*m - .808675766*s;
                C = Math.Sqrt(x*x + y*y);
                H = (Math.Atan2(y, x)*180/Math.PI + 360) % 360;
            }
        }

        private static int Channel(double linear)
        {
            double v = linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
            return (int)Math.Round(255 * Math.Max(0, Math.Min(1, v)));
        }

        // Reduce chroma at the sRGB boundary instead of clipping the hue.
        private static Color Tone(double lightness, double chroma, double degrees)
        {
            double cos = Math.Cos(degrees * Math.PI / 180), sin = Math.Sin(degrees * Math.PI / 180);
            for (;; chroma *= .88)
            {
                double a = chroma * cos, b = chroma * sin;
                double l = Math.Pow(lightness + .3963377774*a + .2158037573*b, 3);
                double m = Math.Pow(lightness - .1055613458*a - .0638541728*b, 3);
                double s = Math.Pow(lightness - .0894841775*a - 1.291485548*b, 3);
                double red = 4.0767416621*l - 3.3077115913*m + .2309699292*s;
                double green = -1.2684380046*l + 2.6097574011*m - .3413193965*s;
                double blue = -.0041960863*l - .7034186147*m + 1.707614701*s;
                if (chroma < .0001 || (red >= 0 && green >= 0 && blue >= 0 && red <= 1 && green <= 1 && blue <= 1))
                    return Color.FromArgb(Channel(red), Channel(green), Channel(blue));
            }
        }

#if ISOLATED_TESTS
        internal readonly double[] Pigments;
#endif
        private CardPalette(double brightness, double chroma, double hue, double edge, double edgeChroma = 0)
        {
#if ISOLATED_TESTS
            Pigments = new[] { brightness, chroma, hue, edge };
#endif
            bool light = brightness >= .69;
            double shift = light ? .32 * (brightness - .82) : Math.Max(-.09, .41 * (brightness - .45));
            double middleHue = hue + (edge - hue) * .10;
            Tint = Tone((light ? .87 : .33) + shift, Math.Min(chroma, .11), hue);
            Color middle = Tone((light ? .90 : .26) + shift, Math.Min(chroma * .78, .09), middleHue);
            Color end = Tone((light ? .93 : .21) + shift, Math.Min(edgeChroma * .66, .075), edge);
            Surface = new ColorBlend { Positions = new[] { 0f, .46f, 1f }, Colors = new[] { Tint, middle, end } };
            Ink = light ? Color.FromArgb(14, 14, 14) : Color.White;
            Secondary = Mix(Ink, middle, light ? .09 : .06);
            Accent = Tone(light ? .31 : .90, Math.Min(chroma, .085), hue);
        }

        private static double Delta(double a, double b) { return (a - b + 540) % 360 - 180; }

        internal static CardPalette FromCover(Bitmap image)
        {
            const int side = 32, bins = 36;
            var samples = new Sample[side * side];
            double area = 0, brightness = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                var p = new Sample(image.GetPixel((2*(i%side)+1)*image.Width/(2*side),
                    (2*(i/side)+1)*image.Height/(2*side)));
                samples[i] = p;
                area += p.Alpha;
                brightness += p.L * p.Alpha;
            }
            if (area < 1) return Neutral;
            brightness /= area;
            var weights = new double[bins];
            var support = new double[bins];
            var chroma = new double[bins];
            var angle = new double[bins];
            var edge = new double[bins];
            var right = new double[bins];
            var saturation = new double[bins];
            for (int i = 0; i < samples.Length; i++)
            {
                var p = samples[i];
                if (p.Alpha == 0 || p.C < .019 || p.L < .085 || p.L > .98) continue;
                int x = i % side, y = i / side, coherent = 0;
                for (int j = 0; j < 4; j++)
                {
                    int k = i + (j == 0 ? -1 : j == 1 ? 1 : j == 2 ? -side : side);
                    if (k < 0 || k >= samples.Length || Math.Abs(k % side - x) > 1) continue;
                    var n = samples[k];
                    if (n.Alpha > .4 && n.C >= .015 && Math.Abs(Delta(n.H, p.H)) < 32) coherent++;
                }
                // Saturation is a bounded tie-breaker. A broad warm field still wins.
                double w = p.Alpha * (.42 + .145 * coherent) * (.76 + .24 * Math.Min(1, p.C / .12));
                if (x >= 9 && x < 23 && y >= 5 && y < 27 && p.H >= 24 && p.H <= 76 &&
                    p.L > .38 && p.L < .87 && p.C < .18) w *= .54;
                int center = (int)Math.Round(p.H / 10);
                for (int j = -3; j <= 3; j++)
                {
                    int bin = (center + j + bins) % bins;
                    double d = Delta(p.H, bin * 10);
                    double vote = w * Math.Max(0, 1 - d*d/1225);
                    weights[bin] += vote;
                    support[bin] += p.Alpha * (.25 * coherent);
                    chroma[bin] += vote * p.C;
                    angle[bin] += vote * d;
                    if (x >= 22) { edge[bin] += vote * d; right[bin] += vote; saturation[bin] += vote * p.C; }
                }
            }
            int best = 0;
            for (int i = 1; i < bins; i++)
                if (weights[i] > weights[best]) best = i;
            double total = weights[best];
            if (total == 0 || support[best] < .055 * area) return new CardPalette(brightness, 0, 0, 0);
            double hue = best * 10 + angle[best] / total;
            double strength = Math.Min(1, support[best] / (.25 * area));
            double mainC = chroma[best] / total * strength;
            // A coherent second field can tint the far end without replacing the main hue.
            int second = best;
            for (int i = 0; i < bins; i++)
                if (support[i] >= .07 * area && right[i] > right[second]) second = i;
            double weight = right[second];
            if (weight <= .04 * area) return new CardPalette(brightness, mainC, hue, hue, mainC);
            double blend = Math.Min(.92, (weight / area - .04) / .16);
            double edgeHue = hue + Delta(second * 10 + edge[second] / weight, hue) * blend;
            double edgeC = mainC + (saturation[second] / weight - mainC) * blend;
            return new CardPalette(brightness, mainC, hue, edgeHue, edgeC);
        }
    }

    // Keep one decoded cover for a quick return or a momentary metadata gap.
    // Swap ownership rather than sharing bitmaps between the cache and the renderer.
    private void ResetCover(Track next)
    {
        coverVersion++;
        loadingCover = false;
        coverAttempts = 0;
        nextCoverRead = 0;
        bool reuse = cachedCover != null && next != null && cachedSong.ArtworkSession == next.ArtworkSession &&
            Same(cachedSong, next) && cachedSong.Length == next.Length && next.Length > 0;
        Bitmap previous = cover;
        var previousColors = palette;
        cover = reuse ? cachedCover : null;
        palette = reuse ? cachedPalette : CardPalette.Neutral;
        if (reuse) { cachedCover = null; cachedSong = null; }
        if (previous == null) return;
        if (cachedCover != null) cachedCover.Dispose();
        cachedCover = previous;
        cachedSong = track;
        cachedPalette = previousColors;
    }

    private async void LoadCover(Func<Bitmap> read, int version, int speed)
    {
        loadingCover = true;
        lastCoverRevision = track.ArtworkRevision;
        coverAttempts = Math.Min(6, coverAttempts + 1);
        Bitmap image = null;
        try { image = await Task.Run(() => version == coverVersion ? read() : null).ConfigureAwait(false); }
        catch (Exception) { } // SMTC may expose a thumbnail before its stream is ready.
        // A WinForms timer must be started on the card's message loop, even if the
        // caller had no WinForms synchronization context. Keep ownership until accepted.
        try
        {
            Invoke(new Action(delegate
            {
                if (Disposing || IsDisposed || version != coverVersion) return;
                loadingCover = false;
                if (image == null)
                {
                    // Existing UI refreshes pick up the latest thumbnail. No retry timer.
                    // After six attempts, only a fresh SMTC metadata notification can retry.
                    nextCoverRead = Stopwatch.GetTimestamp() + (Stopwatch.Frequency << (coverAttempts - 1)) / 4;
                    return;
                }
                ApplyCover(image, speed);
                image = null;
            }));
        }
        catch (InvalidOperationException) { } // Window closed during decode.
        finally { if (image != null) image.Dispose(); }
    }

    private void ApplyCover(Bitmap image, int speed)
    {
        // Late art dissolves over the same song without fading its text a second time.
        if (outgoing == null || clock.ElapsedMilliseconds > fadeOutMs)
            BeginFade(speed, true);
        palette = CardPalette.FromCover(image);
        cover = image;
        Invalidate();
    }

    private bool Eligible { get { return track != null && track.Player == SyncedLyrics.SpotifyPlayer && track.Length > 0; } }
    private static readonly int[] Commands = { SyncedLyrics.PreviousTrack, SyncedLyrics.TogglePlayback, SyncedLyrics.NextTrack };
    private void ClearHover()
    {
        if (hover < 0) return;
        hover = -1;
        tip.SetToolTip(this, null);
        Invalidate();
    }

    // Reserve the same lane throughout fades so neither title can overlap the wave.
    private const int InfoRight = 240, ControlsLeft = 276;

    private string TrackHint()
    {
        if (track == null) return null;
        float s = Height / 76f;
        using (var g = CreateGraphics())
        using (var title = new Font("Microsoft JhengHei UI", 16 * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var artist = new Font("Microsoft JhengHei UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            if (status == null && g.MeasureString(track.Title, title).Width <= (InfoRight - 80) * s &&
                g.MeasureString(track.Artist, artist).Width <= (InfoRight - 81) * s) return null;
            return track.Title + " — " + track.Artist;
        }
    }

    // Hit testing and painting use the same logical coordinates at every DPI.
    private int Part(int x)
    {
        int logical = x * 440 / Width;
        return logical < ControlsLeft ? 0 : logical < 312 ? 1 : logical < 348 ? 2 : logical < 384 ? 3 : 4;
    }

    private Track scrubbing;
    private double previewFraction;
    private bool seekPending;

    private int timeX = -1;

    private void SetTimeX(int x)
    {
        if (timeX == x) return;
        timeX = x;
        Invalidate();
    }

    private double FractionAt(int x)
    {
        return Math.Max(0, Math.Min(1, (x - Height / 2.0) / (Width - Height)));
    }

    private static string TimeLabel(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Floor(seconds));
        return time.ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");
    }

    private string PreviewTime()
    {
        if (timeX < 0 || track == null || !(track.Length > 0 && track.Length < 86400)) return null;
        double fraction = scrubbing == null ? FractionAt(timeX) : previewFraction;
        return TimeLabel(track.Length * fraction) + " / " + TimeLabel(track.Length);
    }

    // Paint inside the existing alpha surface: no popup HWND, focus or extra hit area.
    private void DrawTime(Graphics g, float scale)
    {
        string label = PreviewTime();
        if (label == null) return;
        using (var font = new Font("Segoe UI", Math.Max(10f, 13 * scale), FontStyle.Bold, GraphicsUnit.Pixel))
        using (var format = new StringFormat(StringFormatFlags.NoWrap))
        using (var bubble = new GraphicsPath())
        using (var background = new SolidBrush(Color.FromArgb(238, 18, 21, 26)))
        {
            format.Alignment = format.LineAlignment = StringAlignment.Center;
            float h = Math.Max(16, 19 * scale), y = Height - 7 * scale - h;
            float w = g.MeasureString(label, font).Width + 14 * scale;
            float inset = Height / 3f;
            float x = Math.Max(inset, Math.Min(Width - inset - w, timeX - w / 2));
            bubble.AddArc(x, y, h, h, 90, 180);
            bubble.AddArc(x + w - h, y, h, h, 270, 180);
            bubble.CloseFigure();
            g.FillPath(background, bubble);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.DrawString(label, font, Brushes.White, new RectangleF(x, y, w, h), format);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        ClearHover();
        if (scrubbing == null) SetTimeX(-1);
        base.OnMouseLeave(e);
    }

    private bool OnBar(Point p)
    {
        return p.Y >= Height - Math.Max(9, Height * 12 / 76) && p.X >= Height / 2 && p.X <= Width - Height / 2;
    }

    private bool CanSeek(Track current)
    {
        return !seekPending && current != null && current.Length > 0 && current.Seek != null &&
            Same(track, current) && track.Seek != null && track.Seek.Session == current.Seek.Session &&
            track.Seek.Start == current.Seek.Start && track.Seek.End == current.Seek.End;
    }

    private void Preview(int x)
    {
        if (!CanSeek(scrubbing)) { CancelPreview(); return; }
        previewFraction = scrubbing.Seek.Clamp(FractionAt(x));
        timeX = Math.Max(0, Math.Min(Width, x));
        Invalidate();
    }

    private void CancelPreview()
    {
        scrubbing = null;
        timeX = -1;
        Capture = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (visibilityTarget == 0 || passThrough) return;
        if (e.Button == MouseButtons.Middle)
        {
            bool enter = !adjusting;
            CancelInteraction();
            adjusting = enter;
            if (enter) Cursor = Cursors.SizeAll;
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (adjusting)
        {
            grab = e.Location;
            dragStart = Location;
            dragging = true;
            Capture = true;
            return;
        }
        if (OnBar(e.Location))
        {
            ClearHover();
            pressed = -1;
            if (!CanSeek(source.CardTrack)) return;
            scrubbing = track;
            Capture = true;
            Preview(e.X);
            return;
        }
        SetTimeX(-1);
        pressed = Part(e.X);
        if (pressed == 0) { pressed = -1; Capture = false; return; }
        pressedState = library;
        if (pressed == 4 && saving) pressed = -1;
        Capture = true;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture)
        {
            pressed = -1;
            if (dragging) { dragging = false; Location = dragStart; }
            if (scrubbing != null) { scrubbing = null; SetTimeX(-1); }
        }
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (visibilityTarget == 0 || passThrough) return;
        if (scrubbing != null) { Preview(e.X); return; }
        if (dragging)
        {
            Point p = PointToScreen(e.Location);
            var area = Screen.FromPoint(p).Bounds;
            FitCard(area);
            Location = Overlay.ClampLocation(new Point(p.X - grab.X, p.Y - grab.Y), Size, area);
            return;
        }
        if (adjusting) return;
        if (!ClientRectangle.Contains(e.Location)) { ClearHover(); SetTimeX(-1); return; }
        if (OnBar(e.Location))
        {
            SetTimeX(track != null && track.Length > 0 ? e.X : -1);
            int bar = CanSeek(source.CardTrack) ? 5 : 6;
            if (hover == bar) return;
            ClearHover();
            hover = bar;
            Cursor = bar == 5 ? Cursors.Hand : Cursors.Default;
            tip.SetToolTip(this, null);
            return;
        }
        SetTimeX(-1);
        int part = Part(e.X);
        if (part == hover) return;
        hover = part;
        Invalidate();
        Cursor = part == 0 ? Cursors.Default : Cursors.Hand;
        string hint = part == 0 ? TrackHint() : null;
        if (part == 4 && track != null)
        {
            if (!Eligible) hint = "僅支援可確認的 Spotify 歌曲";
            else if (!Api.CanSave) hint = "授權 Spotify 收藏";
        }
        tip.SetToolTip(this, hint);
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        if (visibilityTarget == 0 || passThrough || e.Button != MouseButtons.Left) return;
        if (scrubbing != null)
        {
            var song = scrubbing;
            Preview(e.X);
            double fraction = previewFraction;
            CancelPreview();
            if (e.Y < 0 || e.Y >= Height || !CanSeek(song) || !CanSeek(source.CardTrack)) return;
            seekPending = true;
            try { await source.SeekCard(song, fraction); }
            finally { seekPending = false; }
            return;
        }
        bool commit = dragging && adjusting && Location != dragStart;
        dragging = false;
        int button = pressed;
        pressed = -1;
        Capture = false;
        if (adjusting)
        {
            if (commit) { placed = true; preferred = Location; moved(Location); }
            return;
        }
        if (OnBar(e.Location) || button != Part(e.X) || !ClientRectangle.Contains(e.Location) || track == null || !Same(track, source.CardTrack)) return;
        if (button >= 1 && button <= Commands.Length)
        {
            await CardCommand(Commands[button - 1]);
            return;
        }
        if (button != 4 || !Eligible || saving || pressedState != library) return;
        if (!Api.CanSave)
        {
            int clickedGeneration = generation;
            SettingsWindow.AuthorizeSpotify(this, true);
            if (IsDisposed || clickedGeneration != generation) return;
            if (!Api.CanSave) { status = "尚未授權"; Invalidate(); return; }
            // Authorization never doubles as a request to change the library.
            checkAt = DateTime.UtcNow;
            return;
        }
        if (DateTime.UtcNow < retryAfter || (library == null && DateTime.UtcNow < nextRead))
        {
            status = "請稍後再查詢";
            Invalidate();
            return;
        }
        CheckHeart(library);
    }

    private async void CheckHeart(Api.LibraryState clicked)
    {
        int version = generation, auth = Api.LibraryVersion, epoch = inputEpoch;
        Track song = track;
        Func<bool> current = () => (clicked == null || epoch == inputEpoch) && generation == version && Same(song, source.CardTrack);
        checkAt = DateTime.MaxValue;
        nextRead = DateTime.UtcNow.AddSeconds(2);
        saving = true;
        status = null;
        ClearHover();
        Invalidate();
        try
        {
            var result = await Api.CheckLibrary(song, current, clicked);
            if (generation != version || auth != Api.LibraryVersion) return;
            library = current() ? result : null;
            if (library != null) retriedAuth = false;
            if (library == null) status = "未確認收藏，按愛心重查";
        }
        catch (Exception ex)
        {
            var web = ex as System.Net.WebException;
            using (var response = web == null ? null : web.Response as System.Net.HttpWebResponse)
            {
                if (auth != Api.LibraryVersion) return;
                // Retry only a state read, never the click that triggered the 401.
                if (response != null && (int)response.StatusCode == 401 && generation == version && !retriedAuth)
                {
                    retriedAuth = true;
                    checkAt = nextRead;
                }
                if (response != null && (int)response.StatusCode == 429)
                {
                    int seconds;
                    if (!int.TryParse(response.Headers["Retry-After"], out seconds)) seconds = 30;
                    retryAfter = DateTime.UtcNow.AddSeconds(Math.Max(2, seconds));
                }
            }
            if (generation == version)
            {
                library = null;
                status = Api.CanSave ? "收藏未確認，請稍後重查" : "請重新授權收藏";
            }
        }
        finally
        {
            saving = false;
            if (!IsDisposed) { ClearHover(); Invalidate(); }
        }
    }

    private static void DrawSkip(Graphics g, Brush brush, int center, int direction)
    {
        g.FillPolygon(brush, new Point[] { new Point(center - 6 * direction, 31),
            new Point(center - 6 * direction, 45), new Point(center + 4 * direction, 38) });
        g.FillRectangle(brush, center + 6 * direction - 1, 31, 2, 14);
    }

    private byte surfaceAlpha = 202;
    private bool useGradient = true;

    internal void SetSurface(bool gradient, int transparency)
    {
        byte alpha = (byte)(255 - 255 * transparency / 100);
        if (useGradient == gradient && surfaceAlpha == alpha) return;
        useGradient = gradient;
        surfaceAlpha = alpha;
        glassPalette = null;
        Invalidate();
    }
    private Bitmap glass;
    private CardPalette glassPalette;

    private static void Glow(Graphics g, Rectangle bounds, Color color)
    {
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(bounds);
            using (var brush = new PathGradientBrush(path))
            {
                brush.CenterColor = color;
                brush.SurroundColors = new[] { Color.FromArgb(0, color) };
                g.FillPath(brush, path);
            }
        }
    }

    // Compose the color field on an opaque plane. Apply opacity just once so
    // highlights and the inner rim never build up alpha during a transition.
    private static double LinearLight(double channel)
    {
        double v = channel / 255;
        return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
    }

    private static double Luminance(Color c, double scale, double offset)
    {
        return .2126 * LinearLight(c.R * scale + offset) + .7152 * LinearLight(c.G * scale + offset)
            + .0722 * LinearLight(c.B * scale + offset);
    }

    // Sample the finished glass (including glows) only on a cache miss. Black
    // and white bound desktop luminance after source-over composition.
    private void ProtectLabels(Bitmap plane)
    {
        bool dark = palette.Ink.R > 128;
        double ink = Luminance(palette.Secondary, 1, 0) + .05;
        double limit = (dark ? ink / 4.65 : ink * 4.65) - .05;
        int shade = 0;
        for (int y = 12; y <= 62; y += 10)
            for (int x = 80; x <= InfoRight; x += 10)
            {
                Color pixel = plane.GetPixel(x * Width / 440, y * Height / 76);
                while (shade < 255)
                {
                    double scale = (255 - shade) * surfaceAlpha / 65025.0;
                    double light = Luminance(pixel, scale, dark ? 255 - surfaceAlpha : surfaceAlpha * shade / 255.0);
                    if (dark ? light <= limit : light >= limit) break;
                    shade = Math.Min(255, shade + 8);
                }
            }
        if (shade == 0) return;
        // Feather under the cover and before the controls. Apply on the opaque
        // plane so the user's glass alpha is unchanged even behind the type.
        Color tint = dark ? Color.Black : Color.White;
        Color edge = Color.FromArgb(0, tint), center = Color.FromArgb(shade, tint);
        using (var g = Graphics.FromImage(plane))
        using (var veil = new LinearGradientBrush(new Rectangle(28, 0, 248, 76), edge, edge, 0f))
        {
            veil.InterpolationColors = new ColorBlend {
                Positions = new[] { 0f, .19f, .87f, 1f }, Colors = new[] { edge, center, center, edge } };
            g.ScaleTransform(Width / 440f, Height / 76f);
            g.FillRectangle(veil, 28, 0, 248, 76);
        }
    }

    private Bitmap GlassSurface()
    {
        if (glass != null && glass.Size == ClientSize && glassPalette == palette) return glass;
        if (glass != null) glass.Dispose();
        glassPalette = null;
        glass = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var plane = new Bitmap(Width, Height, glass.PixelFormat))
        using (var opacity = new System.Drawing.Imaging.ImageAttributes())
        using (var target = Graphics.FromImage(glass))
        {
            using (var g = Graphics.FromImage(plane))
            using (var gradient = new LinearGradientBrush(ClientRectangle, BackColor, BackColor, LinearGradientMode.Horizontal))
            using (var rim = new GraphicsPath())
            using (var sheen = new LinearGradientBrush(new Rectangle(0, -1, 440, 78),
                Color.FromArgb(52, Color.White), Color.FromArgb(5, Color.White), LinearGradientMode.Vertical))
            using (var pen = new Pen(sheen, 1f))
            {
                if (useGradient)
                {
                    gradient.InterpolationColors = palette.Surface;
                    g.FillRectangle(gradient, ClientRectangle);
                }
                else g.Clear(palette.Surface.Colors[1]);
                g.ScaleTransform(Width / 440f, Height / 76f);
                if (useGradient)
                {
                    Glow(g, new Rectangle(-90, -65, 324, 165), Color.FromArgb(42, palette.Tint));
                    Glow(g, new Rectangle(125, 15, 295, 140), Color.FromArgb(25, palette.Accent));
                    Glow(g, new Rectangle(208, -40, 310, 80), Color.FromArgb(36, Color.White));
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                rim.AddArc(1, 1, 74, 74, 90, 180);
                rim.AddArc(365, 1, 74, 74, 270, 180);
                rim.CloseFigure();
                g.DrawPath(pen, rim);
            }
            ProtectLabels(plane);
            opacity.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = surfaceAlpha / 255f });
            target.CompositingMode = CompositingMode.SourceCopy;
            target.DrawImage(plane, ClientRectangle, 0, 0, Width, Height, GraphicsUnit.Pixel, opacity);
        }
        glassPalette = palette;
        return glass;
    }

    private CardPalette PaintContent(Bitmap frame)
    {
        long ms = clock.ElapsedMilliseconds;
        bool leaving = outgoing != null && ms < fadeOutMs;
        using (var g = Graphics.FromImage(frame))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            if (leaving) g.Clear(Color.FromArgb(surfaceAlpha, BackColor));
            else DrawContent(g);
        }
        if (outgoing == null) return palette;
        float p = leaving ? (float)ms / fadeOutMs : Math.Min(1f, (float)(ms - fadeOutMs) / fadeInMs);
        p = p * p * (3 - 2 * p);
        if (outgoing.Size != frame.Size)
        {
            var resized = new Bitmap(frame.Width, frame.Height, frame.PixelFormat);
            using (var g = Graphics.FromImage(resized))
            using (var wrap = new System.Drawing.Imaging.ImageAttributes())
            {
                wrap.SetWrapMode(WrapMode.TileFlipXY);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(outgoing, ClientRectangle, 0, 0, outgoing.Width, outgoing.Height, GraphicsUnit.Pixel, wrap);
            }
            outgoing.Dispose();
            outgoing = resized;
        }
        // Interpolate premultiplied channels (including alpha) instead of stacking two translucent surfaces.
        BlendFrame(frame, leaving || artOnly ? outgoing : null, (int)Math.Round(256 * (1 - p)));
        if (artOnly) return p < 0.5f ? previousPalette : palette;
        if (leaving) return p < 0.5f ? previousPalette : CardPalette.Neutral;
        return p < 0.5f ? CardPalette.Neutral : palette;
    }

    private unsafe void BlendFrame(Bitmap frame, Bitmap before, int weight)
    {
        if (weight == 0) return;
        var bits = frame.LockBits(ClientRectangle, System.Drawing.Imaging.ImageLockMode.ReadWrite, frame.PixelFormat);
        System.Drawing.Imaging.BitmapData old = null;
        try
        {
            if (before != null)
                old = before.LockBits(ClientRectangle, System.Drawing.Imaging.ImageLockMode.ReadOnly, before.PixelFormat);
            byte* neutral = stackalloc byte[4];
            neutral[0] = (byte)((BackColor.B * surfaceAlpha + 127) / 255);
            neutral[1] = (byte)((BackColor.G * surfaceAlpha + 127) / 255);
            neutral[2] = (byte)((BackColor.R * surfaceAlpha + 127) / 255);
            neutral[3] = surfaceAlpha;
            for (int y = 0; y < bits.Height; y++)
            {
                byte* dst = (byte*)bits.Scan0 + y * bits.Stride;
                byte* src = old == null ? null : (byte*)old.Scan0 + y * old.Stride;
                for (int x = 0; x < bits.Width * 4; x++)
                {
                    int a = src == null ? neutral[x & 3] : src[x];
                    dst[x] = (byte)((a * weight + dst[x] * (256 - weight) + 128) >> 8);
                }
            }
        }
        finally
        {
            if (old != null) before.UnlockBits(old);
            frame.UnlockBits(bits);
        }
    }


    private void DrawContent(Graphics g)
    {
        float s = Height / 76f;
        g.DrawImageUnscaled(GlassSurface(), 0, 0);
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int d = Height - (int)(16 * s);
        var art = new Rectangle((Height - d) / 2, (Height - d) / 2, d, d);
        if (cover != null)
        {
            using (var brush = new TextureBrush(cover, WrapMode.TileFlipXY))
            {
                brush.TranslateTransform(art.X, art.Y);
                brush.ScaleTransform((float)d / cover.Width, (float)d / cover.Height);
                g.FillEllipse(brush, art);
            }
        }
        else
        {
            using (var brush = new LinearGradientBrush(art, Color.Teal, Color.MidnightBlue, 45f)) g.FillEllipse(brush, art);
            Label(g, "♪", 0, 0, 76, 76, 28, Color.White, true);
        }
        Label(g, track == null ? "等待播放" : track.Title, 80, 12, InfoRight - 80, 27, 16, palette.Ink, false);
        Label(g, status ?? (track == null ? "拖曳移動小卡" : track.Artist), 81, 39, InfoRight - 81, 23, 13,
            status == null ? palette.Secondary : palette.Accent, false);

    }

    private void DrawCard(Graphics g, CardPalette colors)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = Height / 76f;
        g.ScaleTransform(Width / 440f, s);
        if (track != null && hover >= 1 && hover <= 4)
        {
            int center = hover == 4 ? 406 : 294 + (hover - 1) * 36;
            using (var highlight = new SolidBrush(Color.FromArgb(38, colors.Ink)))
                g.FillEllipse(highlight, center - 16, 22, 32, 32);
        }
        // Use the gap between the label and previous-track glyph without changing hit testing.
        if (track != null && track.Playing)
        {
            using (var pen = new Pen(colors.Accent, 2.4f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                const float middle = (InfoRight + ControlsLeft) / 2f;
                for (int i = -2; i <= 2; i++)
                {
                    float x = middle + i * 4.2f;
                    float half = 1.5f + 6.5f * bars[i + 2];
                    g.DrawLine(pen, x, 38 - half, x, 38 + half);
                }
            }
        }
        using (var controls = new SolidBrush(track == null ? colors.Secondary : colors.Ink))
        {
            DrawSkip(g, controls, 294, -1);
            DrawSkip(g, controls, 366, 1);
            if (track != null && track.Playing)
            {
                g.FillRectangle(controls, 324, 30, 4, 16);
                g.FillRectangle(controls, 332, 30, 4, 16);
            }
            else g.FillPolygon(controls, new Point[] { new Point(325, 29), new Point(325, 47), new Point(339, 38) });
        }
        using (var pen = new Pen(library != null && !saving ? colors.Accent : colors.Secondary, 2))
        using (var heart = new GraphicsPath())
        {
            heart.AddBezier(406, 33, 400, 25, 389, 34, 398, 42);
            heart.AddLine(398, 42, 406, 49);
            heart.AddLine(406, 49, 414, 42);
            heart.AddBezier(414, 42, 423, 34, 412, 25, 406, 33);
            heart.CloseFigure();
            pen.LineJoin = LineJoin.Round;
            if (library == null || saving) pen.DashStyle = DashStyle.Dot;
            else if (library.Saved)
                using (var fill = pen.Brush) g.FillPath(fill, heart);
            g.DrawPath(pen, heart);
            pen.DashStyle = DashStyle.Solid;
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.ResetTransform();
            pen.Color = Color.FromArgb(88, colors.Ink);
            pen.Width = 2 * s;
            g.DrawLine(pen, Height / 2, Height - 3 * s, Width - Height / 2, Height - 3 * s);
            pen.Color = colors.Accent;
            int filled = scrubbing == null ? progress : (int)(previewFraction * (Width - Height));
            if (filled > 0) g.DrawLine(pen, Height / 2, Height - 3 * s, Height / 2 + filled, Height - 3 * s);
        }
        if (timeX >= 0) DrawTime(g, s);
    }

    private void Label(Graphics g, string text, int x, int y, int w, int h, int size, Color color, bool center)
    {
        float s = Height / 76f;
        using (var font = new Font("Microsoft JhengHei UI", size * s, size >= 16 ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(color))
        using (var format = new StringFormat(StringFormatFlags.NoWrap))
        {
            format.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
            format.LineAlignment = StringAlignment.Center;
            format.Trimming = StringTrimming.EllipsisCharacter;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.DrawString(text, font, brush, new RectangleF(x*s, y*s, w*s, h*s), format);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            generation++;
            coverVersion++;
            StopSpectrum();
            EndFade();
            transition.Dispose();
            cardLayer.Dispose();
            if (glass != null) glass.Dispose();
            if (content != null) content.Dispose();
            tip.Dispose();
            if (cachedCover != null) cachedCover.Dispose();
            if (cover != null) cover.Dispose();
        }
        base.Dispose(disposing);
    }
}
