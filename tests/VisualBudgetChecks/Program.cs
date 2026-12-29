using CloudLitePlayer.Services;
int count = 0;
void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException(label);
    ++count;
}
foreach (int hz in new[] { 30, 60, 75, 90, 120, 144, 160, 165, 240, 360 })
{
    for (int mode = 0; mode < 5; mode++)
    {
        var cap = VisualBudget.For(mode, hz);
        Check(cap.FlowHz <= cap.RhythmHz && cap.RhythmHz <= hz, "cap");
        if (mode == 4) Check(cap.FlowHz == hz, "high refresh");
        VisualClock rhythm = default, flow = default;
        int frames = 0, backgrounds = 0;
        for (int i = 0; i <= hz * 10; i++)
        {
            double now = i / (double)hz;
            if (!rhythm.TryStep(now, cap.RhythmHz, out _)) continue;
            frames++;
            if (flow.TryStep(now, cap.FlowHz, out _)) backgrounds++;
        }
        Check(Math.Abs(frames - cap.RhythmHz * 10) <= 1, "rhythm cadence");
        Check(Math.Abs(backgrounds - cap.FlowHz * 10) <= 2, $"background cadence {mode} {hz} {backgrounds}");
        Check(!rhythm.TryStep(100, cap.RhythmHz, out _), "no burst on resume");
        Check(!rhythm.TryStep(101, 1, out _), "mode reset");
    }
}
Check(VisualBudget.For(4, 0).FlowHz == 60, "missing display info");
Check(VisualBudget.For(-1, 160) == VisualBudget.For(0, 160), "setting fallback");
Console.WriteLine($"通过 {count} 项节奏与刷新率检查");
