namespace CloudLitePlayer.Helpers;

// The storyboard owns the path and presentation clock. Only change its
// playback rate, never restart it, when the spectrum changes.
internal sealed class BackdropMotion
{
    private double _average;
    private double _speed = 1;
    private double _age;
    private double _applied = 1;
    internal double Energy { get; private set; }
    internal double Speed => _speed;

    internal void Reset()
    {
        _average = Energy = _age = 0;
        _applied = _speed = 1;
    }

    internal bool Advance(ReadOnlySpan<float> spectrum, double seconds)
    {
        double target = 0;
        if (spectrum.Length >= 25)
        {
            // Use the same FFT frame as the cover. A sustained passage
            // carries the motion between attacks, including quiet vocals.
            double low = 0, mid = 0;
            for (int i = 1; i <= 24; i++)
            {
                double v = spectrum[i];
                if (!double.IsFinite(v) || v <= 0) continue;
                if (i <= 3) low += v;
                else mid += v;
            }
            target = Math.Clamp(0.43 * Math.Sqrt(low * 2) + 0.57 * Math.Sqrt(mid * 0.8), 0, 1);
        }
        _average += (target - _average) * (1 - Math.Exp(-seconds * 1.4));
        Energy += (target - Energy) * (1 - Math.Exp(-seconds * (target > Energy ? 5.2 : 1.9)));
        double attack = Math.Clamp(2.5 * (target - _average), 0, 1);
        double rate = 0.72 + 0.97 * Energy + 0.33 * attack;
        _speed += (rate - _speed) * (1 - Math.Exp(-seconds * (rate > _speed ? 6 : 2.5)));

        // Keep WPF clock invalidations well below the FFT sampling rate.
        _age += seconds;
        if (_age < 0.10 || Math.Abs(_speed - _applied) < 0.018) return false;
        _age = 0;
        _applied = _speed;
        return true;
    }
}
