namespace CloudLitePlayer.Helpers;

// WPF already paints the antialiased SDR glyph. Only modulate the extra
// light. A fixed fraction of a 3000-nit signal can turn a faint edge into
// a second bright stroke, particularly on thin text.
internal static class HdrInk
{
    internal static float Coverage(float alpha, float gain)
    {
        float fringe = 1 - alpha;
        return alpha * alpha / (1 + .55f * gain * fringe * fringe);
    }

    internal static void Fill(float[] table, float gain)
    {
        for (int i = 0; i < table.Length; ++i)
            table[i] = Coverage(i / 255f, gain);
    }
}
