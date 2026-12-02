// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.ExchangeTestPackets;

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
            public DateTimeOffset? DueAt { get; set; }

            public TimeSpan Period { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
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

    public class ExchangeTableTests
    {
        private static readonly TimeSpan T = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan L = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

        private sealed class Recorder
        {
            public List<(Guid CorrelationId, HeartbeatKind Kind)> Heartbeats { get; } = [];

            public List<Guid> Unresponsive { get; } = [];

            public List<Guid> Terminated { get; } = [];

            public ExchangeTableCallbacks Callbacks => new(
                (entry, kind) => Heartbeats.Add((entry.CorrelationId, kind)),
                entry => Unresponsive.Add(entry.CorrelationId),
                entry => Terminated.Add(entry.CorrelationId));
        }

        private static ExchangeTable Table(ManualTimeProvider time, bool isExecutor, bool strict = false, Recorder? recorder = null) =>
            new(isExecutor, strict, "cmd", TimeSpan.FromSeconds(30), new StreamingClock(time), recorder?.Callbacks);

        [Fact]
        public void ExecutorDataBeginsExchange()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Data(id, 0, Ts("i", 1)));

            Assert.Equal(DispatchDisposition.BeganExchange, result.Disposition);
            Assert.Equal(InboundAction.AcceptData, result.Decision!.Value.Action);
            Assert.Equal(T, result.Entry!.ExchangeTimeout);
            Assert.Equal(1, table.ActiveCount);
            Assert.Equal(1, time.LiveTimerCount);

            DispatchResult next = table.Dispatch(Data(id, 1, Ts("i", 2)));
            Assert.Equal(DispatchDisposition.Existing, next.Disposition);
            Assert.Same(result.Entry, next.Entry);
            Assert.Equal(InboundAction.AcceptData, next.Decision!.Value.Action);
        }

        [Fact]
        public void PermissiveExecutorTakesOverAtHigherIndex()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);

            DispatchResult result = table.Dispatch(Data(Guid.NewGuid(), 4, Ts("i", 1)));

            Assert.Equal(DispatchDisposition.BeganExchange, result.Disposition);
            Assert.Equal(InboundAction.AcceptData, result.Decision!.Value.Action);
        }

        [Fact]
        public void StrictExecutorRejectsTakeoverWithIncompleteTombstone()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true, strict: true);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Data(id, 2, Ts("i", 1)));

            Assert.Equal(DispatchDisposition.RejectedUnknownCorrelation, result.Disposition);
            Assert.Equal(InboundAction.SendIncomplete, result.Decision!.Value.Action);
            Assert.Equal(StreamStatusCode.Incomplete, result.Decision.Value.ReplyStatusCode);
            Assert.Equal(2u, result.Decision.Value.ReplyReferenceIndex);
            Assert.Equal(ExchangeState.Failed, result.Entry!.StateMachine.State);

            // Later messages of the exchange find the tombstone and never begin it again.
            DispatchResult later = table.Dispatch(Data(id, 3, Ts("i", 2)));
            Assert.Equal(DispatchDisposition.Existing, later.Disposition);
            Assert.Equal(InboundAction.Ignore, later.Decision!.Value.Action);
        }

        [Fact]
        public void UnknownCorrelationCanceledIsAnsweredWithCanceledByPeerTombstone()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: true, recorder: recorder);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Status(id, StreamStatusCode.Canceled));

            Assert.Equal(DispatchDisposition.RejectedUnknownCorrelation, result.Disposition);
            Assert.Equal(InboundAction.ReplyCanceled, result.Decision!.Value.Action);
            Assert.Equal(ExchangeState.CanceledByPeer, result.Entry!.StateMachine.State);
            Assert.Equal([id], recorder.Terminated);

            // A canceling invoker's re-issue is answered again from the tombstone.
            DispatchResult reissue = table.Dispatch(Status(id, StreamStatusCode.Canceled));
            Assert.Equal(DispatchDisposition.Existing, reissue.Disposition);
            Assert.Equal(InboundAction.ReplyCanceled, reissue.Decision!.Value.Action);
        }

        [Fact]
        public void UnknownCorrelationLastAtIndexZeroIsBadRequest()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Last(id, 0, Ts("i", 1)));

            Assert.Equal(DispatchDisposition.RejectedUnknownCorrelation, result.Disposition);
            Assert.Equal(InboundAction.SendBadRequest, result.Decision!.Value.Action);
            Assert.Equal(StreamStatusCode.BadRequest, result.Decision.Value.ReplyStatusCode);
            Assert.Equal(InboundAction.Ignore, table.Dispatch(Last(id, 0, Ts("i", 2))).Decision!.Value.Action);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnknownCorrelationLastAboveZeroIsIncompleteEvenWhenPermissive(bool strict)
        {
            // TLA+ Fix 2: a last never begins an exchange; the repeated post-last heartbeat hits the tombstone.
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true, strict);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Last(id, 3, Ts("i", 1)));

            Assert.Equal(DispatchDisposition.RejectedUnknownCorrelation, result.Disposition);
            Assert.Equal(InboundAction.SendIncomplete, result.Decision!.Value.Action);
            Assert.Equal(StreamStatusCode.Incomplete, result.Decision.Value.ReplyStatusCode);
            Assert.Equal(3u, result.Decision.Value.ReplyReferenceIndex);
            Assert.Equal(3u, Assert.IsType<StreamIncompleteException>(result.Decision.Value.Error).ActualIndex);
            Assert.Equal(ExchangeState.Failed, result.Entry!.StateMachine.State);

            DispatchResult repeated = table.Dispatch(Last(id, 3, Ts("i", 2)));
            Assert.Equal(DispatchDisposition.Existing, repeated.Disposition);
            Assert.Equal(InboundAction.Ignore, repeated.Decision!.Value.Action);
            Assert.Equal(0, table.ActiveCount);
        }

        [Fact]
        public void UnknownCorrelationAliveAndOtherStatusesAreDiscarded()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);

            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Alive(Guid.NewGuid(), 1, Ts("i", 1))).Disposition);
            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Status(Guid.NewGuid(), StreamStatusCode.Failed)).Disposition);
            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Status(Guid.NewGuid(), StreamStatusCode.Unresponsive)).Disposition);
            Assert.Equal(0, table.Count);
            Assert.Equal(0, time.LiveTimerCount);
        }

        [Fact]
        public void InvokerDiscardsEveryUnknownCorrelation()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: false);

            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Data(Guid.NewGuid(), 0, Ts("e", 1), null)).Disposition);
            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Last(Guid.NewGuid(), 1, Ts("e", 1), null)).Disposition);
            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Status(Guid.NewGuid(), StreamStatusCode.Canceled, timeoutSeconds: null)).Disposition);
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void AddRejectsDuplicateCorrelation()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: false);
            Guid id = Guid.NewGuid();

            table.Add(id, T);

            Assert.Throws<InvalidOperationException>(() => table.Add(id, T));
        }

        [Fact]
        public void ExchangeTimeoutFiresAtTAndTombstoneIsEvictedAfterTwiceT()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: false, recorder: recorder);
            Guid id = Guid.NewGuid();
            ExchangeEntry entry = table.Add(id, T);

            time.Advance(T - Tick);
            Assert.Equal(ExchangeState.Active, entry.StateMachine.State);

            time.Advance(Tick);
            Assert.Equal(ExchangeState.TimedOut, entry.StateMachine.State);
            Assert.Equal([id], recorder.Terminated);

            // The tombstone keeps the correlation routable for 2T, holding only its eviction timer.
            Assert.Equal(1, time.LiveTimerCount);
            time.Advance((T * 2) - Tick);
            Assert.True(table.TryGet(id, out _));
            Assert.Equal(InboundAction.Ignore, table.Dispatch(Data(id, 0, Ts("e", 1), null)).Decision!.Value.Action);

            time.Advance(Tick);
            Assert.False(table.TryGet(id, out _));
            Assert.Equal(0, table.Count);
            Assert.Equal(0, time.LiveTimerCount);
        }

        [Fact]
        public void ExchangeTimeoutIsNotResetByTraffic()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: false);
            Guid id = Guid.NewGuid();
            ExchangeEntry entry = table.Add(id, T);

            for (int i = 0; i < 9; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                table.Dispatch(Data(id, (uint)i, Ts("e", i + 1), null));
            }

            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(ExchangeState.TimedOut, entry.StateMachine.State);
        }

        [Fact]
        public void CompletedTombstoneKeepsWatermarksUntilEviction()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: false);
            Guid id = Guid.NewGuid();
            ExchangeEntry entry = table.Add(id, T);

            table.Dispatch(Data(id, 0, Ts("e", 1), null));
            entry.StateMachine.MarkProducedLast();
            table.Dispatch(Last(id, 1, Ts("e", 2), null));
            Assert.Equal(ExchangeState.Completed, entry.StateMachine.State);

            // A late redelivery is never treated as a new exchange or new data.
            time.Advance(T);
            Assert.Equal(InboundAction.Ignore, table.Dispatch(Data(id, 0, Ts("e", 1), null)).Decision!.Value.Action);
            Assert.Equal(ExchangeState.Completed, entry.StateMachine.State);

            time.Advance(T);
            Assert.Equal(0, table.Count);
            Assert.Equal(0, time.LiveTimerCount);
        }

        [Fact]
        public void HeartbeatFiresAfterLWithoutSending()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: false, recorder: recorder);
            Guid id = Guid.NewGuid();
            ExchangeEntry entry = table.Add(id, TimeSpan.FromSeconds(60), L);

            time.Advance(L - Tick);
            Assert.Empty(recorder.Heartbeats);
            time.Advance(Tick);
            Assert.Equal([(id, HeartbeatKind.Alive)], recorder.Heartbeats);

            // Sending anything restarts the interval.
            time.Advance(L - Tick);
            entry.Timers.NotifyMessageSent();
            table.Dispatch(Data(id, 0, Ts("e", 1), null));
            time.Advance(L - Tick);
            Assert.Single(recorder.Heartbeats);
            time.Advance(Tick);
            Assert.Equal(2, recorder.Heartbeats.Count);

            // After its own last, the heartbeat repeats last; while canceling, it re-issues Canceled.
            entry.StateMachine.MarkProducedLast();
            time.Advance(L);
            Assert.Equal(HeartbeatKind.RepeatLast, recorder.Heartbeats[^1].Kind);

            table.Dispatch(Alive(id, 1, Ts("e", 2), null));
            entry.StateMachine.TryInitiateCancel();
            time.Advance(L);
            Assert.Equal(HeartbeatKind.ReissueCanceled, recorder.Heartbeats[^1].Kind);
            Assert.Equal(ExchangeState.Canceling, entry.StateMachine.State);
        }

        [Fact]
        public void LivenessTimeoutFiresAfterThreeLOfSilenceAndSendsUnresponsive()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: false, recorder: recorder);
            Guid id = Guid.NewGuid();
            ExchangeEntry entry = table.Add(id, TimeSpan.FromSeconds(60), L);

            // Every correlation-matched message restarts the 3L timer.
            time.Advance((L * 3) - Tick);
            table.Dispatch(Alive(id, 0, Ts("e", 1), null));
            time.Advance((L * 3) - Tick);
            Assert.Equal(ExchangeState.Active, entry.StateMachine.State);
            Assert.Empty(recorder.Unresponsive);

            time.Advance(Tick);
            Assert.Equal(ExchangeState.TimedOut, entry.StateMachine.State);
            Assert.Equal([id], recorder.Unresponsive);
            Assert.Equal(StreamingErrors.LivenessTimeoutName, Assert.IsType<AkriMqttException>(entry.StateMachine.TerminalError).TimeoutName);

            // Terminal: the activity timers are released; only the tombstone eviction (2T) remains.
            Assert.Equal(1, time.LiveTimerCount);
            int heartbeats = recorder.Heartbeats.Count;
            time.Advance(L * 2);
            Assert.Equal(heartbeats, recorder.Heartbeats.Count);
        }

        [Fact]
        public void CancelingLivenessTimeoutBecomesCanceledOwnWithoutUnresponsive()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: false, recorder: recorder);
            ExchangeEntry entry = table.Add(Guid.NewGuid(), TimeSpan.FromSeconds(60), L);
            entry.StateMachine.TryInitiateCancel();

            time.Advance(L * 3);

            Assert.Equal(ExchangeState.CanceledOwn, entry.StateMachine.State);
            Assert.Empty(recorder.Unresponsive);
        }

        [Fact]
        public void ExecutorLearnsLivenessFromFirstRequest()
        {
            ManualTimeProvider time = new();
            Recorder recorder = new();
            using ExchangeTable table = Table(time, isExecutor: true, recorder: recorder);
            Guid id = Guid.NewGuid();

            DispatchResult result = table.Dispatch(Data(id, 0, Ts("i", 1), timeoutSeconds: 60, livenessSeconds: 2));
            Assert.Equal(TimeSpan.FromSeconds(60), result.Entry!.ExchangeTimeout);
            Assert.Equal(3, time.LiveTimerCount);

            time.Advance(L);
            Assert.Equal([(id, HeartbeatKind.Alive)], recorder.Heartbeats);
            time.Advance(L * 2);
            Assert.Equal(ExchangeState.TimedOut, result.Entry.StateMachine.State);
            Assert.Equal([id], recorder.Unresponsive);
        }

        [Fact]
        public void UnknownCorrelationTombstoneIsEvictedAfterTwiceItsTimeout()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);
            Guid id = Guid.NewGuid();

            table.Dispatch(Last(id, 2, Ts("i", 1), timeoutSeconds: 5));

            time.Advance(TimeSpan.FromSeconds(10) - Tick);
            Assert.Equal(1, table.Count);
            time.Advance(Tick);
            Assert.Equal(0, table.Count);
            Assert.Equal(0, time.LiveTimerCount);
        }

        [Fact]
        public void RejectUnknownCorrelationKeepsTombstone()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: true);
            Guid id = Guid.NewGuid();
            AkriMqttException violation = StreamingErrors.UnsupportedVersion(false, id, "9.0", [1]);

            InboundDecision decision = table.RejectUnknownCorrelation(id, StreamStatusCode.VersionNotSupported, 0, violation, timeoutSeconds: 5);

            Assert.Equal(StreamStatusCode.VersionNotSupported, decision.ReplyStatusCode);
            Assert.Same(violation, decision.Error);
            Assert.Equal(InboundAction.Ignore, table.Dispatch(Data(id, 0, Ts("i", 1))).Decision!.Value.Action);
            Assert.Equal(InboundAction.Ignore, table.RejectUnknownCorrelation(id, StreamStatusCode.BadRequest, 0, violation).Action);

            time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public async Task SessionLossFailsActiveExchangesOnly()
        {
            ManualTimeProvider time = new();
            using ExchangeTable table = Table(time, isExecutor: false);
            ExchangeEntry active = table.Add(Guid.NewGuid(), T, L);
            ExchangeEntry completed = table.Add(Guid.NewGuid(), T);
            completed.StateMachine.MarkProducedLast();
            completed.StateMachine.OnLast(0, Ts("e", 1));

            table.FailAllOnSessionLost(id => StreamingErrors.SessionLost(null, id));

            Assert.Equal(ExchangeState.Failed, active.StateMachine.State);
            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => active.StateMachine.Completion);
            Assert.Equal(AkriMqttErrorKind.MqttError, error.Kind);
            Assert.Equal(active.CorrelationId, error.CorrelationId);
            Assert.Equal(ExchangeState.Completed, completed.StateMachine.State);
            Assert.Equal(0, table.ActiveCount);
            Assert.Equal(2, table.Count);
            Assert.Equal(2, time.LiveTimerCount);
        }

        [Fact]
        public async Task DisposeReleasesEveryTimerAndEndsActiveExchanges()
        {
            ManualTimeProvider time = new();
            ExchangeTable table = Table(time, isExecutor: true);
            ExchangeEntry active = table.Add(Guid.NewGuid(), T, L);
            table.Dispatch(Last(Guid.NewGuid(), 4, Ts("i", 1)));
            Assert.Equal(4, time.LiveTimerCount);

            await table.DisposeAsync();

            Assert.Equal(0, time.LiveTimerCount);
            Assert.Equal(0, table.Count);
            Assert.Equal(ExchangeState.Failed, active.StateMachine.State);
            Assert.Equal(DispatchDisposition.Discarded, table.Dispatch(Data(Guid.NewGuid(), 0, Ts("i", 1))).Disposition);
            Assert.Throws<ObjectDisposedException>(() => table.Add(Guid.NewGuid(), T));

            time.Advance(T * 3);
            Assert.Equal(0, time.LiveTimerCount);
            await table.DisposeAsync();
        }

        [Fact]
        public async Task StreamingClockDelayUsesVirtualTime()
        {
            ManualTimeProvider time = new();
            StreamingClock clock = new(time);
            DateTimeOffset start = clock.UtcNow;

            Task delay = clock.DelayAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(4));
            Assert.False(delay.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            await delay.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(start + TimeSpan.FromSeconds(5), clock.UtcNow);

            int ticks = 0;
            int timersBefore = time.LiveTimerCount;
            using (ITimer periodic = clock.CreatePeriodicTimer(L, () => ticks++))
            {
                time.Advance(L * 3);
            }

            Assert.Equal(3, ticks);
            Assert.Equal(timersBefore, time.LiveTimerCount);
        }
    }
}
