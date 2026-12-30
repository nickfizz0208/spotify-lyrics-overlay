using System;
using System.Globalization;

// Split one overlong lyric into two balanced rows. GDI+ word wrapping hides
// where the break falls, so the KTV sweep could not follow it across rows.
internal static class LineWrap
{
    private const string Closing = "、。，．,.!?！？)]}）」』】〕》〉ー…・：；:;ゃゅょっぁぃぅぇぉゎャュョッァィゥェォヮヵヶ～〜";
    private const string Opening = "([{（「『【〔《〈";

    // Returns the index where the second row starts, or -1 when the text
    // cannot be split. Spaces near the middle win over CJK boundaries.
    internal static int Break(string text, int target = -1)
    {
        if (string.IsNullOrEmpty(text) || text.Trim().Length < 2) return -1;
        int length = text.Length;
        int middle = target > 0 && target < length ? target : length / 2;
        int best = -1, bestScore = int.MaxValue;
        for (int i = 1; i < length; i++)
        {
            if (!Boundary(text, i)) continue;
            bool space = char.IsWhiteSpace(text[i - 1]) && !char.IsWhiteSpace(text[i]);
            bool wide = !char.IsWhiteSpace(text[i - 1]) && !char.IsWhiteSpace(text[i]) &&
                (IsWide(text[i - 1]) || IsWide(text[i]));
            if (!space && !wide) continue;
            if (Closing.IndexOf(text[i]) >= 0 || Opening.IndexOf(text[i - 1]) >= 0 ||
                (space && i >= 2 && Opening.IndexOf(text[i - 2]) >= 0)) continue;
            int score = Math.Abs(i - middle) * 4 - (space ? length / 2 : 0);
            if (length >= 6 && (length - i == 1 || i == 1 || (space && i == 2))) score += length * 4;
            if (wide && char.IsDigit(text[i - 1]) && "年月日時分秒點歲".IndexOf(text[i]) >= 0) score += 12;
            int before = space ? i - 2 : i - 1;
            if (before >= 0 && "、。，,.!?！？;；".IndexOf(text[before]) >= 0) score -= 6;
            if (wide && "はがをにへでのと".IndexOf(text[i]) >= 0) score += 5;
            if (score < bestScore) { bestScore = score; best = i; }
        }
        if (best > 0) return best;
        // A single unbroken word: split near the middle without tearing a character.
        for (int offset = 0; offset < length; offset++)
            foreach (int i in new[] { middle + offset, middle - offset })
                if (i > 0 && i < length && Boundary(text, i) && !char.IsWhiteSpace(text[i])) return i;
        return -1;
    }

    internal static string[] Split(string text, int target = -1)
    {
        int at = Break(text, target);
        if (at <= 0) return null;
        string first = text.Substring(0, at).TrimEnd(), second = text.Substring(at).TrimStart();
        return first.Length == 0 || second.Length == 0 ? null : new[] { first, second };
    }

    private static bool Boundary(string text, int i)
    {
        if (char.IsLowSurrogate(text[i]) && char.IsHighSurrogate(text[i - 1])) return false;
        var category = char.GetUnicodeCategory(text, i);
        return category != UnicodeCategory.NonSpacingMark && category != UnicodeCategory.SpacingCombiningMark &&
            category != UnicodeCategory.EnclosingMark && text[i] != '‍' && text[i - 1] != '‍';
    }

    private static bool IsWide(char c)
    {
        return (c >= '⺀' && c <= '鿿') || (c >= '가' && c <= '힯') ||
            (c >= '豈' && c <= '﫿') || (c >= '＀' && c <= '￯');
    }
}
