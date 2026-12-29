namespace CloudLitePlayer.Services;

// 只调整歌词页装饰效果，逐字时间轴、音频和窗口动画保持独立。
internal readonly record struct VisualBudget(int RhythmHz, int FlowHz)
{
    internal static VisualBudget For(int profile, int animationHz)
    {
        int limit = animationHz <= 0 ? 60 : Math.Min(animationHz, 360);
        var (rhythm, flow) = profile switch
        {
            1 => (24, 12),
            2 => (45, 24),
            3 => (90, 45),
            4 => (limit, limit),
            _ => (limit switch { 30 => 24, 60 => 45, _ => 60 }, 30)
        };
        return new(Math.Min(limit, rhythm), Math.Min(limit, Math.Min(rhythm, flow)));
    }
}

internal struct VisualClock
{
    private double _next;
    private double _last;
    private int _rate;
    private double _window;
    private int _count;
    public double UpdatesPerSecond { get; private set; }

    // 按截止时间推进，保留不能整除的刷新间隔。发生长停顿时只取一帧，不补发。
    public bool TryStep(double now, int rate, out double elapsed)
    {
        elapsed = 0;
        if (_rate != rate || now < _last || now - _last > 0.25)
        {
            _rate = rate;
            _last = _window = now;
            _next = now + 1.0 / rate;
            _count = 0;
            UpdatesPerSecond = 0;
            return false;
        }
        if (now + 0.000001 < _next) return false;
        double interval = 1.0 / rate;
        _next += interval;
        if (_next + 0.000001 <= now) _next = now + interval;
        elapsed = now - _last;
        _last = now;
        _count++;
        if (now - _window >= 1.0)
        {
            UpdatesPerSecond = _count / (now - _window);
            _count = 0;
            _window = now;
        }
        return true;
    }
}
