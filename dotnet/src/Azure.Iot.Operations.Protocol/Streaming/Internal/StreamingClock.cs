// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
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

        public TimeProvider TimeProvider { get; }

        public DateTimeOffset UtcNow => TimeProvider.GetUtcNow();

        /// <summary>
        /// Creates a timer that invokes <paramref name="callback"/> once after <paramref name="dueTime"/>; <see cref="ITimer.Change"/> re-arms it.
        /// </summary>
        public ITimer CreateOneShotTimer(TimeSpan dueTime, Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);

            return TimeProvider.CreateTimer(static state => ((Action)state!)(), callback, dueTime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Creates a timer that invokes <paramref name="callback"/> every <paramref name="period"/>, first after one period.
        /// </summary>
        public ITimer CreatePeriodicTimer(TimeSpan period, Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);

            return TimeProvider.CreateTimer(static state => ((Action)state!)(), callback, period, period);
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) =>
            Task.Delay(delay, TimeProvider, cancellationToken);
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
                _livenessDeadline = now + (livenessInterval * 3);
                _lastSentAt = now;
                _livenessTimer = _clock.CreateOneShotTimer(livenessInterval * 3, OnLivenessTimerFired);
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

                _livenessDeadline = _clock.UtcNow + (_livenessInterval * 3);
                _livenessTimer.Change(_livenessInterval * 3, Timeout.InfiniteTimeSpan);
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
                TimeSpan remaining = _lastSentAt + _livenessInterval - now;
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
