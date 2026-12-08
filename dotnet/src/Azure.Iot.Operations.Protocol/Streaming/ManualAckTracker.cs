// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    // The executor's manual acknowledgement: a delivered request entry's MQTT acknowledgement waits until the handler acknowledges the
    // entry or the exchange ends. Its lock is a leaf: acknowledgements are sent after it is released.
    internal sealed class ManualAckTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<(uint Index, HybridLogicalClock Timestamp), List<MqttApplicationMessageReceivedEventArgs>> _held = [];
        private bool _released;

        // Called on the receive callback for an entry delivered to the handler; returns the entry's acknowledgement.
        internal Func<CancellationToken, Task> Hold(uint index, HybridLogicalClock timestamp, MqttApplicationMessageReceivedEventArgs args)
        {
            lock (_lock)
            {
                if (!_released)
                {
                    args.AutoAcknowledge = false;
                    _held[(index, timestamp)] = [args];
                }
            }

            return cancellationToken => AcknowledgeAsync(index, timestamp, cancellationToken);
        }

        // Called on the receive callback for a data message not delivered. A redelivery of an entry still held is acknowledged with it,
        // since the session client abandoned the original's acknowledgement on the disconnect; anything else is acknowledged at once.
        internal void NotDelivered(uint index, HybridLogicalClock timestamp, MqttApplicationMessageReceivedEventArgs args)
        {
            lock (_lock)
            {
                if (_held.TryGetValue((index, timestamp), out List<MqttApplicationMessageReceivedEventArgs>? held))
                {
                    args.AutoAcknowledge = false;
                    held.Add(args);
                }
            }
        }

        // The exchange has ended: everything still held is acknowledged, and nothing is held from now on.
        internal void ReleaseAll()
        {
            List<MqttApplicationMessageReceivedEventArgs> released = [];
            lock (_lock)
            {
                _released = true;
                foreach (List<MqttApplicationMessageReceivedEventArgs> held in _held.Values)
                {
                    released.AddRange(held);
                }

                _held.Clear();
            }

            foreach (MqttApplicationMessageReceivedEventArgs args in released)
            {
                _ = AcknowledgeAsync(args);
            }
        }

        private async Task AcknowledgeAsync(uint index, HybridLogicalClock timestamp, CancellationToken cancellationToken)
        {
            List<MqttApplicationMessageReceivedEventArgs>? held;
            lock (_lock)
            {
                _held.Remove((index, timestamp), out held);
            }

            foreach (MqttApplicationMessageReceivedEventArgs args in held ?? [])
            {
                await args.AcknowledgeAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task AcknowledgeAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            try
            {
                await args.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Acknowledging a request entry at the end of its exchange failed: {ex}");
            }
        }
    }
}
