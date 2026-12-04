// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// One exchange in an <see cref="ExchangeTable"/>: its state machine (the tombstone, once terminal) and its timers.
    /// </summary>
    internal sealed class ExchangeEntry : IDisposable
    {
        internal ExchangeEntry(ExchangeStateMachine stateMachine, ExchangeTimers timers, TimeSpan exchangeTimeout)
        {
            StateMachine = stateMachine;
            Timers = timers;
            ExchangeTimeout = exchangeTimeout;
        }

        public Guid CorrelationId => StateMachine.CorrelationId;

        public ExchangeStateMachine StateMachine { get; }

        public ExchangeTimers Timers { get; }

        public TimeSpan ExchangeTimeout { get; }

        /// <summary>How long the tombstone is kept once the exchange is terminal: twice the exchange timeout.</summary>
        public TimeSpan TombstoneRetention => StreamingClock.Scale(ExchangeTimeout, 2);

        public void Dispose() => Timers.Dispose();
    }

    /// <summary>
    /// How <see cref="ExchangeTable.Dispatch"/> handled a received message.
    /// </summary>
    internal enum DispatchDisposition
    {
        /// <summary>No exchange or tombstone holds the correlation, and the message cannot begin one: acknowledge and discard it.</summary>
        Discarded,

        /// <summary>The message belongs to a known exchange or tombstone; <see cref="DispatchResult.Decision"/> says what to do.</summary>
        Existing,

        /// <summary>The message began a new executor exchange; invoke the handler.</summary>
        BeganExchange,

        /// <summary>
        /// The message has an unknown correlation and was rejected, or answered, without invoking the handler; a tombstone now holds the
        /// correlation and <see cref="DispatchResult.Decision"/> carries the status to send.
        /// </summary>
        RejectedUnknownCorrelation,
    }

    /// <summary>
    /// The result of <see cref="ExchangeTable.Dispatch"/>.
    /// </summary>
    internal readonly record struct DispatchResult(DispatchDisposition Disposition, ExchangeEntry? Entry = null, InboundDecision? Decision = null);

    /// <summary>
    /// The callbacks an <see cref="ExchangeTable"/> invokes from its exchanges' timers.
    /// </summary>
    /// <param name="HeartbeatDue">This side has sent nothing for the liveness interval: send the given heartbeat.</param>
    /// <param name="UnresponsiveDue">An active exchange's liveness timer fired: send a best-effort <c>Unresponsive</c> (<c>408</c>).</param>
    /// <param name="Terminated">An exchange became terminal, for any reason; its tombstone is retained from now on.</param>
    internal sealed record ExchangeTableCallbacks(
        Action<ExchangeEntry, HeartbeatKind>? HeartbeatDue = null,
        Action<ExchangeEntry>? UnresponsiveDue = null,
        Action<ExchangeEntry>? Terminated = null);

    /// <summary>
    /// The exchanges, active and terminal, of one streaming invoker or executor, keyed by correlation ID (ADR 25 "Exchange lifetime").
    /// </summary>
    /// <remarks>
    /// <para>
    /// A terminal exchange is kept as a tombstone, with its de-duplication watermarks and cancellation state, for twice its exchange
    /// timeout, so late or duplicate messages remain routable and never begin a new exchange; it is then evicted and its timers released.
    /// </para>
    /// <para>
    /// On the executor, a message for an unknown correlation is handled by its kind before any handler runs: a data entry begins an
    /// exchange (or, as a takeover under strict completeness, is rejected with <c>412</c>); <c>c:0:last</c> is a protocol violation
    /// (<c>400</c>); <c>c:N:last</c> is rejected with <c>412</c> (TLA+ Fix 2); <c>Canceled</c> is answered and leaves a
    /// <see cref="ExchangeState.CanceledByPeer"/> tombstone; anything else is discarded. The invoker discards every unknown correlation.
    /// </para>
    /// </remarks>
    internal sealed class ExchangeTable : IDisposable, IAsyncDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<Guid, ExchangeEntry> _entries = [];
        private readonly StreamingClock _clock;
        private readonly ExchangeTableCallbacks _callbacks;
        private bool _disposed;

        /// <param name="isExecutor">True for an executor's table, false for an invoker's.</param>
        /// <param name="requireCompleteStream">True to apply strict completeness to every exchange's consumed stream.</param>
        /// <param name="commandName">The command name, for error reporting.</param>
        /// <param name="defaultExchangeTimeout">The exchange timeout used when a message does not carry one.</param>
        /// <param name="clock">The clock and timer source; <see cref="StreamingClock.System"/> if null.</param>
        /// <param name="callbacks">The callbacks invoked from the exchanges' timers.</param>
        public ExchangeTable(
            bool isExecutor,
            bool requireCompleteStream,
            string commandName,
            TimeSpan defaultExchangeTimeout,
            StreamingClock? clock = null,
            ExchangeTableCallbacks? callbacks = null)
        {
            ArgumentNullException.ThrowIfNull(commandName);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(defaultExchangeTimeout, TimeSpan.Zero);

            IsExecutor = isExecutor;
            RequireCompleteStream = requireCompleteStream;
            CommandName = commandName;
            DefaultExchangeTimeout = defaultExchangeTimeout;
            _clock = clock ?? StreamingClock.System;
            _callbacks = callbacks ?? new ExchangeTableCallbacks();
        }

        public bool IsExecutor { get; }

        public bool RequireCompleteStream { get; }

        public string CommandName { get; }

        public TimeSpan DefaultExchangeTimeout { get; }

        /// <summary>The number of exchanges held, tombstones included.</summary>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _entries.Count;
                }
            }
        }

        /// <summary>The number of exchanges that are not yet terminal.</summary>
        public int ActiveCount
        {
            get
            {
                lock (_lock)
                {
                    int count = 0;
                    foreach (ExchangeEntry entry in _entries.Values)
                    {
                        if (!entry.StateMachine.IsTerminal)
                        {
                            count++;
                        }
                    }

                    return count;
                }
            }
        }

        /// <summary>The number of timers allocated across every exchange held.</summary>
        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    int count = 0;
                    foreach (ExchangeEntry entry in _entries.Values)
                    {
                        count += entry.Timers.ActiveTimerCount;
                    }

                    return count;
                }
            }
        }

        public bool TryGet(Guid correlationId, out ExchangeEntry? entry)
        {
            lock (_lock)
            {
                return _entries.TryGetValue(correlationId, out entry);
            }
        }

        /// <summary>
        /// Adds a new active exchange and starts its exchange timeout and, if enabled, liveness.
        /// </summary>
        /// <exception cref="InvalidOperationException">The correlation is already held.</exception>
        public ExchangeEntry Add(Guid correlationId, TimeSpan exchangeTimeout, TimeSpan? livenessInterval = null)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(exchangeTimeout, TimeSpan.Zero);
            if (livenessInterval is { } interval)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero, nameof(livenessInterval));
            }

            ExchangeEntry entry;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_entries.ContainsKey(correlationId))
                {
                    throw new InvalidOperationException($"An exchange with correlation ID {correlationId} already exists.");
                }

                entry = CreateEntry_NoLock(correlationId, exchangeTimeout, livenessInterval);
                StartActivityTimers(entry, livenessInterval);
            }

            entry.StateMachine.RegisterTerminatedCallback(_ => OnTerminated(entry));
            return entry;
        }

        /// <summary>
        /// Routes a received, wire-valid message to its exchange, restarting the exchange's liveness timer, or handles it as an unknown
        /// correlation.
        /// </summary>
        public DispatchResult Dispatch(StreamIncomingPacket packet)
        {
            ArgumentNullException.ThrowIfNull(packet);

            ExchangeEntry? existing;
            DispatchResult unknown;
            lock (_lock)
            {
                if (_disposed)
                {
                    return new DispatchResult(DispatchDisposition.Discarded);
                }

                unknown = _entries.TryGetValue(packet.CorrelationId, out existing) ? default : HandleUnknownCorrelation_NoLock(packet);
            }

            if (existing == null)
            {
                // A rejected correlation is already terminal, so this schedules its tombstone's eviction at once.
                ExchangeEntry? created = unknown.Entry;
                created?.StateMachine.RegisterTerminatedCallback(_ => OnTerminated(created));
                return unknown;
            }

            existing.Timers.NotifyPeerMessageReceived();
            return new DispatchResult(DispatchDisposition.Existing, existing, existing.StateMachine.OnPacket(packet));
        }

        /// <summary>
        /// Keeps a tombstone for an unknown correlation the executor rejected before invoking any handler, for example for a protocol
        /// violation on the message that would have begun the exchange.
        /// </summary>
        /// <returns>The status to send, or <see cref="InboundAction.Ignore"/> if the correlation is already held.</returns>
        public InboundDecision RejectUnknownCorrelation(Guid correlationId, uint statusCode, uint referenceIndex, Exception error, uint? timeoutSeconds = null)
        {
            ArgumentNullException.ThrowIfNull(error);

            ExchangeEntry entry;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_entries.TryGetValue(correlationId, out ExchangeEntry? existing))
                {
                    return new InboundDecision(InboundAction.Ignore, existing.StateMachine.State);
                }

                entry = CreateEntry_NoLock(correlationId, TimeoutFrom(timeoutSeconds), null);
            }

            entry.StateMachine.RegisterTerminatedCallback(_ => OnTerminated(entry));
            return entry.StateMachine.RejectBeforeHandler(statusCode, referenceIndex, error);
        }

        /// <summary>
        /// Removes an exchange and releases its timers without keeping a tombstone, for an exchange that was never established
        /// (for example when the invoker's first request could not be sent).
        /// </summary>
        /// <returns>True if the exchange was held and is now removed.</returns>
        public bool TryRemove(Guid correlationId)
        {
            ExchangeEntry? entry;
            lock (_lock)
            {
                if (!_entries.Remove(correlationId, out entry))
                {
                    return false;
                }
            }

            entry.Dispose();
            return true;
        }

        /// <summary>
        /// Ends every exchange that is not yet terminal because the MQTT session was lost; nothing is sent to the peer.
        /// </summary>
        public void FailAllOnSessionLost(Exception sessionLostError)
        {
            ArgumentNullException.ThrowIfNull(sessionLostError);

            FailAllOnSessionLost(_ => sessionLostError);
        }

        /// <summary>
        /// Ends every exchange that is not yet terminal because the MQTT session was lost, with a per-exchange error.
        /// </summary>
        public void FailAllOnSessionLost(Func<Guid, Exception> sessionLostErrorFactory)
        {
            ArgumentNullException.ThrowIfNull(sessionLostErrorFactory);

            foreach (ExchangeEntry entry in Snapshot())
            {
                if (!entry.StateMachine.IsTerminal)
                {
                    entry.StateMachine.OnSessionLost(sessionLostErrorFactory(entry.CorrelationId));
                }
            }
        }

        public void Dispose()
        {
            List<ExchangeEntry> entries;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                entries = [.. _entries.Values];
                _entries.Clear();
            }

            foreach (ExchangeEntry entry in entries)
            {
                // Release the timers first so ending the exchange schedules nothing.
                entry.Dispose();
                entry.StateMachine.TryFail(StreamingErrors.LocalStreamFailure(new ObjectDisposedException(nameof(ExchangeTable)), entry.CorrelationId, CommandName));
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private List<ExchangeEntry> Snapshot()
        {
            lock (_lock)
            {
                return [.. _entries.Values];
            }
        }

        private DispatchResult HandleUnknownCorrelation_NoLock(StreamIncomingPacket packet)
        {
            // The invoker never takes over an exchange, and an executor never begins one from an alive or a status other than Canceled.
            if (!IsExecutor)
            {
                return new DispatchResult(DispatchDisposition.Discarded);
            }

            bool isLast = packet.Header.Kind == StreamPacketKind.Control && packet.Header.ControlWord == StreamControlWord.Last;
            bool isCanceled = packet.Header.Kind == StreamPacketKind.Status && packet.StatusCode == StreamStatusCode.Canceled;
            if (packet.Header.Kind != StreamPacketKind.Data && !isLast && !isCanceled)
            {
                return new DispatchResult(DispatchDisposition.Discarded);
            }

            TimeSpan exchangeTimeout = TimeoutFrom(packet.Header.TimeoutSeconds);
            TimeSpan? livenessInterval = packet.Header.LivenessIntervalSeconds is uint seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
            ExchangeEntry entry = CreateEntry_NoLock(packet.CorrelationId, exchangeTimeout, livenessInterval);

            InboundDecision decision;
            if (isLast && packet.Header.Index > 0)
            {
                // TLA+ Fix 2: every request entry went to an earlier executor, so none remains for this one; a last never begins an
                // exchange, and the tombstone keeps repeated last heartbeats from triggering this again.
                decision = entry.StateMachine.RejectBeforeHandler(
                    StreamStatusCode.Incomplete,
                    packet.Header.Index,
                    StreamingErrors.IncompleteSent(0, packet.Header.Index, producerChanged: false, packet.CorrelationId, CommandName));
            }
            else
            {
                // A Canceled is answered (CanceledByPeer tombstone), c:0:last is a protocol violation, and a data entry begins the
                // exchange unless it is a takeover under strict completeness (412).
                decision = entry.StateMachine.OnPacket(packet);
            }

            bool began = packet.Header.Kind == StreamPacketKind.Data && !entry.StateMachine.IsTerminal;
            if (began)
            {
                StartActivityTimers(entry, livenessInterval);
            }

            return new DispatchResult(began ? DispatchDisposition.BeganExchange : DispatchDisposition.RejectedUnknownCorrelation, entry, decision);
        }

        private ExchangeEntry CreateEntry_NoLock(Guid correlationId, TimeSpan exchangeTimeout, TimeSpan? livenessInterval)
        {
            ExchangeEntry entry = new(
                new ExchangeStateMachine(IsExecutor, RequireCompleteStream, correlationId, CommandName, livenessInterval),
                new ExchangeTimers(_clock),
                exchangeTimeout);
            _entries.Add(correlationId, entry);
            return entry;
        }

        private void StartActivityTimers(ExchangeEntry entry, TimeSpan? livenessInterval)
        {
            ExchangeStateMachine stateMachine = entry.StateMachine;
            TimeSpan exchangeTimeout = entry.ExchangeTimeout;
            entry.Timers.StartExchangeTimeout(exchangeTimeout, () => stateMachine.OnExchangeTimeout(exchangeTimeout));

            if (livenessInterval is { } interval)
            {
                entry.Timers.StartLiveness(
                    interval,
                    onSilence: () =>
                    {
                        if (stateMachine.OnLivenessTimeout(interval) == LivenessTimeoutOutcome.TimedOutSendUnresponsive)
                        {
                            _callbacks.UnresponsiveDue?.Invoke(entry);
                        }
                    },
                    onHeartbeatDue: () =>
                    {
                        HeartbeatKind kind = stateMachine.GetHeartbeatKind();
                        if (kind != HeartbeatKind.None)
                        {
                            _callbacks.HeartbeatDue?.Invoke(entry, kind);
                        }
                    });
            }
        }

        private void OnTerminated(ExchangeEntry entry)
        {
            lock (_lock)
            {
                if (_disposed || !_entries.TryGetValue(entry.CorrelationId, out ExchangeEntry? current) || !ReferenceEquals(current, entry))
                {
                    return;
                }

                entry.Timers.StartTombstoneEviction(entry.TombstoneRetention, () => Evict(entry));
            }

            _callbacks.Terminated?.Invoke(entry);
        }

        private void Evict(ExchangeEntry entry)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(entry.CorrelationId, out ExchangeEntry? current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(entry.CorrelationId);
                }
            }

            entry.Dispose();
        }

        private TimeSpan TimeoutFrom(uint? timeoutSeconds) =>
            timeoutSeconds is uint seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds) : DefaultExchangeTimeout;
    }
}
