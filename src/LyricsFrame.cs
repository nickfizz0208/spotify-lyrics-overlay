using System;
using System.Runtime.CompilerServices;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

internal static class LyricsFrame
{
    [ThreadStatic] private static BitmapData transitionBits;
    [ThreadStatic] private static PointF[] slotCorners;
    [ThreadStatic] private static ColorMatrix slotOpacity;
    [ThreadStatic] private static int[] inkLeft, inkRight;
    [ThreadStatic] private static byte[] shadowSource, shadowHorizontal;

    // Bitmap.Tag belongs to the optional KTV mask. Keep the measured slot with
    // its bitmap even when highlighting is off or the next cue has no translation.
    private sealed class Rows
    {
        internal int Slot, Extra, Count = 3;
        internal float Primary, Context;
        internal bool Centered;
        internal Rectangle Plate;
        internal int Center { get { return Count / 2; } }

        // The wrapped line and its translation sit below the centre row.
        internal int Top(int index) { return index * Slot + (index > Center ? Extra : 0); }
        internal float FontSize(int index) { return index == Center ? Primary : Context; }
    }

    private static readonly ConditionalWeakTable<Bitmap, Rows> layouts = new ConditionalWeakTable<Bitmap, Rows>();

    internal static void SetRows(Bitmap frame, int slot, float primary, float context, bool centered, int count = 3, Rectangle plate = default(Rectangle))
    {
        layouts.Add(frame, new Rows { Slot = slot, Extra = frame.Height - slot * count, Count = count, Plate = plate,
            Primary = primary, Context = context, Centered = centered });
    }

    private static Rows Layout(Bitmap frame)
    {
        Rows rows;
        return layouts.TryGetValue(frame, out rows) ? rows :
            new Rows { Slot = frame.Height / 3, Primary = 1, Context = 1 };
    }

    internal static bool Present(IntPtr window, Size size, Bitmap mask, Bitmap previous = null, float progress = 1,
        int direction = 1, float textScale = 1, bool deeperShadow = false, bool nativeText = false, byte opacity = 255,
        bool centered = true, int tint = 0xFFFFFF, CaptionStyle style = null, int textOpacity = 100, Layer layer = null, int motion = 0, int intensity = 1)
    {
        Rectangle area = mask == null ? Rectangle.Empty : Fit(size, mask, textScale, nativeText, centered);
        Rectangle oldArea = previous == null ? Rectangle.Empty : Fit(size, previous, textScale, nativeText, centered);
        bool slide = nativeText && mask != null && previous != null &&
            (direction != 0 || (area.Size == mask.Size && oldArea.Size == previous.Size)) &&
            progress > 0 && progress < 1 && previous.PixelFormat == PixelFormat.Format32bppPArgb &&
            mask.PixelFormat == PixelFormat.Format32bppPArgb;
        return PresentLayer(window, size, opacity, graphics =>
        {
            if (mask == null || slide) return;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            using (var attributes = new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                if (previous != null)
                    DrawTransition(graphics, size, previous, mask, oldArea, area, progress, direction, nativeText, attributes, IntPtr.Zero, motion, intensity);
                else if (area.Size == mask.Size) graphics.DrawImageUnscaled(mask, area.Location);
                else graphics.DrawImage(mask, area, 0, 0, mask.Width, mask.Height, GraphicsUnit.Pixel, attributes);
            }
        }, pixels =>
        {
            if (mask == null) return;
            if (slide) DrawTransition(null, size, previous, mask, oldArea, area, progress, direction, true, null, pixels, motion, intensity);
            bool scaledCapture = !nativeText && (area.Size != mask.Size || (previous != null && oldArea.Size != previous.Size));
            Rectangle shadow = previous == null ? area : Rectangle.Union(area, oldArea);
            shadow.Inflate(6, 6);
            AddShadow(pixels, size, Rectangle.Intersect(shadow, new Rectangle(Point.Empty, size)), deeperShadow, scaledCapture, tint,
                style, PlateBounds(mask, area), area, textOpacity, previous == null ? 0 : progress);
        }, layer);
    }

    // A still image of the overlay for previews: same fit, shadow, colour and opacity.
    internal static Bitmap Compose(Bitmap frame, Size size, float textScale, bool deeper, int tint, int opacity,
        Color background, bool centered, CaptionStyle style = null, float previewScale = 1)
    {
        var result = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(result)) g.Clear(background);
        if (frame == null || size.Width < 8 || size.Height < 8) return result;
        using (var surface = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb))
        {
            Rectangle area = Fit(size, frame, textScale, true, centered);
            if (previewScale < 1)
            {
                int w = Math.Max(1, (int)Math.Round(area.Width * previewScale));
                int h = Math.Max(1, (int)Math.Round(area.Height * previewScale));
                area = new Rectangle(centered ? (size.Width - w) / 2 : area.X, (size.Height - h) / 2, w, h);
            }
            using (var g = Graphics.FromImage(surface))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(frame, area);
            }
            var bits = surface.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try { AddShadow(bits.Scan0, size, new Rectangle(Point.Empty, size), deeper, false, tint, style, PlateBounds(frame, area), area, opacity); }
            finally { surface.UnlockBits(bits); }
            using (var g = Graphics.FromImage(result)) g.DrawImageUnscaled(surface, 0, 0);
        }
        return result;
    }

    // The overlay and the placement guide both use per-pixel alpha. Only text needs a shadow pass.
    internal static bool PresentLayer(IntPtr window, Size size, byte opacity, Action<Graphics> paint,
        Action<IntPtr> finish = null, Layer layer = null)
    {
        if (layer != null) return layer.Draw(window, size, opacity, paint, finish);
        using (var temporary = new Layer()) return temporary.Draw(window, size, opacity, paint, finish);
    }

    internal sealed class Layer : IDisposable
    {
        private IntPtr dc, dib, oldSelection, pixels;
        private Bitmap surface;

        private bool Resize(Size size)
        {
            if (surface != null && surface.Size == size) return true;
            Dispose();
            dc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return false;
            var header = new Native.BitmapHeader
            {
                Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitsPerPixel = 32,
            };
            dib = Native.CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) return false;
            oldSelection = Native.SelectObject(dc, dib);
            if (oldSelection == IntPtr.Zero || oldSelection == new IntPtr(-1)) return false;

            surface = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
            return true;
        }

        internal bool Draw(IntPtr window, Size size, byte opacity, Action<Graphics> paint, Action<IntPtr> finish)
        {
            if (!Resize(size)) { Dispose(); return false; }
            using (var graphics = Graphics.FromImage(surface))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.Clear(Color.Transparent);
                paint(graphics);
                graphics.Flush(FlushIntention.Sync);
            }
            if (finish != null) finish(pixels);
            var origin = Point.Empty;
            var blend = new Native.Blend { SourceConstantAlpha = opacity, AlphaFormat = 1 };
            const uint perPixelAlpha = 2;
            return Native.UpdateLayeredWindow(window, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, perPixelAlpha);
        }
        public void Dispose()
        {
            if (surface != null) surface.Dispose();
            surface = null;
            if (oldSelection != IntPtr.Zero && oldSelection != new IntPtr(-1)) Native.SelectObject(dc, oldSelection);
            if (dib != IntPtr.Zero) Native.DeleteObject(dib);
            if (dc != IntPtr.Zero) Native.DeleteDC(dc);
            oldSelection = dib = dc = pixels = IntPtr.Zero;
        }
    }

    internal static byte FadeAlpha(byte from, byte to, double progress)
    {
        double fraction = Math.Max(0, Math.Min(1, progress));
        double eased = fraction * fraction * (3 - 2 * fraction);
        return (byte)Math.Round(from + (to - from) * eased);
    }

    internal static Rectangle Fit(Size area, Bitmap frame, float textScale, bool nativeText, bool centered = true)
    {
        double fit = Math.Min((double)area.Width / frame.Width, (double)area.Height / frame.Height);
        double scale = nativeText ? Math.Min(1, fit) : Math.Min(fit, Math.Min(1.25, fit) * textScale);
        int width = Math.Max(1, (int)(frame.Width * scale));
        int height = Math.Max(1, (int)(frame.Height * scale));
        // Anchor left-aligned masks to the window, not the changing width of the longest line.
        int x = centered ? (area.Width - width) / 2 : Math.Min(4, area.Width - width);
        return new Rectangle(x, (area.Height - height) / 2, width, height);
    }

    // Lyrics are drawn as premultiplied white, so every channel holds the same
    // brightness. Recolour by keeping that brightness and alpha.
    internal static uint Tint(uint white, int rgb)
    {
        uint level = white & 0xFF;
        return (white & 0xFF000000u) | ((level * (uint)((rgb >> 16) & 0xFF) / 255) << 16) |
            ((level * (uint)((rgb >> 8) & 0xFF) / 255) << 8) | (level * (uint)(rgb & 0xFF) / 255);
    }

    private static Rectangle PlateBounds(Bitmap frame, Rectangle area)
    {
        Rows rows;
        if (!layouts.TryGetValue(frame, out rows) || rows.Plate.IsEmpty) return Rectangle.Empty;
        Rectangle p = rows.Plate;
        return new Rectangle(area.X + p.X * area.Width / frame.Width, area.Y + p.Y * area.Height / frame.Height,
            p.Width * area.Width / frame.Width, p.Height * area.Height / frame.Height);
    }

    // Alpha-composite behind the glyph without contaminating the KTV coverage mask.
    private static uint Under(uint pixel, int rgb, int opacity)
    {
        uint a = (uint)opacity * (255 - (pixel >> 24)) / 255;
        return pixel + Tint(a * 0x01010101u, rgb);
    }

    private static int CornerAlpha(Rectangle box, int x, int y)
    {
        int radius = Math.Min(14, Math.Min(box.Width, box.Height) / 3);
        int dx = radius - Math.Min(x - box.Left, box.Right - 1 - x);
        int dy = radius - Math.Min(y - box.Top, box.Bottom - 1 - y);
        if (dx <= 0 || dy <= 0) return 255;
        return (int)(255 * Math.Max(0, Math.Min(1, radius + 1 - Math.Sqrt(dx * dx + dy * dy))));
    }

    // Two cycles along the top edge. Only the edge pixels need a wave sample.
    // Identical end phases avoid a jump when the compositor goes idle.
    private static readonly byte[] WaveTable = MakeWave();
    private static byte[] MakeWave()
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++)
            table[i] = (byte)Math.Round(127.5 + 127.5 * Math.Sin(i * Math.PI / 128));
        return table;
    }

    internal static int WaveCoverage(Rectangle plate, int x, int y, int phase)
    {
        int height = Math.Min(5, plate.Height / 8);
        int dy = y - plate.Top;
        if (dy >= height || height == 0) return 255;
        int sample = ((x - plate.Left) * 512 / plate.Width - phase) & 255;
        return Math.Max(0, Math.Min(255, (dy + 1) * 255 - height * WaveTable[sample]));
    }

    // Scale premultiplied RGB along with alpha before placing the background underneath.
    private static uint Attenuate(uint pixel, uint percent)
    {
        uint rb = ((pixel & 0xffu) * percent / 100) | (((pixel >> 16) & 0xffu) * percent / 100 << 16);
        uint ga = (((pixel >> 8) & 0xffu) * percent / 100) | ((pixel >> 24) * percent / 100 << 16);
        return rb | (ga << 8);
    }

    private static unsafe void AddShadow(IntPtr pixels, Size surface, Rectangle area, bool deeper, bool sharpen,
        int tint, CaptionStyle style, Rectangle plate, Rectangle frame, int textOpacity, float progress = 0)
    {
        CaptionInk ink = style == null ? new CaptionInk(tint) : style.Text;
        bool shadowEnabled = style == null || !style.HideShadow;
        bool stroke = style != null && style.Stroke;
        bool back = style != null && style.Background && !plate.IsEmpty;
        int phase = (int)(256 * progress * progress * (3 - 2 * progress));
        if (textOpacity == 100 && !shadowEnabled && !stroke && !back && ink.Left == 0xffffff && ink.Right == ink.Left) return;
        int width = area.Width, height = area.Height;
        if (width < 7 || height < 7) return;
        int length = width * height;
        if (shadowSource == null || shadowSource.Length < length)
        {
            shadowSource = new byte[length];
            shadowHorizontal = new byte[length];
        }

        if (inkLeft == null || inkLeft.Length < height)
        {
            inkLeft = new int[height];
            inkRight = new int[height];
        }
        int[] left = inkLeft, right = inkRight;
        // Resolve thread-local buffers once per frame, never per pixel.
        byte[] alphaMask = shadowSource, horizontal = shadowHorizontal;
        uint* origin = (uint*)pixels + area.Top * surface.Width + area.Left;
        int strength = deeper ? 8 : 5;
        int maximum = deeper ? 250 : 225;
        int first = height, last = -1;
        for (int y = 0; y < height; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = y * width;
            int lo = 0, hi = width;
            while (lo < hi && row[lo] == 0) lo++;
            while (hi > lo && row[hi-1] == 0) hi--;
            left[y] = lo;
            right[y] = hi;
            // Clear stale neighbours when this frame is narrower than the last.
            if (lo > 0) Array.Clear(alphaMask, start, lo);
            if (hi < width) Array.Clear(alphaMask, start + hi, width - hi);
            for (int x = lo; x < hi; x++) alphaMask[start + x] = (byte)(row[x] >> 24);
            if (lo < hi)
            {
                if (first == height) first = y;
                last = y;
            }
        }
        // Interrupted fades can contain a window-sized snapshot with large
        // transparent margins. Include all taps required by shadow and stroke.
        if (back) { first = 0; last = height - 1; }
        else if (last < 0) return;
        first = Math.Max(0, first - 1);
        last = Math.Min(height - 1, last + 4);

        // Apply a soft horizontal blur before offsetting and blurring vertically.
        if (shadowEnabled) for (int y = Math.Max(0, first - 4); y <= last; y++)
        {
            int start = y * width;
            int begin = Math.Max(2, left[y] - 2), limit = Math.Min(width - 2, right[y] + 2);
            Array.Clear(horizontal, start, width);
            for (int x = begin; x < limit; x++)
            {
                int i = start + x;
                horizontal[i] = (byte)((alphaMask[i - 2] + 4 * alphaMask[i - 1] +
                    6 * alphaMask[i] + 4 * alphaMask[i + 1] + alphaMask[i + 2]) / 16);
            }
        }

        for (int y = first; y <= last; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = (y - 2) * width;
            // Horizontal taps reach two pixels plus the one-pixel shadow offset.
            // Include the next scanline for the optional outline.
            int begin = left[y], limit = right[y];
            for (int r = Math.Max(0, y - (shadowEnabled ? 4 : 1)); r <= Math.Min(height - 1, y + 1); r++)
            {
                if (left[r] == right[r]) continue;
                begin = Math.Min(begin, left[r]);
                limit = Math.Max(limit, right[r]);
            }
            if (back && y + area.Top >= plate.Top && y + area.Top < plate.Bottom)
            {
                begin = Math.Min(begin, plate.Left - area.Left);
                limit = Math.Max(limit, plate.Right - area.Left);
            }
            limit = Math.Min(width, limit + 3);
            for (int x = Math.Max(0, begin - 1); x < limit; x++)
            {
                uint text = row[x];
                uint alpha = text >> 24;
                int px = area.Left + x, py = area.Top + y;
                if (sharpen && alpha > 0 && alpha < 255 && y > 0 && x > 0 && x + 1 < width && y + 1 < height)
                {
                    int glyph = y * width + x;
                    int neighbors = alphaMask[glyph - 1] + alphaMask[glyph + 1] +
                        alphaMask[glyph - width] + alphaMask[glyph + width];
                    alpha = (uint)Math.Max(0, Math.Min(255, (int)alpha + ((int)alpha * 4 - neighbors) / 12));
                    text = alpha * 0x01010101u;
                }
                // White glyph masks inherit the main colour. Coloured secondary
                // glyphs already carry premultiplied RGB, even during a slide.
                if (alpha != 0 && text == alpha * 0x01010101u) text = Tint(text, ink.At(px, frame));
                if (alpha == 255 && textOpacity == 100) { row[x] = text; continue; }
                if (alpha < 255 && stroke && x > 0 && x + 1 < width && y > 0 && y + 1 < height)
                {
                    // Dilation of the original alpha, minus the ink itself. Keep dim
                    // KTV interiors translucent instead of painting the stroke through them.
                    int at = y * width + x, peak = 0;
                    for (int k = at - width; k <= at + width; k += width)
                        peak = Math.Max(peak, Math.Max(alphaMask[k], Math.Max(alphaMask[k-1], alphaMask[k+1])));
                    if (peak > alpha) text = Under(text, style.Outline.At(px, frame), (peak - (int)alpha) * 255 / (255 - (int)alpha));
                }
                if (alpha < 255 && shadowEnabled && y >= 4 && x >= 3 && x + 1 < width)
                {
                    int i = start + x - 1;
                    int blur = (horizontal[i - 2 * width] + 4 * horizontal[i - width] +
                        6 * horizontal[i] + 4 * horizontal[i + width] + horizontal[i + 2 * width]) / 16;
                    if (blur > 0) text = Under(text, 0, Math.Min(maximum, blur * strength / 4));
                }
                if (textOpacity != 100 && text != 0) text = Attenuate(text, (uint)textOpacity);
                if (back && plate.Contains(px, py))
                {
                    int coverage = style.Rounded ? CornerAlpha(plate, px, py) : 255;
                    if (style.Wave && py - plate.Top < 5)
                        coverage = Math.Min(coverage, WaveCoverage(plate, px, py, phase));
                    text = Under(text, style.Back.At(px, plate), coverage * style.BackOpacity / 100);
                }
                row[x] = text;
            }
        }
    }

    internal static Bitmap Snapshot(Size size, Bitmap before, Bitmap after, float progress, int direction, bool centered, int motion = 0, int intensity = 1)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(result))
        using (var attributes = new ImageAttributes())
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            DrawTransition(g, size, before, after, Fit(size, before, 1, true, centered),
                Fit(size, after, 1, true, centered), progress, direction, true, attributes, IntPtr.Zero, motion, intensity);
        }
        return result;
    }

    internal static float MotionPosition(float t, int motion, int intensity)
    {
        if (t <= 0 || t >= 1) return t;
        // Position may overshoot, opacity never does.
        if (motion == 3)
        {
            float q = t - 1, bounce = .75f + .45f * intensity;
            return 1 + q * q * ((bounce + 1) * q + bounce);
        }
        float smooth = t * t * (3 - 2 * t);
        return motion == 0 ? smooth + (intensity - 1) * .35f * (smooth - t) : smooth;
    }

    internal static void DrawTransition(Graphics graphics, Size size, Bitmap before, Bitmap after, Rectangle from,
        Rectangle to, float progress, int direction, bool nativeText, ImageAttributes attributes, IntPtr pixels = default(IntPtr), int motion = 0, int intensity = 1)
    {
        if (progress <= 0 && from.Size == before.Size) { graphics.DrawImageUnscaled(before, from.Location); return; }
        if (progress >= 1 && to.Size == after.Size) { graphics.DrawImageUnscaled(after, to.Location); return; }
        float p = progress * progress * (3 - 2 * progress);
        if (direction == 0)
        {
            if (pixels != IntPtr.Zero)
            {
                var bounds = new RectangleF(0, 0, size.Width, size.Height);
                BlendSlot(before, 0, before.Height, pixels, size, bounds, from.X, from.Y, 1, 1 - p);
                BlendSlot(after, 0, after.Height, pixels, size, bounds, to.X, to.Y, 1, p);
                return;
            }
            graphics.CompositingMode = CompositingMode.SourceOver;
            var mix = new ColorMatrix { Matrix33 = 1 - p };
            attributes.SetColorMatrix(mix);
            graphics.DrawImage(before, from, 0, 0, before.Width, before.Height, GraphicsUnit.Pixel, attributes);
            mix.Matrix33 = p;
            attributes.SetColorMatrix(mix);
            graphics.DrawImage(after, to, 0, 0, after.Width, after.Height, GraphicsUnit.Pixel, attributes);
            attributes.ClearColorMatrix();
            return;
        }
        Rows oldRows = Layout(before), newRows = Layout(after);
        float top = from.Top + (to.Top - from.Top) * p;
        float height = from.Height + (to.Height - from.Height) * p;
        var clip = new RectangleF(0, top, size.Width, height);
        if (pixels == IntPtr.Zero)
        {
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.InterpolationMode = InterpolationMode.Bilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.SetClip(clip);
        }
        // The edge lines take turns fading so only the visible positions are occupied.
        float position = MotionPosition(progress, motion, intensity);
        float focus = motion == 2 ? (1 + intensity) * p * (1 - p) : 0;
        int count = Math.Min(oldRows.Count, newRows.Count);
        int outgoing = direction > 0 ? 0 : count - 1;
        int incoming = count - 1 - outgoing;
        for (int i = 0; i < count; i++)
        {
            float oldAlpha = i == outgoing ? Math.Max(0, 1 - 2 * p) : 1 - p;
            float newAlpha = i == incoming ? Math.Max(0, 2 * p - 1) : p;
            DrawSlot(graphics, before, i, oldRows, from, i - direction, newRows, to,
                position, oldAlpha, nativeText, attributes, pixels, size, clip, focus);
            DrawSlot(graphics, after, i, newRows, to, i + direction, oldRows, from,
                1 - position, newAlpha, nativeText, attributes, pixels, size, clip, focus);
        }
    }

    // Bilinear sampling directly in the layered window's premultiplied DIB.
    // The four channels share weights, so coloured KTV and translation masks
    // retain their alpha. Only touch clipped pixels in this row.
    private static unsafe void BlendSlot(Bitmap frame, int start, int height, IntPtr pixels, Size size,
        RectangleF clip, float x, float y, float scale, float opacity, float softness = 0)
    {
        int width = frame.Width;
        int left = Math.Max(0, (int)Math.Floor(x));
        int right = Math.Min(size.Width, (int)Math.Ceiling(x + width * scale));
        int top = Math.Max(0, (int)Math.Floor(Math.Max(y, clip.Top)));
        int bottom = Math.Min(size.Height, (int)Math.Ceiling(Math.Min(y + height * scale, clip.Bottom)));
        if (left >= right || top >= bottom || height <= 0 || scale <= 0) return;
        if (opacity <= 0) return;
        if (transitionBits == null) transitionBits = new BitmapData();
        var bits = frame.LockBits(new Rectangle(0, start, width, height), ImageLockMode.ReadOnly,
            PixelFormat.Format32bppPArgb, transitionBits);
        try
        {
            int weight = (int)(opacity * 256 + 0.5f);
            int blur = (int)(softness * 256);
            double step = 1.0 / scale;
            for (int py = top; py < bottom; py++)
            {
                double v = Math.Max(0, Math.Min(height - 1, (py + 0.5 - y) * step - 0.5));
                int iy = (int)v, fy = (int)((v - iy) * 256);
                uint* a = (uint*)((byte*)bits.Scan0 + iy * bits.Stride);
                uint* b = iy + 1 == height ? a : (uint*)((byte*)a + bits.Stride);
                uint* dst = (uint*)pixels + py * size.Width;
                double u = (left + 0.5 - x) * step - 0.5;
                for (int px = left; px < right; px++, u += step)
                {
                    int ix = u <= 0 ? 0 : u >= width - 1 ? width - 1 : (int)u;
                    int next = ix == width - 1 ? ix : ix + 1;
                    if ((a[ix] | a[next] | b[ix] | b[next]) == 0) continue;
                    int fx = u <= 0 || next == ix ? 0 : (int)((u - ix) * 256);
                    uint sample = Mix(Mix(a[ix], a[next], fx), Mix(b[ix], b[next], fx), fy);
                    if (blur > 0 && ix > 0 && next + 1 < width)
                    {
                        uint halo = Mix(Mix(a[ix-1], a[next+1], 128), Mix(b[ix-1], b[next+1], 128), fy);
                        sample = Mix(sample, halo, blur);
                    }
                    uint src = Mix(0, sample, weight);
                    uint under = dst[px];
                    if (src != 0) dst[px] = under == 0 ? src : src + Mix(under, 0, (int)(src >> 24) + 1);
                }
            }
        }
        finally { frame.UnlockBits(bits); }
    }

    private static uint Mix(uint a, uint b, int fraction)
    {
        const uint mask = 0x00ff00ff;
        uint f = (uint)fraction, g = 256 - f;
        uint rb = ((a & mask) * g + (b & mask) * f + 0x00800080) >> 8;
        uint ga = ((a >> 8 & mask) * g + (b >> 8 & mask) * f + 0x00800080);
        return (rb & mask) | (ga & 0xff00ff00);
    }

    private static void DrawSlot(Graphics graphics, Bitmap frame, int index, Rows rows, Rectangle area,
        int target, Rows other, Rectangle otherArea, float p, float opacity,
        bool nativeText, ImageAttributes attributes, IntPtr pixels, Size size, RectangleF clip, float focus)
    {
        if (opacity <= 0) return;
        int start = rows.Top(index);
        int height = rows.Top(index + 1) - start;
        // Align the original lyrics, keeping the entire translation attached to
        // the active row. Both copies of a shared line follow the same centre.
        float scale = (float)area.Height / frame.Height;
        float otherScale = (float)otherArea.Height / other.Top(other.Count);
        float center = area.Top + (start + rows.Slot / 2f) * scale;
        float end = otherArea.Top + (other.Top(target) + other.Slot / 2f) * otherScale;
        float x = area.X;
        if (nativeText && target >= 0 && target < other.Count)
        {
            // Match the two font sizes throughout the crossfade to avoid double lettering.
            float ratio = other.FontSize(target) / rows.FontSize(index);
            float zoom = 1 + (ratio - 1) * p;
            x += (rows.Centered ? area.Width / 2f : 6) * (1 - zoom);
            scale *= zoom;
        }
        else if (!nativeText) scale += (otherScale * other.Slot / rows.Slot - scale) * p;
        if (focus > 0)
        {
            float zoom = 1 + .085f * focus;
            x += (rows.Centered ? frame.Width * scale / 2f : 6) * (1 - zoom);
            scale *= zoom;
        }
        float y = center + (end - center) * p - rows.Slot * scale / 2;
        // Keep both copies on the same fractional baseline throughout the slide.
        float width = nativeText ? frame.Width * scale : area.Width;
        if (pixels != IntPtr.Zero)
        {
            BlendSlot(frame, start, height, pixels, size, clip, x, y, scale, opacity, focus);
            return;
        }
        if (slotCorners == null) slotCorners = new PointF[3];
        slotCorners[0] = new PointF(x, y);
        slotCorners[1] = new PointF(x + width, y);
        slotCorners[2] = new PointF(x, y + height * scale);
        if (slotOpacity == null) slotOpacity = new ColorMatrix();
        slotOpacity.Matrix33 = opacity;
        attributes.SetColorMatrix(slotOpacity);
        graphics.DrawImage(frame, slotCorners, new RectangleF(0, start, frame.Width, height),
            GraphicsUnit.Pixel, attributes);
    }
}
