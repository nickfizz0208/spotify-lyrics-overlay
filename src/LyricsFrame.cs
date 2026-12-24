using System;
using System.Runtime.CompilerServices;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

internal static class LyricsFrame
{
    [ThreadStatic] private static byte[] shadowSource, shadowHorizontal;

    // Bitmap.Tag belongs to the optional KTV mask. Keep the measured slot with
    // its bitmap even when highlighting is off or the next cue has no translation.
    private sealed class Rows
    {
        internal int Slot, Extra, Count = 3;
        internal float Primary, Context;
        internal bool Centered;
        internal int Center { get { return Count / 2; } }

        // The wrapped line and its translation sit below the centre row.
        internal int Top(int index) { return index * Slot + (index > Center ? Extra : 0); }
        internal float FontSize(int index) { return index == Center ? Primary : Context; }
    }

    private static readonly ConditionalWeakTable<Bitmap, Rows> layouts = new ConditionalWeakTable<Bitmap, Rows>();

    internal static void SetRows(Bitmap frame, int slot, float primary, float context, bool centered, int count = 3)
    {
        layouts.Add(frame, new Rows { Slot = slot, Extra = frame.Height - slot * count, Count = count,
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
        bool centered = true, int tint = 0xFFFFFF)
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
            AddShadow(pixels, size, Rectangle.Intersect(shadow, new Rectangle(Point.Empty, size)), deeperShadow, scaledCapture, tint);
        });
    }

    // A still image of the overlay for previews: same fit, shadow, colour and opacity.
    internal static Bitmap Compose(Bitmap frame, Size size, float textScale, bool deeper, int tint, int opacity,
        Color background, bool centered)
    {
        var result = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(result)) g.Clear(background);
        if (frame == null || size.Width < 8 || size.Height < 8) return result;
        using (var surface = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb))
        {
            Rectangle area = Fit(size, frame, textScale, true, centered);
            using (var g = Graphics.FromImage(surface))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(frame, area);
            }
            var bits = surface.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try { AddShadow(bits.Scan0, size, new Rectangle(Point.Empty, size), deeper, false, tint); }
            finally { surface.UnlockBits(bits); }
            using (var g = Graphics.FromImage(result))
            using (var attributes = new ImageAttributes())
            {
                attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity / 100f });
                g.DrawImage(surface, new Rectangle(Point.Empty, size), 0, 0, size.Width, size.Height, GraphicsUnit.Pixel, attributes);
            }
        }
        return result;
    }

    // The overlay and the placement guide both use per-pixel alpha. Only text needs a shadow pass.
    internal static bool PresentLayer(IntPtr window, Size size, byte opacity, Action<Graphics> paint,
        Action<IntPtr> finish = null)
    {
        IntPtr dc = Native.CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        IntPtr dib = IntPtr.Zero;
        IntPtr oldSelection = IntPtr.Zero;
        try
        {
            var header = new Native.BitmapHeader
            {
                Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitsPerPixel = 32,
            };
            IntPtr pixels;
            dib = Native.CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) return false;
            oldSelection = Native.SelectObject(dc, dib);
            if (oldSelection == IntPtr.Zero || oldSelection == new IntPtr(-1)) return false;

            using (var surface = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels))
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
        finally
        {
            if (oldSelection != IntPtr.Zero && oldSelection != new IntPtr(-1)) Native.SelectObject(dc, oldSelection);
            if (dib != IntPtr.Zero) Native.DeleteObject(dib);
            Native.DeleteDC(dc);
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

    private static unsafe void AddShadow(IntPtr pixels, Size surface, Rectangle area, bool deeper, bool sharpen,
        int tint = 0xFFFFFF)
    {
        bool colored = (tint & 0xFFFFFF) != 0xFFFFFF;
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
        for (int y = 0; y < height; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = y * width;
            for (int x = 0; x < width; x++) shadowSource[start + x] = (byte)(row[x] >> 24);
        }

        // Apply a soft horizontal blur before offsetting and blurring vertically.
        for (int y = 0; y < height; y++)
        {
            int start = y * width;
            for (int x = 2; x < width - 2; x++)
            {
                int i = start + x;
                shadowHorizontal[i] = (byte)((shadowSource[i - 2] + 4 * shadowSource[i - 1] +
                    6 * shadowSource[i] + 4 * shadowSource[i + 1] + shadowSource[i + 2]) / 16);
            }
        }

        for (int y = 4; y < height; y++)
        {
            uint* row = origin + y * surface.Width;
            int start = (y - 2) * width;
            for (int x = 3; x < width - 1; x++)
            {
                uint text = row[x];
                uint alpha = text >> 24;
                if (alpha == 255)
                {
                    if (colored) row[x] = Tint(text, tint);
                    continue;
                }
                if (sharpen && alpha != 0 && y + 1 < height)
                {
                    int glyph = y * width + x;
                    int neighbors = shadowSource[glyph - 1] + shadowSource[glyph + 1] +
                        shadowSource[glyph - width] + shadowSource[glyph + width];
                    alpha = (uint)Math.Max(0, Math.Min(255, (int)alpha + ((int)alpha * 4 - neighbors) / 12));
                    text = alpha * 0x01010101u;
                }
                int i = start + x - 1;
                int blur = (shadowHorizontal[i - 2 * width] + 4 * shadowHorizontal[i - width] +
                    6 * shadowHorizontal[i] + 4 * shadowHorizontal[i + width] + shadowHorizontal[i + 2 * width]) / 16;
                uint shadow = (uint)Math.Min(maximum, blur * strength / 4);
                // Composite black underneath the premultiplied white lettering.
                row[x] = (colored ? Tint(text, tint) : text) + ((shadow * (255 - alpha) / 255) << 24);
            }
        }
    }

    internal static void DrawTransition(Graphics graphics, Size size, Bitmap before, Bitmap after, Rectangle from,
        Rectangle to, float progress, int direction, bool nativeText, ImageAttributes attributes)
    {
        if (progress <= 0 && from.Size == before.Size) { graphics.DrawImageUnscaled(before, from.Location); return; }
        if (progress >= 1 && to.Size == after.Size) { graphics.DrawImageUnscaled(after, to.Location); return; }
        float p = progress * progress * (3 - 2 * progress);
        Rows oldRows = Layout(before), newRows = Layout(after);
        float top = from.Top + (to.Top - from.Top) * p;
        float height = from.Height + (to.Height - from.Height) * p;
        graphics.CompositingMode = CompositingMode.SourceOver;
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
        if (nativeText && (rows.Extra > 0 || other.Extra > 0) && target >= 0 && target < other.Count)
        {
            // Match the two font sizes throughout the crossfade to avoid double lettering.
            float ratio = other.FontSize(target) / rows.FontSize(index);
            float zoom = 1 + (ratio - 1) * p;
            x += (rows.Centered ? area.Width / 2f : 6) * (1 - zoom);
            scale *= zoom;
        }
        else if (!nativeText) scale += (otherScale * other.Slot / rows.Slot - scale) * p;
        float y = center + (end - center) * p - rows.Slot * scale / 2;
        int width = nativeText ? (int)Math.Round(frame.Width * scale) : area.Width;
        var destination = new Rectangle((int)Math.Round(x), (int)Math.Round(y), Math.Max(1, width),
            Math.Max(1, (int)Math.Round(height * scale)));
        attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
        graphics.DrawImage(frame, destination, 0, start, frame.Width, height, GraphicsUnit.Pixel, attributes);
    }
}
