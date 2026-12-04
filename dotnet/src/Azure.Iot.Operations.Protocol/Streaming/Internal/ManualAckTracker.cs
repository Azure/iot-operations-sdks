// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// Tracks the executor's manual acknowledgement of request stream entries (ADR 25 "Stream entry acknowledgement"). Each entry
    /// awaiting the handler holds the transport messages carrying it: the original and any QoS 1 redeliveries. A redelivery of an
    /// entry the handler already acknowledged, and anything arriving after the exchange ended, is acknowledged at once. When the
    /// exchange ends, every remaining message is acknowledged so it never holds up the connection's ordered acknowledgements.
    /// </summary>
    internal sealed class ManualAckTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<(uint Index, HybridLogicalClock Timestamp), List<MqttApplicationMessageReceivedEventArgs>> _pending = [];
        private bool _completed;

        /// <summary>
        /// Begins tracking a newly received data entry whose acknowledgement is left to the handler.
        /// </summary>
        /// <returns>The entry's once-only acknowledgement; a second call throws <see cref="InvalidOperationException"/>.</returns>
        public Func<CancellationToken, Task> TrackIncomingData((uint Index, HybridLogicalClock Timestamp) key, MqttApplicationMessageReceivedEventArgs args)
        {
            bool tracked;
            lock (_lock)
            {
                tracked = !_completed;
                if (tracked)
                {
                    args.AutoAcknowledge = false;
                    _pending.Add(key, [args]);
                }
            }

            int acknowledged = 0;
            return ct =>
            {
                if (Interlocked.Exchange(ref acknowledged, 1) != 0)
                {
                    throw new InvalidOperationException("The stream entry is already acknowledged.");
                }

                return tracked ? AcknowledgeAsync(key, ct) : Task.CompletedTask;
            };
        }

        /// <summary>
        /// Handles a QoS 1 redelivery of an entry already received: it is acknowledged with the handler's acknowledgement if the
        /// entry is still pending, and at once otherwise.
        /// </summary>
        public void HandleDuplicateRedelivery((uint Index, HybridLogicalClock Timestamp) key, MqttApplicationMessageReceivedEventArgs args)
        {
            lock (_lock)
            {
                if (!_completed && _pending.TryGetValue(key, out List<MqttApplicationMessageReceivedEventArgs>? messages))
                {
                    args.AutoAcknowledge = false;
                    messages.Add(args);
                }
                else
                {
                    args.AutoAcknowledge = true;
                }
            }
        }

        /// <summary>
        /// Acknowledges every message the handler has not, because the exchange has ended.
        /// </summary>
        public Task AcknowledgeAllRemainingAsync(CancellationToken ct = default)
        {
            List<MqttApplicationMessageReceivedEventArgs> remaining;
            lock (_lock)
            {
                _completed = true;
                remaining = _pending.Values.SelectMany(messages => messages).ToList();
                _pending.Clear();
            }

            return AcknowledgeAllAsync(remaining, ct);
        }

        private Task AcknowledgeAsync((uint Index, HybridLogicalClock Timestamp) key, CancellationToken ct)
        {
            List<MqttApplicationMessageReceivedEventArgs>? messages;
            lock (_lock)
            {
                _pending.Remove(key, out messages);
            }

            return messages == null ? Task.CompletedTask : AcknowledgeAllAsync(messages, ct);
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
    }
}