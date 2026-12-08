// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    /// <summary>
    /// A deterministic <see cref="TimeProvider"/>: time moves only when <see cref="Advance"/> is called, which fires due timers in order
    /// on the calling thread.
    /// </summary>
    internal sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public int LiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    return _timers.Count;
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        // Elapsed time follows the manual clock too.
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ManualTimer timer = new(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset target;
            lock (_lock)
            {
                target = _now + by;
            }

            while (true)
            {
                ManualTimer? next = null;
                lock (_lock)
                {
                    foreach (ManualTimer timer in _timers)
                    {
                        if (timer.DueAt is { } due && due <= target && (next == null || due < next.DueAt))
                        {
                            next = timer;
                        }
                    }

                    if (next == null)
                    {
                        _now = target;
                        return;
                    }

                    if (next.DueAt > _now)
                    {
                        _now = next.DueAt!.Value;
                    }

                    next.DueAt = next.Period > TimeSpan.Zero ? _now + next.Period : null;
                }

                next.Fire();
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            // Like System.Threading.Timer, reject due times and periods above uint.MaxValue - 1 ms (about 49.7 days).
            private static readonly TimeSpan MaxSupportedTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

            public DateTimeOffset? DueAt { get; set; }

            public TimeSpan Period { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(dueTime, MaxSupportedTimeout);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(period, MaxSupportedTimeout);

                lock (owner._lock)
                {
                    if (!owner._timers.Contains(this))
                    {
                        return false;
                    }

                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                    return true;
                }
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._lock)
                {
                    owner._timers.Remove(this);
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
