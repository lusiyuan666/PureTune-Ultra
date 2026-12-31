namespace CloudLitePlayer.Services;

public sealed class DesktopLyricsBounds
{
    public double Width { get; set; }
    public double Height { get; set; }
    public double FontSize { get; set; }
    public double? Left { get; set; }
    public double? Top { get; set; }
    public string? Alignment { get; set; }
}

public sealed class DesktopLyricsOptions
{
    // Empty until the desktop window migrates the previous style and geometry.
    public string Layout { get; set; } = "";
    public string Sweep { get; set; } = "Real";
    public string LastSweep { get; set; } = "Real";
    public string Effect { get; set; } = "Lift";
    public string LongLine { get; set; } = "Smart";
    public string Translation { get; set; } = "Both";
    public string LastTranslation { get; set; } = "Both";
    public string Alignment { get; set; } = "Center";
    public string Theme { get; set; } = "Clear";
    public string FontName { get; set; } = "";
    public int Weight { get; set; } = 600;
    public double Spacing { get; set; }
    public double Outline { get; set; }
    public double Shadow { get; set; } = .7;
    public double BackgroundOpacity { get; set; } = .42;
    public double Radius { get; set; } = 16;
    public double Opacity { get; set; } = .92;
    public string SungColor { get; set; } = "#FFFFFF";
    public string UnsungColor { get; set; } = "#92FFFFFF";
    public string TranslationColor { get; set; } = "#C0FFFFFF";
    public int LineCount { get; set; } = 5;
    public bool Blur { get; set; }
    public bool FocusAbove { get; set; }
    public bool ReducedMotion { get; set; }
    public bool Snap { get; set; } = true;
    public bool Locked { get; set; }
    public bool HideOnLyricsPage { get; set; }
    // Editor view of the existing root setting. Keep one persisted game preference.
    internal bool HideOnGame { get; set; }
    public bool AlternateScreenOnFullscreen { get; set; }
    public bool HideOnFullscreen { get; set; }
    public bool HideWithoutLyrics { get; set; }
    public int PauseHideSeconds { get; set; }
    public bool Hdr { get; set; }
    public bool DimOnPause { get; set; } = true;
    public double HdrStrength { get; set; } = .55;
    public Dictionary<string, DesktopLyricsBounds> Bounds { get; set; } = new();

    internal static bool IsColor(string? value) =>
        value is { Length: 7 or 9 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    public void Normalize()
    {
        static double Limit(double value, double low, double high, double fallback = 0) =>
            double.IsFinite(value) ? Math.Clamp(value, low, high) : fallback;

        if (Layout is not ("Single" or "Double" or "Alternate" or "Classic" or "Immersive" or "Game")) Layout = "";
        if (Sweep is not ("Real" or "Smart" or "Follow" or "Line")) Sweep = "Real";
        if (LastSweep is not ("Real" or "Smart" or "Follow")) LastSweep = "Real";
        if (Effect is not ("Lift" or "Sweep" or "Soft" or "Immersive")) Effect = "Lift";
        if (LongLine is not ("Smart" or "Follow" or "Shrink" or "Scroll")) LongLine = "Smart";
        if (LastTranslation is not ("Both" or "Roman" or "All" or "Only")) LastTranslation = "Both";
        if (Translation is not ("Both" or "Original" or "Roman" or "All" or "Only")) Translation = "Both";
        if (Alignment is not ("Left" or "Right" or "Center") &&
            !(Alignment == "Alternate" && Layout == "Alternate")) Alignment = "Center";
        if (Theme is not ("Clear" or "Glass" or "Album" or "Contrast")) Theme = "Clear";
        FontName ??= "";
        Weight = Math.Clamp(Weight, 100, 900);
        Spacing = Limit(Spacing, 0, 20);
        Outline = Limit(Outline, 0, 4);
        Shadow = Limit(Shadow, 0, 1, .7);
        BackgroundOpacity = Limit(BackgroundOpacity, 0, 1, .42);
        Radius = Limit(Radius, 0, 40, 16);
        Opacity = Limit(Opacity, .2, 1, .92);
        if (!IsColor(SungColor)) SungColor = "#FFFFFF";
        if (!IsColor(UnsungColor)) UnsungColor = "#92FFFFFF";
        if (!IsColor(TranslationColor)) TranslationColor = "#C0FFFFFF";
        if (LineCount is not (0 or 3 or 5 or 7)) LineCount = 5;
        PauseHideSeconds = Math.Clamp(PauseHideSeconds, 0, 60);
        HdrStrength = Limit(HdrStrength, 0, 1, .55);
        Bounds ??= new();
    }
}
