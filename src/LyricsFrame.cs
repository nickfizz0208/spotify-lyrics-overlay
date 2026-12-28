using System;
using System.Runtime.CompilerServices;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

internal static class LyricsFrame
{
    [ThreadStatic] private static PointF[] slotCorners;
    [ThreadStatic] private static ColorMatrix slotOpacity;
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
        bool centered = true, int tint = 0xFFFFFF, CaptionStyle style = null, int textOpacity = 100, Layer layer = null)
    {
        Rectangle area = mask == null ? Rectangle.Empty : Fit(size, mask, textScale, nativeText, centered);
        Rectangle oldArea = previous == null ? Rectangle.Empty : Fit(size, previous, textScale, nativeText, centered);
        return PresentLayer(window, size, opacity, graphics =>
        {
            if (mask == null) return;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            using (var attributes = new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                if (previous != null)
                    DrawTransition(graphics, size, previous, mask, oldArea, area, progress, direction, nativeText, attributes);
                else if (area.Size == mask.Size) graphics.DrawImageUnscaled(mask, area.Location);
                else graphics.DrawImage(mask, area, 0, 0, mask.Width, mask.Height, GraphicsUnit.Pixel, attributes);
            }
        }, pixels =>
        {
            if (mask == null) return;
            bool scaledCapture = !nativeText && (area.Size != mask.Size || (previous != null && oldArea.Size != previous.Size));
            Rectangle shadow = previous == null ? area : Rectangle.Union(area, oldArea);
            shadow.Inflate(6, 6);
            AddShadow(pixels, size, Rectangle.Intersect(shadow, new Rectangle(Point.Empty, size)), deeperShadow, scaledCapture, tint,
                style, PlateBounds(mask, area), area, textOpacity);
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

    // Scale premultiplied RGB along with alpha before placing the background underneath.
    private static uint Attenuate(uint pixel, uint percent)
    {
        uint rb = ((pixel & 0xffu) * percent / 100) | (((pixel >> 16) & 0xffu) * percent / 100 << 16);
        uint ga = (((pixel >> 8) & 0xffu) * percent / 100) | ((pixel >> 24) * percent / 100 << 16);
        return rb | (ga << 8);
    }

    private static unsafe void AddShadow(IntPtr pixels, Size surface, Rectangle area, bool deeper, bool sharpen,
        int tint, CaptionStyle style, Rectangle plate, Rectangle frame, int textOpacity)
    {
        CaptionInk ink = style == null ? new CaptionInk(tint) : style.Text;
        bool shadowEnabled = style == null || !style.HideShadow;
        bool stroke = style != null && style.Stroke;
        bool back = style != null && style.Background && !plate.IsEmpty;
        if (textOpacity == 100 && !shadowEnabled && !stroke && !back && ink.Left == 0xffffff && ink.Right == ink.Left) return;
        int width = area.Width, height = area.Height;
        if (width < 7 || height < 7) return;
        int length = width * height;
        if (shadowSource == null || shadowSource.Length < length)
        {
            shadowSource = new byte[length];
            shadowHorizontal = new byte[length];
        }

        uint* origin = (uint*)pixels + area.Top * surface.Width + area.Left;
        int strength = deeper ? 8 : 5;
        int maximum = deeper ? 250 : 225;
        int first = height, last = -1;
        for (int y = 0; y < height; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = y * width;
            uint occupied = 0;
            for (int x = 0; x < width; x++)
            {
                uint pixel = row[x];
                occupied |= pixel;
                shadowSource[start + x] = (byte)(pixel >> 24);
            }
            if (occupied != 0)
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
            for (int x = 2; x < width - 2; x++)
            {
                int i = start + x;
                shadowHorizontal[i] = (byte)((shadowSource[i - 2] + 4 * shadowSource[i - 1] +
                    6 * shadowSource[i] + 4 * shadowSource[i + 1] + shadowSource[i + 2]) / 16);
            }
        }

        for (int y = first; y <= last; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = (y - 2) * width;
            for (int x = 0; x < width; x++)
            {
                uint text = row[x];
                uint alpha = text >> 24;
                int px = area.Left + x, py = area.Top + y;
                if (sharpen && alpha > 0 && alpha < 255 && y > 0 && x > 0 && x + 1 < width && y + 1 < height)
                {
                    int glyph = y * width + x;
                    int neighbors = shadowSource[glyph - 1] + shadowSource[glyph + 1] +
                        shadowSource[glyph - width] + shadowSource[glyph + width];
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
                        peak = Math.Max(peak, Math.Max(shadowSource[k], Math.Max(shadowSource[k-1], shadowSource[k+1])));
                    if (peak > alpha) text = Under(text, style.Outline.At(px, frame), (peak - (int)alpha) * 255 / (255 - (int)alpha));
                }
                if (alpha < 255 && shadowEnabled && y >= 4 && x >= 3 && x + 1 < width)
                {
                    int i = start + x - 1;
                    int blur = (shadowHorizontal[i - 2 * width] + 4 * shadowHorizontal[i - width] +
                        6 * shadowHorizontal[i] + 4 * shadowHorizontal[i + width] + shadowHorizontal[i + 2 * width]) / 16;
                    if (blur > 0) text = Under(text, 0, Math.Min(maximum, blur * strength / 4));
                }
                if (textOpacity != 100 && text != 0) text = Attenuate(text, (uint)textOpacity);
                if (back && plate.Contains(px, py))
                {
                    int coverage = style.Rounded ? CornerAlpha(plate, px, py) : 255;
                    text = Under(text, style.Back.At(px, plate), coverage * style.BackOpacity / 100);
                }
                row[x] = text;
            }
        }
    }

    internal static Bitmap Snapshot(Size size, Bitmap before, Bitmap after, float progress, int direction, bool centered)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(result))
        using (var attributes = new ImageAttributes())
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            DrawTransition(g, size, before, after, Fit(size, before, 1, true, centered),
                Fit(size, after, 1, true, centered), progress, direction, true, attributes);
        }
        return result;
    }

    internal static void DrawTransition(Graphics graphics, Size size, Bitmap before, Bitmap after, Rectangle from,
        Rectangle to, float progress, int direction, bool nativeText, ImageAttributes attributes)
    {
        if (progress <= 0 && from.Size == before.Size) { graphics.DrawImageUnscaled(before, from.Location); return; }
        if (progress >= 1 && to.Size == after.Size) { graphics.DrawImageUnscaled(after, to.Location); return; }
        float p = progress * progress * (3 - 2 * progress);
        if (direction == 0)
        {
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
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.SetClip(new RectangleF(0, top, size.Width, height));
        // The edge lines take turns fading so only the visible positions are occupied.
        int count = Math.Min(oldRows.Count, newRows.Count);
        int outgoing = direction > 0 ? 0 : count - 1;
        int incoming = count - 1 - outgoing;
        for (int i = 0; i < count; i++)
        {
            float oldAlpha = i == outgoing ? Math.Max(0, 1 - 2 * p) : 1 - p;
            float newAlpha = i == incoming ? Math.Max(0, 2 * p - 1) : p;
            DrawSlot(graphics, before, i, oldRows, from, i - direction, newRows, to,
                p, oldAlpha, nativeText, attributes);
            DrawSlot(graphics, after, i, newRows, to, i + direction, oldRows, from,
                1 - p, newAlpha, nativeText, attributes);
        }
    }

    private static void DrawSlot(Graphics graphics, Bitmap frame, int index, Rows rows, Rectangle area,
        int target, Rows other, Rectangle otherArea, float p, float opacity,
        bool nativeText, ImageAttributes attributes)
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
        float y = center + (end - center) * p - rows.Slot * scale / 2;
        // Keep both copies on the same fractional baseline throughout the slide.
        float width = nativeText ? frame.Width * scale : area.Width;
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
