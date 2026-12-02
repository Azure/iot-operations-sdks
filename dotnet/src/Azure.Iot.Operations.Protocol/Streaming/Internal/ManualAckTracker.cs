// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// Tracks the executor's manual acknowledgement of request stream entries (ADR 25 "Stream entry acknowledgement").
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each received data entry the handler must acknowledge gets a pending slot, keyed by the entry's producer node ID, index, and
    /// HLC timestamp, that holds the transport message(s) carrying it. When the handler acknowledges the entry, every attached message
    /// is acknowledged and the slot is released, so the tracker holds only entries still awaiting the handler.
    /// </para>
    /// <para>
    /// A QoS 1 redelivery of an entry is acknowledged along with its original: at once if the handler already acknowledged it, or
    /// together with the handler's acknowledgement otherwise. When the exchange ends, every remaining message is acknowledged so a
    /// finished exchange never holds up the connection's ordered acknowledgement queue.
    /// </para>
    /// </remarks>
    internal sealed class ManualAckTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<(string NodeId, uint Index, DateTime Timestamp, int Counter), PendingSlot> _pending = new();
        private bool _completed;

        /// <summary>
        /// The number of entries still awaiting the handler's acknowledgement.
        /// </summary>
        public int PendingCount
        {
            get
            {
                lock (_lock)
                {
                    return _pending.Count;
                }
            }
        }

        /// <summary>
        /// Begins tracking a newly received data entry whose acknowledgement is left to the handler.
        /// </summary>
        /// <param name="key">The entry's producer node ID, index, and HLC timestamp.</param>
        /// <param name="args">The received message carrying the entry.</param>
        /// <returns>
        /// A once-only delegate that acknowledges the entry; calling it more than once throws <see cref="InvalidOperationException"/>.
        /// </returns>
        public Func<CancellationToken, Task> TrackIncomingData((string NodeId, uint Index, DateTime Timestamp, int Counter) key, MqttApplicationMessageReceivedEventArgs args)
        {
            ArgumentNullException.ThrowIfNull(args);

            PendingSlot? slot = null;
            lock (_lock)
            {
                if (!_completed)
                {
                    if (_pending.ContainsKey(key))
                    {
                        throw new InvalidOperationException("The stream entry is already tracked; a redelivery must be handled as a duplicate.");
                    }

                    args.AutoAcknowledge = false;
                    slot = new PendingSlot();
                    slot.Attached.Add(args);
                    _pending[key] = slot;
                }
                else
                {
                    // The exchange already ended, so the message is acknowledged like any other message for a terminal exchange.
                    args.AutoAcknowledge = true;
                }
            }

            int called = 0;
            return ct =>
            {
                if (Interlocked.Exchange(ref called, 1) != 0)
                {
                    throw new InvalidOperationException("The stream entry is already acknowledged.");
                }

                return slot == null ? Task.CompletedTask : AcknowledgeSlotAsync(key, slot, ct);
            };
        }

        /// <summary>
        /// Handles a QoS 1 redelivery of an entry already received.
        /// </summary>
        /// <param name="key">The entry's producer node ID, index, and HLC timestamp.</param>
        /// <param name="args">The redelivered message.</param>
        /// <remarks>
        /// If the handler still holds the entry unacknowledged, the redelivery's acknowledgement waits for the handler's; otherwise
        /// (already acknowledged, never tracked, or the exchange ended) <paramref name="args"/> is left to be acknowledged at once.
        /// </remarks>
        public void HandleDuplicateRedelivery((string NodeId, uint Index, DateTime Timestamp, int Counter) key, MqttApplicationMessageReceivedEventArgs args)
        {
            ArgumentNullException.ThrowIfNull(args);

            lock (_lock)
            {
                if (!_completed && _pending.TryGetValue(key, out PendingSlot? slot))
                {
                    args.AutoAcknowledge = false;
                    slot.Attached.Add(args);
                }
                else
                {
                    args.AutoAcknowledge = true;
                }
            }
        }

        /// <summary>
        /// Acknowledges every message the handler has not, because the exchange has ended for any reason.
        /// </summary>
        /// <param name="ct">Cancellation token.</param>
        public Task AcknowledgeAllRemainingAsync(CancellationToken ct = default)
        {
            List<MqttApplicationMessageReceivedEventArgs> remaining = [];
            lock (_lock)
            {
                _completed = true;
                foreach (PendingSlot slot in _pending.Values)
                {
                    remaining.AddRange(slot.Attached);
                    slot.Attached.Clear();
                }

                _pending.Clear();
            }

            return AcknowledgeAllAsync(remaining, ct);
        }

        private Task AcknowledgeSlotAsync((string NodeId, uint Index, DateTime Timestamp, int Counter) key, PendingSlot slot, CancellationToken ct)
        {
            List<MqttApplicationMessageReceivedEventArgs> attached;
            lock (_lock)
            {
                if (_pending.TryGetValue(key, out PendingSlot? current) && ReferenceEquals(current, slot))
                {
                    _pending.Remove(key);
                }

                attached = [.. slot.Attached];
                slot.Attached.Clear();
            }

            return AcknowledgeAllAsync(attached, ct);
        }

        private static async Task AcknowledgeAllAsync(List<MqttApplicationMessageReceivedEventArgs> messages, CancellationToken ct)
        {
            ExceptionDispatchInfo? firstFailure = null;
            foreach (MqttApplicationMessageReceivedEventArgs message in messages)
            {
                try
                {
                    await message.AcknowledgeAsync(ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // Already acknowledged, for example when the exchange ended concurrently with the handler's acknowledgement.
                }
                catch (Exception ex)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }

            firstFailure?.Throw();
        }

        private sealed class PendingSlot
        {
            public List<MqttApplicationMessageReceivedEventArgs> Attached { get; } = [];
        }
    }
}
