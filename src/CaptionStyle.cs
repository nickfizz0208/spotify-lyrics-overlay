using System;
using System.Drawing;
using System.Globalization;
using Microsoft.Win32;

// RGB endpoints, interpolated left to right. Identical endpoints mean a solid fill.
internal struct CaptionInk
{
    internal readonly int Left, Right;
    internal CaptionInk(int rgb) : this(rgb, rgb) { }
    internal CaptionInk(int left, int right) { Left = left; Right = right; }
    internal static bool Parse(string text, out int rgb)
    {
        string hex = (text ?? "").Trim();
        if (hex.StartsWith("#")) hex = hex.Substring(1);
        rgb = 0;
        return hex.Length == 6 && int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }
    internal static string Hex(int value) { return "#" + value.ToString("X6", CultureInfo.InvariantCulture); }
    internal static Color ColorOf(int rgb) { return Color.FromArgb(unchecked((int)0xff000000) | rgb); }
    internal int At(int x, Rectangle bounds)
    {
        if (Left == Right || x <= bounds.Left) return Left;
        if (x >= bounds.Right - 1) return Right;
        int t = (x - bounds.X) * 256 / (bounds.Width - 1);
        int result = 0;
        for (int shift = 0; shift < 24; shift += 8)
            result |= (((Left >> shift & 255) * (256 - t) + (Right >> shift & 255) * t + 128) >> 8) << shift;
        return result;
    }
    internal static CaptionInk Read(RegistryKey key, string name, CaptionInk fallback)
    {
        int a, b;
        string[] parts = (key.GetValue(name) as string ?? "").Split(',');
        return parts.Length == 2 && Parse(parts[0], out a) && Parse(parts[1], out b) ? new CaptionInk(a, b) : fallback;
    }
    public override string ToString() { return Hex(Left) + "," + Hex(Right); }
}

internal sealed class CaptionStyle
{
    internal CaptionInk Text = new CaptionInk(0xffffff), Outline = new CaptionInk(0xd9d9d9), Back = new CaptionInk(0);
    internal bool Stroke, NoShadow;
    internal bool Background, Rounded, Wave;
    internal int BackOpacity = 100;
    internal bool HideShadow { get { return NoShadow || (Text.Left == 0 && Text.Right == 0); } }
}
