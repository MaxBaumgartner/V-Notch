using System.Diagnostics;
using System.Text;

namespace VNotch.Services.Spotlight;

/// <summary>
/// Where the time between the key press and Spotlight's first moving frame goes: one log line per opening, so a
/// slow opening can be explained afterwards. UI thread only.
/// </summary>
internal sealed class OpeningClock
{
    private readonly StringBuilder _steps = new();
    private long _start;
    private long _last;

    internal bool IsRunning { get; private set; }

    /// <param name="requestedAt">Timestamp of the key press; 0 = now.</param>
    internal void Start(long requestedAt)
    {
        _start = _last = requestedAt != 0 ? requestedAt : Stopwatch.GetTimestamp();
        _steps.Clear();
        IsRunning = true;
    }

    /// <summary>Ends a step; steps under a millisecond are left out of the line.</summary>
    internal void Mark(string step)
    {
        if (!IsRunning) return;
        long now = Stopwatch.GetTimestamp();
        double ms = Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
        _last = now;
        if (ms < 1) return;
        if (_steps.Length > 0) _steps.Append(", ");
        _steps.Append(step).Append(' ').Append(ms.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Watches the first frames of the animation, then hands over the line for the log.</summary>
    internal void FinishAfterFrames(Action<string> log)
    {
        if (Finish() is not { } line) return;
        long start = _last, last = _last;
        int frames = 0;
        double longest = 0;
        void OnFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            longest = Math.Max(longest, Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
            last = now;
            ++frames;
            if (Stopwatch.GetElapsedTime(start, now) < WatchTime) return;
            System.Windows.Media.CompositionTarget.Rendering -= OnFrame;
            log($"{line}, then {frames} frames in {WatchTime.TotalMilliseconds:0} ms, longest wait {longest:0} ms");
        }
        System.Windows.Media.CompositionTarget.Rendering += OnFrame;
    }

    private static readonly TimeSpan WatchTime = TimeSpan.FromMilliseconds(400);

    /// <summary>The line for the log, or null when no opening is being timed.</summary>
    internal string? Finish()
    {
        if (!IsRunning) return null;
        IsRunning = false;
        double total = Stopwatch.GetElapsedTime(_start, _last).TotalMilliseconds;
        return $"Moving {total.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} ms after the key press ({_steps})";
    }
}
