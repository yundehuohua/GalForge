using System.Diagnostics;
using Avalonia.Threading;
using GalForge.Core.Operations;

namespace GalForge.App.Presentation;

/// <summary>
/// Coalescing progress reporter that limits UI-thread progress dispatches to ~20 Hz
/// while always delivering the first, trailing, and final updates so large extractions never flood the UI queue.
/// </summary>
public sealed class ThrottledProgress(Action<OperationProgress> onReport, int minIntervalMs = 50) : IProgress<OperationProgress>
{
    private readonly int _minIntervalMs = Math.Max(16, minIntervalMs);
    private readonly long _minTicks = (long)(Math.Max(16, minIntervalMs) / 1000.0 * Stopwatch.Frequency);
    private readonly object _gate = new();
    private long _lastDispatchTick;
    private OperationProgress? _latest;
    private bool _postScheduled;
    private bool _trailingScheduled;
    private bool _completed;

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _latest = null;
        }
    }

    public void Report(OperationProgress value)
    {
        bool isTerminal = value.Total > 0 && value.Completed >= value.Total;
        long now = Stopwatch.GetTimestamp();
        bool postNow = false;
        bool scheduleTrailing = false;

        lock (_gate)
        {
            if (_completed) return;
            _latest = value;
            if (isTerminal || _lastDispatchTick == 0 || now - _lastDispatchTick >= _minTicks)
            {
                if (!_postScheduled)
                {
                    _postScheduled = true;
                    _lastDispatchTick = now;
                    postNow = true;
                }
            }
            else if (!_postScheduled && !_trailingScheduled)
            {
                _trailingScheduled = true;
                scheduleTrailing = true;
            }
        }

        if (postNow)
        {
            Dispatch();
        }
        else if (scheduleTrailing)
        {
            _ = ScheduleTrailingFlushAsync();
        }
    }

    private async Task ScheduleTrailingFlushAsync()
    {
        await Task.Delay(_minIntervalMs).ConfigureAwait(false);
        bool postNow = false;
        lock (_gate)
        {
            _trailingScheduled = false;
            if (!_completed && _latest is not null && !_postScheduled)
            {
                _postScheduled = true;
                _lastDispatchTick = Stopwatch.GetTimestamp();
                postNow = true;
            }
        }

        if (postNow)
        {
            Dispatch();
        }
    }

    private void Dispatch()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Flush();
        }
        else
        {
            Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
        }
    }

    private void Flush()
    {
        OperationProgress? snapshot;
        lock (_gate)
        {
            _postScheduled = false;
            if (_completed)
            {
                _latest = null;
                return;
            }
            snapshot = _latest;
            _latest = null;
        }

        if (snapshot is not null)
        {
            onReport(snapshot);
        }
    }
}
