using System.Globalization;

namespace CloudLitePlayer.Services;

internal static class TextLimits
{
    // Bounds in UTF-16 units (settings, Win32, query fields), keeping the last
    // complete text element so even joined emoji and accents survive round trips.
    internal static string Prefix(string value, int limit)
    {
        if (value.Length <= limit) return value;
        int end = 0;
        while (end < limit)
        {
            int next = end + StringInfo.GetNextTextElementLength(value.AsSpan(end));
            if (next > limit) break;
            end = next;
        }
        return value[..end];
    }
}
