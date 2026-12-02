// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The clock and timer source of streaming exchanges, backed by a <see cref="System.TimeProvider"/> so tests can advance virtual time.
    /// </summary>
    internal sealed class StreamingClock
    {
        /// <summary>The production clock, backed by <see cref="TimeProvider.System"/>.</summary>
        public static StreamingClock System { get; } = new(TimeProvider.System);

        public StreamingClock(TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);

            TimeProvider = timeProvider;
        }

        /// <summary>
        /// The longest slice armed on a single underlying timer; <see cref="TimeProvider.CreateTimer"/> rejects due times above
        /// <c>uint.MaxValue - 1</c> ms (about 49.7 days), so longer durations are chained from slices of at most this length.
        /// </summary>
        public static readonly TimeSpan MaxTimerDueTime = TimeSpan.FromDays(45);

        /// <summary>
        /// The longest duration a streaming timer needs: 3x the largest liveness interval, <c>uint.MaxValue</c> seconds.
        /// Longer durations are clamped to it.
        /// </summary>
        public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds((double)uint.MaxValue * 3);

        public TimeProvider TimeProvider { get; }

        public DateTimeOffset UtcNow => TimeProvider.GetUtcNow();

        /// <summary>
        /// Multiplies a protocol duration (at most <c>uint.MaxValue</c> seconds), such as <c>2T</c> or <c>3L</c>, without overflowing
        /// <see cref="TimeSpan"/>; the result is clamped to <see cref="MaxDuration"/>.
        /// </summary>
        public static TimeSpan Scale(TimeSpan duration, int factor)
        {
            double seconds = duration.TotalSeconds * factor;
            return seconds >= MaxDuration.TotalSeconds ? MaxDuration : duration * factor;
        }

        /// <summary>
        /// Adds <paramref name="duration"/> to <paramref name="time"/>, clamping at <see cref="DateTimeOffset.MaxValue"/>.
        /// </summary>
        public static DateTimeOffset AddClamped(DateTimeOffset time, TimeSpan duration) =>
            duration >= DateTimeOffset.MaxValue - time ? DateTimeOffset.MaxValue : time + duration;

        /// <summary>
        /// Creates a timer that invokes <paramref name="callback"/> once after <paramref name="dueTime"/>; <see cref="ITimer.Change"/> re-arms it.
        /// Any positive duration up to <see cref="MaxDuration"/> is supported.
        /// </summary>
        public ITimer CreateOneShotTimer(TimeSpan dueTime, Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);

            return new ChainedTimer(TimeProvider, callback, dueTime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Creates a timer that invokes <paramref name="callback"/> every <paramref name="period"/>, first after one period.
        /// Any positive period up to <see cref="MaxDuration"/> is supported.
        /// </summary>
        public ITimer CreatePeriodicTimer(TimeSpan period, Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);

            return new ChainedTimer(TimeProvider, callback, period, period);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) =>
            delay <= MaxTimerDueTime || delay == Timeout.InfiniteTimeSpan
                ? Task.Delay(delay, TimeProvider, cancellationToken)
                : LongDelayAsync(delay, cancellationToken);

        private async Task LongDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            TaskCompletionSource elapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ITimer timer = CreateOneShotTimer(delay, () => elapsed.TrySetResult());
            await elapsed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// A timer of any duration up to <see cref="MaxDuration"/>: one underlying timer is re-armed with slices of at most
        /// <see cref="MaxTimerDueTime"/> until the deadline on the time provider's clock is reached. The callback runs outside the lock,
        /// and an exception it throws is traced rather than left to crash the timer thread.
        /// </summary>
        private sealed class ChainedTimer : ITimer
        {
            private readonly object _lock = new();
            private readonly TimeProvider _timeProvider;
            private readonly Action _callback;
            private readonly ITimer _inner;
            private DateTimeOffset _deadline;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _armed;
            private bool _finalSlice;
            private bool _disposed;

            public ChainedTimer(TimeProvider timeProvider, Action callback, TimeSpan dueTime, TimeSpan period)
            {
                _timeProvider = timeProvider;
                _callback = callback;
                lock (_lock)
                {
                    _inner = timeProvider.CreateTimer(static state => ((ChainedTimer)state!).OnSliceElapsed(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    Change(dueTime, period);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                ValidateDuration(dueTime, nameof(dueTime));
                ValidateDuration(period, nameof(period));

                lock (_lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? Timeout.InfiniteTimeSpan : Clamp(period);
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _armed = false;
                        return _inner.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    }

                    Arm_NoLock(Clamp(dueTime));
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _armed = false;
                }

                _inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private static void ValidateDuration(TimeSpan duration, string argumentName)
            {
                if (duration < TimeSpan.Zero && duration != Timeout.InfiniteTimeSpan)
                {
                    throw new ArgumentOutOfRangeException(argumentName, duration, "The duration must be non-negative or infinite.");
                }
            }

            private static TimeSpan Clamp(TimeSpan duration) => duration > MaxDuration ? MaxDuration : duration;

            private void Arm_NoLock(TimeSpan duration)
            {
                _deadline = AddClamped(_timeProvider.GetUtcNow(), duration);
                _armed = true;
                ArmSlice_NoLock(duration);
            }

            private void ArmSlice_NoLock(TimeSpan remaining)
            {
                _finalSlice = remaining <= MaxTimerDueTime;
                _inner.Change(_finalSlice ? remaining : MaxTimerDueTime, Timeout.InfiniteTimeSpan);
            }

            private void OnSliceElapsed()
            {
                lock (_lock)
                {
                    if (_disposed || !_armed)
                    {
                        return;
                    }

                    if (!_finalSlice)
                    {
                        TimeSpan remaining = _deadline - _timeProvider.GetUtcNow();
                        if (remaining > TimeSpan.Zero)
                        {
                            ArmSlice_NoLock(remaining);
                            return;
                        }
                    }

                    if (_period == Timeout.InfiniteTimeSpan)
                    {
                        _armed = false;
                    }
                    else
                    {
                        Arm_NoLock(_period);
                    }
                }

                try
                {
                    _callback();
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"A streaming timer callback threw: {ex}");
                }
            }
        }
    }

    /// <summary>
    /// The timers of one streaming exchange (ADR 25 "Timeout support"):
    /// <list type="bullet">
    /// <item>the exchange timeout <c>T</c>, started once and never reset;</item>
    /// <item>the liveness timer, firing after 3x the liveness interval <c>L</c> without a message from the peer;</item>
    /// <item>the heartbeat timer, firing whenever this side has sent nothing for <c>L</c>; and</item>
    /// <item>the tombstone eviction timer, firing once the terminal exchange's tombstone has been kept for its retention (2x <c>T</c>).</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Callbacks run on the time provider's timer threads, outside this object's lock. A callback never fires after
    /// <see cref="StopActivityTimers"/> (for the exchange, liveness, and heartbeat timers) or <see cref="Dispose"/>. The liveness and heartbeat
    /// timers compare against the clock when they fire, so a restart racing with an already-queued callback never fires it early.
    /// </remarks>
    internal sealed class ExchangeTimers : IDisposable
    {
        private readonly object _lock = new();
        private readonly StreamingClock _clock;

        private ITimer? _exchangeTimer;
        private ITimer? _livenessTimer;
        private ITimer? _heartbeatTimer;
        private ITimer? _evictionTimer;
        private Action? _onSilence;
        private Action? _onHeartbeatDue;
        private TimeSpan _livenessInterval;
        private DateTimeOffset _livenessDeadline;
        private DateTimeOffset _lastSentAt;
        private bool _activityStopped;
        private bool _disposed;

        public ExchangeTimers(StreamingClock clock)
        {
            ArgumentNullException.ThrowIfNull(clock);

            _clock = clock;
        }

        /// <summary>The number of timers currently allocated.</summary>
        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    return (_exchangeTimer != null ? 1 : 0) + (_livenessTimer != null ? 1 : 0) + (_heartbeatTimer != null ? 1 : 0) + (_evictionTimer != null ? 1 : 0);
                }
            }
        }

        /// <summary>
        /// Starts the exchange timeout; it is never reset.
        /// </summary>
        public void StartExchangeTimeout(TimeSpan timeout, Action onElapsed)
        {
            ArgumentNullException.ThrowIfNull(onElapsed);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

            lock (_lock)
            {
                if (_activityStopped || _disposed)
                {
                    return;
                }

                if (_exchangeTimer != null)
                {
                    throw new InvalidOperationException("The exchange timeout has already started.");
                }

                _exchangeTimer = _clock.CreateOneShotTimer(timeout, () => FireIfActive(onElapsed));
            }
        }

        /// <summary>
        /// Starts liveness: <paramref name="onSilence"/> fires after 3x <paramref name="livenessInterval"/> without a message from the
        /// peer, and <paramref name="onHeartbeatDue"/> whenever this side has sent nothing for <paramref name="livenessInterval"/>.
        /// </summary>
        public void StartLiveness(TimeSpan livenessInterval, Action onSilence, Action onHeartbeatDue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(livenessInterval, TimeSpan.Zero);
            ArgumentNullException.ThrowIfNull(onSilence);
            ArgumentNullException.ThrowIfNull(onHeartbeatDue);

            lock (_lock)
            {
                if (_activityStopped || _disposed)
                {
                    return;
                }

                if (_livenessTimer != null)
                {
                    throw new InvalidOperationException("Liveness has already started.");
                }

                DateTimeOffset now = _clock.UtcNow;
                _livenessInterval = livenessInterval;
                _onSilence = onSilence;
                _onHeartbeatDue = onHeartbeatDue;
                _livenessDeadline = StreamingClock.AddClamped(now, StreamingClock.Scale(livenessInterval, 3));
                _lastSentAt = now;
                _livenessTimer = _clock.CreateOneShotTimer(StreamingClock.Scale(livenessInterval, 3), OnLivenessTimerFired);
                _heartbeatTimer = _clock.CreateOneShotTimer(livenessInterval, OnHeartbeatTimerFired);
            }
        }

        /// <summary>
        /// Restarts the liveness timer: call on every message received from the peer for the exchange.
        /// </summary>
        public void NotifyPeerMessageReceived()
        {
            lock (_lock)
            {
                if (_livenessTimer == null || _activityStopped)
                {
                    return;
                }

                _livenessDeadline = StreamingClock.AddClamped(_clock.UtcNow, StreamingClock.Scale(_livenessInterval, 3));
                _livenessTimer.Change(StreamingClock.Scale(_livenessInterval, 3), Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Restarts the heartbeat interval: call on every message this side hands over on the topic it produces on.
        /// </summary>
        public void NotifyMessageSent()
        {
            lock (_lock)
            {
                if (_heartbeatTimer == null || _activityStopped)
                {
                    return;
                }

                _lastSentAt = _clock.UtcNow;
                _heartbeatTimer.Change(_livenessInterval, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Stops and releases the exchange, liveness, and heartbeat timers, once the exchange is terminal.
        /// </summary>
        public void StopActivityTimers()
        {
            lock (_lock)
            {
                _activityStopped = true;
                DisposeActivityTimers_NoLock();
            }
        }

        /// <summary>
        /// Starts the tombstone eviction timer; it stops the activity timers first.
        /// </summary>
        public void StartTombstoneEviction(TimeSpan retention, Action onEvict)
        {
            ArgumentNullException.ThrowIfNull(onEvict);

            lock (_lock)
            {
                _activityStopped = true;
                DisposeActivityTimers_NoLock();

                if (_disposed || _evictionTimer != null)
                {
                    return;
                }

                _evictionTimer = _clock.CreateOneShotTimer(retention > TimeSpan.Zero ? retention : TimeSpan.Zero, () =>
                {
                    lock (_lock)
                    {
                        if (_disposed)
                        {
                            return;
                        }
                    }

                    onEvict();
                });
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _activityStopped = true;
                DisposeActivityTimers_NoLock();
                _evictionTimer?.Dispose();
                _evictionTimer = null;
            }
        }

        private void FireIfActive(Action callback)
        {
            lock (_lock)
            {
                if (_activityStopped || _disposed)
                {
                    return;
                }
            }

            callback();
        }

        private void OnLivenessTimerFired()
        {
            Action? onSilence;
            lock (_lock)
            {
                if (_activityStopped || _disposed || _livenessTimer == null)
                {
                    return;
                }

                TimeSpan remaining = _livenessDeadline - _clock.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    // A message from the peer restarted the timer after this callback was queued.
                    _livenessTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }

                onSilence = _onSilence;
            }

            onSilence?.Invoke();
        }

        private void OnHeartbeatTimerFired()
        {
            Action? onHeartbeatDue;
            lock (_lock)
            {
                if (_activityStopped || _disposed || _heartbeatTimer == null)
                {
                    return;
                }

                DateTimeOffset now = _clock.UtcNow;
                TimeSpan remaining = StreamingClock.AddClamped(_lastSentAt, _livenessInterval) - now;
                if (remaining > TimeSpan.Zero)
                {
                    _heartbeatTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }

                // The heartbeat is itself a sent message; re-arm for the next interval.
                _lastSentAt = now;
                _heartbeatTimer.Change(_livenessInterval, Timeout.InfiniteTimeSpan);
                onHeartbeatDue = _onHeartbeatDue;
            }

            onHeartbeatDue?.Invoke();
        }

        private void DisposeActivityTimers_NoLock()
        {
            _exchangeTimer?.Dispose();
            _exchangeTimer = null;
            _livenessTimer?.Dispose();
            _livenessTimer = null;
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            _onSilence = null;
            _onHeartbeatDue = null;
        }
    }
}
