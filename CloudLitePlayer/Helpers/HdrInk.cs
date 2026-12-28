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

    // RenderTargetBitmap stores the SDR alpha in A. Store the protected core
    // in B once per raster, so the sweep never samples neighbours per frame.
    // Preserve a reduced core on thin strokes instead of erasing them at 1x.
    internal static void ProtectEdges(byte[] bgra, int width, double scale)
    {
        int pitch = width * 4;
        float strength = Math.Clamp((float)scale * .5f, .35f, 1);
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 0) { bgra[i] = 0; continue; }
            int x = i % pitch;
            int horizontal = x == 0 || x + 4 == pitch ? 0 : Math.Min(bgra[i - 1], bgra[i + 7]);
            int vertical = i < pitch || i + pitch >= bgra.Length ? 0 :
                Math.Min(bgra[i + 3 - pitch], bgra[i + 3 + pitch]);
            float inner = Math.Clamp((Math.Min(horizontal, vertical) / 255f - .12f) / .8f, 0, 1);
            float smooth = inner * inner * (3 - 2 * inner);
            // Max support limits attenuation for a one-pixel horizontal or vertical stem.
            float protection = strength * (1 - smooth) * (1 - .48f * Math.Max(horizontal, vertical) / 255f);
            bgra[i] = (byte)MathF.Round(a * (1 - .62f * protection));
        }
    }

    internal static void Fill(float[] table, float gain)
    {
        for (int i = 0; i < table.Length; ++i)
            table[i] = Coverage(i / 255f, gain);
    }
}
