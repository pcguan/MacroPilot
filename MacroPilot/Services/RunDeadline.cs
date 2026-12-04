using System;
using System.Threading;

namespace MacroPilot.Services;

internal sealed class RunDeadline : IDisposable
{
    private readonly CancellationTokenSource _run;
    private readonly DateTime _end;
    private readonly Timer _timer;
    private readonly object _sync = new();
    private bool _disposed;

    public RunDeadline(CancellationTokenSource run, DateTime end)
    {
        _run = run;
        _end = end;
        _timer = new Timer(_ => Check(), null, Timeout.Infinite, Timeout.Infinite);
        Check();
    }

    private void Check()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var remaining = _end - DateTime.Now;
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(Math.Clamp((int)Math.Ceiling(Math.Min(remaining.TotalMilliseconds, 1000)), 1, 1000), Timeout.Infinite);
                return;
            }
        }
        _run.Cancel();
    }

    public void Dispose()
    {
        lock (_sync) { _disposed = true; _timer.Dispose(); }
    }
}
