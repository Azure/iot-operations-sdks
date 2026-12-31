// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading.Channels;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // An MQTT broker in memory. It delivers messages in order, one at a time per client, sends a message for a shared subscription to
    // one member of its group, and answers `no matching subscribers` when nobody is subscribed.
    internal sealed class InMemoryMqttBroker
    {
        private readonly object _lock = new();
        private readonly List<InMemoryMqttClient> _clients = [];
        private readonly List<Exception> _handlerErrors = [];
        private int _undelivered;

        // Selects messages the broker accepts but never delivers.
        internal Func<MqttApplicationMessage, bool>? ShouldDropPublish { get; set; }

        // Selects messages the broker rejects, and with which code.
        internal Func<MqttApplicationMessage, MqttClientPublishReasonCode?>? PublishReasonOverride { get; set; }

        internal Task<InMemoryMqttClient> ConnectClientAsync(string clientId)
        {
            InMemoryMqttClient client = new(this, clientId);
            lock (_lock)
            {
                _clients.Add(client);
            }

            return Task.FromResult(client);
        }

        // Waits until every message is delivered and handled, and fails if a handler threw.
        internal async Task WaitForIdleAsync()
        {
            DateTime deadline = DateTime.UtcNow + StreamingKit.Wait;

            // Checked twice, because a handled message may cause another one a moment later.
            for (int idle = 0; idle < 2; idle = Volatile.Read(ref _undelivered) == 0 ? idle + 1 : 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The broker did not become idle in time.");
                await Task.Delay(1);
            }

            lock (_lock)
            {
                Assert.Empty(_handlerErrors);
            }
        }

        internal MqttClientPublishReasonCode Publish(MqttApplicationMessage message)
        {
            lock (_lock)
            {
                if (PublishReasonOverride?.Invoke(message) is MqttClientPublishReasonCode rejected)
                {
                    return rejected;
                }

                List<InMemoryMqttClient> receivers = [];
                HashSet<string> groups = [];
                foreach (InMemoryMqttClient client in _clients)
                {
                    foreach (string filter in client.Subscriptions)
                    {
                        // $share/{group}/{filter}
                        string[] shared = filter.StartsWith("$share/", StringComparison.Ordinal) ? filter.Split('/', 3) : [];
                        if (MqttTopicProcessor.DoesTopicMatchFilter(message.Topic, shared.Length == 0 ? filter : shared[2])
                            && (shared.Length == 0 || groups.Add(filter)))
                        {
                            receivers.Add(client);
                            break;
                        }
                    }
                }

                if (receivers.Count == 0)
                {
                    return MqttClientPublishReasonCode.NoMatchingSubscribers;
                }

                if (ShouldDropPublish?.Invoke(message) != true)
                {
                    foreach (InMemoryMqttClient receiver in receivers)
                    {
                        Interlocked.Increment(ref _undelivered);
                        receiver.Inbox.TryWrite(message);
                    }
                }

                return MqttClientPublishReasonCode.Success;
            }
        }

        internal void ChangeSubscriptions(Action change)
        {
            lock (_lock)
            {
                change();
            }
        }

        internal void Handled(Exception? error)
        {
            if (error != null)
            {
                lock (_lock)
                {
                    _handlerErrors.Add(error);
                }
            }

            Interlocked.Decrement(ref _undelivered);
        }
    }

    internal sealed class InMemoryMqttClient : IMqttPubSubClient, IMqttSessionMonitor
    {
        private readonly InMemoryMqttBroker _broker;
        private readonly Channel<MqttApplicationMessage> _inbox = Channel.CreateUnbounded<MqttApplicationMessage>();

        internal InMemoryMqttClient(InMemoryMqttBroker broker, string clientId)
        {
            _broker = broker;
            ClientId = clientId;
            _ = Task.Run(DeliverAsync);
        }

        public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;

        public event Func<MqttClientDisconnectedEventArgs, Task>? SessionLostAsync;

        public string? ClientId { get; }

        public MqttProtocolVersion ProtocolVersion => MqttProtocolVersion.V500;

        // Runs after the broker took a message and before its PUBACK, so that a test can hold the PUBACK back.
        internal Func<MqttApplicationMessage, CancellationToken, Task>? BeforePuback { get; set; }

        // Every SUBACK waits for this task.
        internal Task SubscribeGate { get; set; } = Task.CompletedTask;

        internal HashSet<string> Subscriptions { get; } = [];

        internal ChannelWriter<MqttApplicationMessage> Inbox => _inbox.Writer;

        // The client loses its MQTT session, and with it its subscriptions. It can be used again at once, as after a reconnect.
        internal async Task LoseSessionAsync()
        {
            _broker.ChangeSubscriptions(Subscriptions.Clear);
            if (SessionLostAsync != null)
            {
                await SessionLostAsync.Invoke(new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.UnspecifiedError, "session lost", [], null));
            }
        }

        public async Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MqttClientPublishReasonCode reason = _broker.Publish(applicationMessage);
            if (BeforePuback != null)
            {
                await BeforePuback(applicationMessage, cancellationToken).ConfigureAwait(false);
            }

            return new MqttClientPublishResult(0, reason, string.Empty, []);
        }

        public async Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            _broker.ChangeSubscriptions(() => Subscriptions.UnionWith(options.TopicFilters.Select(f => f.Topic)));
            await SubscribeGate.WaitAsync(cancellationToken);
            return new MqttClientSubscribeResult(0, [.. options.TopicFilters.Select(f => new MqttClientSubscribeResultItem(f, MqttClientSubscribeReasonCode.GrantedQoS1))], string.Empty, []);
        }

        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default)
        {
            _broker.ChangeSubscriptions(() => Subscriptions.ExceptWith(options.TopicFilters));
            return Task.FromResult(new MqttClientUnsubscribeResult(0, [.. options.TopicFilters.Select(f => new MqttClientUnsubscribeResultItem(f, MqttClientUnsubscribeReasonCode.Success))], string.Empty, []));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(bool disposing) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        private async Task DeliverAsync()
        {
            await foreach (MqttApplicationMessage message in _inbox.Reader.ReadAllAsync())
            {
                Exception? error = null;
                try
                {
                    if (ApplicationMessageReceivedAsync != null)
                    {
                        await ApplicationMessageReceivedAsync.Invoke(new MqttApplicationMessageReceivedEventArgs(ClientId!, message, 0, (_, _) => Task.CompletedTask));
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                _broker.Handled(error);
            }
        }
    }
}
