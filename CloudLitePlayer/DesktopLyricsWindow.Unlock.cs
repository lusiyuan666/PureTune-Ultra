using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPixel { public int X, Y; }
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPixel point);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private DispatcherTimer? _unlockWatch;
    private Point _hoverOrigin;
    private long _hoverStart, _lastOver;
    private Rect _unlockArea;
    private bool CanUnlockHere => IsVisible && _options.Locked && _gameTarget == IntPtr.Zero;

    private void UpdateUnlockWatch()
    {
        if (!CanUnlockHere) { StopUnlockWatch(); return; }
        if (_unlockWatch == null)
        {
            _unlockWatch = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                { Interval = TimeSpan.FromMilliseconds(100) };
            _unlockWatch.Tick += CheckUnlockHover;
        }
        _unlockWatch.Start();
    }

    private void StopUnlockWatch()
    {
        _unlockWatch?.Stop();
        ResetUnlockHover();
    }

    private void ResetUnlockHover()
    {
        _hoverStart = _lastOver = 0;
        if (UnlockHint != null) UnlockHint.IsOpen = false;
    }

    // The layered window must stay transparent to input throughout the dwell.
    // Use the shaped runs rather than the much wider invisible window rectangle.
    private Rect TextAt(Point point)
    {
        Rect Find(DesktopLyricText text)
        {
            if (!text.IsVisible || text.Text.Length == 0 || text.LineScale <= 0) return Rect.Empty;
            var origin = text.TranslatePoint(new Point(), Root);
            var clip = new Rect(origin, text.RenderSize);
            clip.Intersect(new Rect(Root.RenderSize));
            if (!clip.Contains(point)) return Rect.Empty;
            Rect span = Rect.Empty;
            foreach (var part in text.Parts)
            {
                var r = part.Bounds;
                if (r.IsEmpty) continue;
                r.Offset(part.Motion.X, part.Motion.Y);
                r.Scale(text.LineScale, text.LineScale);
                r.Offset(origin.X + text.Origin.X, origin.Y + text.Origin.Y);
                r.Inflate(5, 5);
                if (point.Y >= r.Top && point.Y <= r.Bottom) span.Union(r);
            }
            span.Intersect(clip);
            return span.Contains(point) ? span : Rect.Empty;
        }

        foreach (var row in _rows)
        {
            if (!row.Stack.IsVisible) continue;
            var area = Find(row.Text);
            if (area.IsEmpty) area = Find(row.Translation);
            if (area.IsEmpty) area = Find(row.Phonetic);
            if (!area.IsEmpty) return area;
        }
        return Rect.Empty;
    }

    private void CheckUnlockHover(object? sender, EventArgs e)
    {
        if (!CanUnlockHere) { StopUnlockWatch(); return; }
        if (UnlockHint.IsOpen && UnlockHint.Child.IsMouseOver)
        {
            _lastOver = Environment.TickCount64;
            return;
        }
        if (IsConfiguring || !GetCursorPos(out var pixel) ||
            GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || GetAsyncKeyState(4) < 0)
        {
            ResetUnlockHover();
            return;
        }
        AdvanceUnlockHover(Root.PointFromScreen(new Point(pixel.X, pixel.Y)), Environment.TickCount64);
    }

    private void AdvanceUnlockHover(Point p, long now)
    {
        if (!CanUnlockHere) { ResetUnlockHover(); return; }
        if (UnlockHint.IsOpen)
        {
            // Keep a short path from the lyric to the button even across a line change.
            if (_unlockArea.Contains(p)) _lastOver = now;
            else if (now - _lastOver >= 350) ResetUnlockHover();
            return;
        }
        var area = TextAt(p);
        if (area.IsEmpty) { _hoverStart = 0; return; }
        if (_hoverStart == 0 || (p - _hoverOrigin).LengthSquared > 36)
        {
            _hoverOrigin = p;
            _hoverStart = now;
            return;
        }
        if (now - _hoverStart < 700) return;
        double left = Math.Min(area.Right + 3, Math.Max(0, Root.ActualWidth - 31));
        double top = area.Top - 31;
        UnlockHint.HorizontalOffset = left;
        UnlockHint.VerticalOffset = top;
        _unlockArea = Rect.Union(area, new Rect(left, top, 30, 30));
        _unlockArea.Inflate(6, 6);
        _lastOver = now;
        UnlockHint.IsOpen = true;
    }

    private void UnlockHint_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!CanUnlockHere) return;
        SetClickThrough(false);
        SetLocked(false);
        ShowToolbar(true);
    }
}
