using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

internal static class LyricsFrame
{
    [ThreadStatic] private static byte[] shadowSource, shadowHorizontal;


    internal static bool Present(IntPtr window, Size size, Bitmap mask, Bitmap previous = null, float progress = 1,
        int direction = 1, float textScale = 1, bool deeperShadow = false, bool nativeText = false, byte opacity = 255,
        bool centered = true)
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
            AddShadow(pixels, size, Rectangle.Intersect(shadow, new Rectangle(Point.Empty, size)), deeperShadow, scaledCapture);
        });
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

    private static unsafe void AddShadow(IntPtr pixels, Size surface, Rectangle area, bool deeper, bool sharpen)
    {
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
                if (alpha == 255) continue;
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
                row[x] = text + ((shadow * (255 - alpha) / 255) << 24);
            }
        }
    }

    private static void DrawTransition(Graphics graphics, Size size, Bitmap before, Bitmap after, Rectangle from,
        Rectangle to, float progress, int direction, bool nativeText, ImageAttributes attributes)
    {
        float p = progress * progress * (3 - 2 * progress);
        // Each mask already uses its own anchor. Only move the slots vertically.
        float height = from.Height + (to.Height - from.Height) * p;
        float slot = height / 3;
        float top = (size.Height - height) / 2;
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.SetClip(new RectangleF(0, top, size.Width, height));
        // The edge lines take turns fading so only three positions can be visible.
        int outgoing = direction > 0 ? 0 : 2;
        int incoming = 2 - outgoing;
        for (int i = 0; i < 3; i++)
        {
            float oldAlpha = i == outgoing ? Math.Max(0, 1 - 2 * p) : 1 - p;
            float newAlpha = i == incoming ? Math.Max(0, 2 * p - 1) : p;
            float oldHeight = nativeText ? from.Height / 3f : slot;
            float newHeight = nativeText ? to.Height / 3f : slot;
            DrawSlot(graphics, before, i, from.X, top + (i - direction * p) * slot + (slot - oldHeight) / 2,
                from.Width, oldHeight, oldAlpha, attributes);
            DrawSlot(graphics, after, i, to.X, top + (i + direction * (1 - p)) * slot + (slot - newHeight) / 2,
                to.Width, newHeight, newAlpha, attributes);
        }
    }

    private static void DrawSlot(Graphics graphics, Bitmap frame, int index, float x, float y,
        int width, float height, float opacity, ImageAttributes attributes)
    {
        if (opacity <= 0) return;
        var tint = new ColorMatrix { Matrix33 = opacity };
        attributes.SetColorMatrix(tint);
        int slot = frame.Height / 3;
        var destination = new Rectangle((int)Math.Round(x), (int)Math.Round(y), width, Math.Max(1, (int)Math.Round(height)));
        graphics.DrawImage(frame, destination, 0, index * slot, frame.Width, slot, GraphicsUnit.Pixel, attributes);
    }
}
