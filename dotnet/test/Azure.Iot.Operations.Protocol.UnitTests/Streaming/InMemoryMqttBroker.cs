// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Azure.Iot.Operations.Protocol.Connection;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    /// <summary>
    /// A thread-safe in-memory MQTT v5 broker for multi-client streaming tests that need no external broker.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Supports normal and wildcard subscriptions, shared subscriptions (<c>$share/{group}/{filter}</c>) routed by a stable hash of
    /// the <c>$partition</c> user property over the group's current members (round-robin without <c>$partition</c>),
    /// <c>NoMatchingSubscribers</c>, and per-client ordered QoS 1 delivery bounded by a Receive Maximum window whose PUBACKs reach
    /// the broker only in arrival order.
    /// </para>
    /// <para>
    /// Faults: <see cref="InMemoryMqttClient.DisconnectAndReconnectPersistentAsync"/> (redelivery with DUP),
    /// <see cref="InMemoryMqttClient.CrashAndExpireSessionAsync"/> (session end, optional shared-subscription reclaim),
    /// <see cref="ShouldDropPublish"/> (message expiry or queue drop), and <see cref="PublishReasonOverride"/> (PUBACK failure codes).
    /// Hooks run under the broker's lock and must not call back into the broker.
    /// </para>
    /// <para>
    /// Sessions follow MQTT 5: Clean Start only discards an existing session at connect time, and a normal disconnect keeps the
    /// session (subscriptions, shared-group membership, and messages queued while disconnected) when the session expiry interval
    /// is non-zero. Sessions never expire by time.
    /// </para>
    /// </remarks>
    public sealed class InMemoryMqttBroker
    {
        public const string PartitionUserProperty = "$partition";
        public const ushort DefaultReceiveMaximum = 16;
        public const uint DefaultSessionExpiryInterval = 3600;

        private const string SharedPrefix = "$share/";

        private readonly Dictionary<string, InMemoryMqttClient> _clients = new(StringComparer.Ordinal);
        private readonly Dictionary<(string ShareName, string TopicFilter), SharedGroup> _sharedGroups = new();
        private int _publishPacketId;

        internal object SyncRoot { get; } = new();

        /// <summary>
        /// When set and returning true for a publish that has matching subscribers, the broker accepts the message (PUBACK success)
        /// but never delivers it, as if it expired or was dropped from a subscriber queue.
        /// </summary>
        public Func<MqttApplicationMessage, bool>? ShouldDropPublish { get; set; }

        /// <summary>
        /// When set and returning a reason code other than <see cref="MqttClientPublishReasonCode.Success"/>, the broker answers the
        /// publish with that code and discards the message.
        /// </summary>
        public Func<MqttApplicationMessage, MqttClientPublishReasonCode?>? PublishReasonOverride { get; set; }

        /// <summary>
        /// Creates a disconnected client attached to this broker.
        /// </summary>
        public InMemoryMqttClient CreateClient(string clientId, ushort receiveMaximum = DefaultReceiveMaximum)
        {
            ArgumentException.ThrowIfNullOrEmpty(clientId);

            lock (SyncRoot)
            {
                if (_clients.ContainsKey(clientId))
                {
                    throw new InvalidOperationException($"A client with id '{clientId}' already exists on this broker.");
                }

                InMemoryMqttClient client = new(this, clientId, receiveMaximum);
                _clients[clientId] = client;
                return client;
            }
        }

        /// <summary>
        /// Creates a client and connects it, by default with a session that persists across disconnects
        /// (<paramref name="sessionExpiryInterval"/> &gt; 0).
        /// </summary>
        public async Task<InMemoryMqttClient> ConnectClientAsync(
            string clientId,
            ushort receiveMaximum = DefaultReceiveMaximum,
            bool cleanStart = false,
            uint sessionExpiryInterval = DefaultSessionExpiryInterval)
        {
            InMemoryMqttClient client = CreateClient(clientId, receiveMaximum);
            await client.ConnectAsync(new MqttClientOptions(new MqttClientTcpOptions("localhost", 1883))
            {
                ClientId = clientId,
                CleanSession = cleanStart,
                SessionExpiryInterval = sessionExpiryInterval,
            });
            return client;
        }

        /// <summary>
        /// The client ids currently in a shared subscription group, in the order used for partition routing.
        /// </summary>
        public IReadOnlyList<string> GetSharedGroupMembers(string shareName, string topicFilter)
        {
            lock (SyncRoot)
            {
                return _sharedGroups.TryGetValue((shareName, topicFilter), out SharedGroup? group)
                    ? group.Members.Select(m => m.ClientId!).ToList()
                    : [];
            }
        }

        /// <summary>
        /// The member index a <c>$partition</c> value maps to: a stable 32-bit FNV-1a hash of its UTF-8 bytes modulo the member count.
        /// </summary>
        public static int ComputePartitionIndex(string partition, int memberCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memberCount);

            uint hash = 2166136261;
            foreach (byte b in Encoding.UTF8.GetBytes(partition))
            {
                hash ^= b;
                hash *= 16777619;
            }

            return (int)(hash % (uint)memberCount);
        }

        /// <summary>
        /// Waits until no client has a message it can deliver and no handler is running.
        /// </summary>
        public async Task WaitForIdleAsync(TimeSpan? timeout = null)
        {
            DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            int consecutiveIdle = 0;
            while (consecutiveIdle < 2)
            {
                bool idle;
                lock (SyncRoot)
                {
                    idle = _clients.Values.All(c => c.IsIdleLocked());
                }

                consecutiveIdle = idle ? consecutiveIdle + 1 : 0;
                if (consecutiveIdle < 2)
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException("The in-memory broker did not become idle in time.");
                    }

                    await Task.Delay(1);
                }
            }
        }

        internal MqttClientPublishResult RouteLocked(MqttApplicationMessage message)
        {
            ushort packetId = NextPublishPacketIdLocked();

            MqttClientPublishReasonCode? overrideCode = PublishReasonOverride?.Invoke(message);
            if (overrideCode is { } code && code != MqttClientPublishReasonCode.Success)
            {
                return new MqttClientPublishResult(packetId, code, string.Empty, []);
            }

            List<(InMemoryMqttClient Target, MqttQualityOfServiceLevel Qos, (string, string)? SharedKey)> targets = [];
            foreach (InMemoryMqttClient client in _clients.Values)
            {
                if (client.TryMatchNormalSubscriptionLocked(message.Topic, out MqttQualityOfServiceLevel qos))
                {
                    targets.Add((client, qos, null));
                }
            }

            foreach (KeyValuePair<(string ShareName, string TopicFilter), SharedGroup> group in _sharedGroups)
            {
                if (group.Value.Members.Count > 0 && MqttTopicProcessor.DoesTopicMatchFilter(message.Topic, group.Key.TopicFilter))
                {
                    InMemoryMqttClient member = SelectMemberLocked(group.Value, message);
                    targets.Add((member, member.GetSharedQosLocked(group.Key), group.Key));
                }
            }

            if (targets.Count == 0)
            {
                return new MqttClientPublishResult(packetId, MqttClientPublishReasonCode.NoMatchingSubscribers, string.Empty, []);
            }

            if (ShouldDropPublish?.Invoke(message) != true)
            {
                foreach ((InMemoryMqttClient target, MqttQualityOfServiceLevel qos, (string, string)? sharedKey) in targets)
                {
                    MqttQualityOfServiceLevel deliveredQos = (MqttQualityOfServiceLevel)Math.Min(Math.Min((int)message.QualityOfServiceLevel, (int)qos), 1);
                    target.EnqueueLocked(Clone(message, deliveredQos), sharedKey, atFront: false);
                }
            }

            return new MqttClientPublishResult(packetId, MqttClientPublishReasonCode.Success, string.Empty, []);
        }

        internal MqttClientSubscribeReasonCode SubscribeLocked(InMemoryMqttClient client, MqttTopicFilter filter)
        {
            MqttClientSubscribeReasonCode granted = filter.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce
                ? MqttClientSubscribeReasonCode.GrantedQoS0
                : MqttClientSubscribeReasonCode.GrantedQoS1;

            if (filter.Topic.StartsWith(SharedPrefix, StringComparison.Ordinal))
            {
                if (!TryParseShared(filter.Topic, out (string, string) key))
                {
                    return MqttClientSubscribeReasonCode.TopicFilterInvalid;
                }

                if (!_sharedGroups.TryGetValue(key, out SharedGroup? group))
                {
                    group = new SharedGroup();
                    _sharedGroups[key] = group;
                }

                if (!group.Members.Contains(client))
                {
                    group.Members.Add(client);
                }

                client.SetSharedSubscriptionLocked(key, filter.QualityOfServiceLevel);
                return granted;
            }

            client.SetNormalSubscriptionLocked(filter.Topic, filter.QualityOfServiceLevel);
            return granted;
        }

        internal MqttClientUnsubscribeReasonCode UnsubscribeLocked(InMemoryMqttClient client, string topicFilter)
        {
            if (topicFilter.StartsWith(SharedPrefix, StringComparison.Ordinal))
            {
                return TryParseShared(topicFilter, out (string, string) key) && RemoveSharedMemberLocked(client, key)
                    ? MqttClientUnsubscribeReasonCode.Success
                    : MqttClientUnsubscribeReasonCode.NoSubscriptionExisted;
            }

            return client.RemoveNormalSubscriptionLocked(topicFilter)
                ? MqttClientUnsubscribeReasonCode.Success
                : MqttClientUnsubscribeReasonCode.NoSubscriptionExisted;
        }

        internal bool RemoveSharedMemberLocked(InMemoryMqttClient client, (string ShareName, string TopicFilter) key)
        {
            client.RemoveSharedSubscriptionLocked(key);
            return _sharedGroups.TryGetValue(key, out SharedGroup? group) && group.Members.Remove(client);
        }

        // Re-routes a message a crashed member held to a remaining member of the same shared group.
        internal void ReclaimToSharedGroupLocked(MqttApplicationMessage message, (string ShareName, string TopicFilter) key)
        {
            if (_sharedGroups.TryGetValue(key, out SharedGroup? group) && group.Members.Count > 0)
            {
                InMemoryMqttClient member = SelectMemberLocked(group, message);
                MqttApplicationMessage reclaimed = Clone(message, message.QualityOfServiceLevel);
                reclaimed.Dup = false;
                member.EnqueueLocked(reclaimed, key, atFront: false);
            }
        }

        internal static MqttApplicationMessage Clone(MqttApplicationMessage message, MqttQualityOfServiceLevel qos)
        {
            return new MqttApplicationMessage(message.Topic, qos)
            {
                ContentType = message.ContentType,
                CorrelationData = message.CorrelationData,
                Dup = message.Dup,
                MessageExpiryInterval = message.MessageExpiryInterval,
                Payload = message.Payload,
                PayloadFormatIndicator = message.PayloadFormatIndicator,
                ResponseTopic = message.ResponseTopic,
                Retain = message.Retain,
                SubscriptionIdentifiers = message.SubscriptionIdentifiers == null ? null : [.. message.SubscriptionIdentifiers],
                TopicAlias = message.TopicAlias,
                UserProperties = message.UserProperties == null ? null : [.. message.UserProperties],
            };
        }

        private static bool TryParseShared(string topic, out (string ShareName, string TopicFilter) key)
        {
            key = default;
            string rest = topic[SharedPrefix.Length..];
            int slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0 || slash == rest.Length - 1)
            {
                return false;
            }

            key = (rest[..slash], rest[(slash + 1)..]);
            return true;
        }

        private static InMemoryMqttClient SelectMemberLocked(SharedGroup group, MqttApplicationMessage message)
        {
            string? partition = null;
            if (message.UserProperties != null)
            {
                foreach (MqttUserProperty property in message.UserProperties)
                {
                    if (string.Equals(property.Name, PartitionUserProperty, StringComparison.Ordinal))
                    {
                        partition = property.Value;
                        break;
                    }
                }
            }

            int index = partition != null
                ? ComputePartitionIndex(partition, group.Members.Count)
                : group.NextRoundRobin++ % group.Members.Count;

            return group.Members[index];
        }

        private ushort NextPublishPacketIdLocked()
        {
            _publishPacketId = _publishPacketId % ushort.MaxValue + 1;
            return (ushort)_publishPacketId;
        }

        private sealed class SharedGroup
        {
            public List<InMemoryMqttClient> Members { get; } = [];

            public int NextRoundRobin { get; set; }
        }
    }

    /// <summary>
    /// A virtual MQTT v5 client connected to an <see cref="InMemoryMqttBroker"/>.
    /// </summary>
    /// <remarks>
    /// Received messages are delivered one at a time, in order, on a background pump. QoS 1 messages stay in flight until their
    /// PUBACK reaches the broker; PUBACKs reach it only in arrival order (an unacknowledged message holds back the acknowledgements
    /// of every later one), and at most <see cref="ReceiveMaximum"/> messages are in flight. <see cref="SessionLostAsync"/> fires
    /// when the client's session ends: <see cref="CrashAndExpireSessionAsync"/>, <see cref="DisconnectAsync"/> with a session
    /// expiry interval of 0, or <see cref="TriggerSessionLostAsync"/>.
    /// </remarks>
    public sealed class InMemoryMqttClient : IMqttClient, IMqttSessionMonitor
    {
        private readonly InMemoryMqttBroker _broker;
        private readonly Dictionary<string, MqttQualityOfServiceLevel> _subscriptions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string ShareName, string TopicFilter), MqttQualityOfServiceLevel> _sharedSubscriptions = new();
        private readonly LinkedList<QueuedMessage> _queue = new();
        private readonly List<InflightEntry> _inflight = [];
        private readonly List<MqttApplicationMessage> _received = [];
        private readonly List<MqttApplicationMessage> _acknowledged = [];
        private readonly List<Exception> _handlerExceptions = [];
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Task _pumpTask;
        private MqttClientOptions? _options;
        private uint _sessionExpiryInterval;
        private bool _connected;
        private bool _sessionExists;
        private bool _dispatching;
        private bool _disposed;
        private int _epoch;
        private int _packetId;

        internal InMemoryMqttClient(InMemoryMqttBroker broker, string clientId, ushort receiveMaximum)
        {
            ArgumentOutOfRangeException.ThrowIfZero(receiveMaximum);
            _broker = broker;
            ClientId = clientId;
            ReceiveMaximum = receiveMaximum;
            _pumpTask = Task.Run(PumpLoopAsync);
        }

        public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;

        public event Func<MqttClientDisconnectedEventArgs, Task>? DisconnectedAsync;

        public event Func<MqttClientConnectedEventArgs, Task>? ConnectedAsync;

        public event Func<MqttClientDisconnectedEventArgs, Task>? SessionLostAsync;

        /// <summary>The number of handlers attached to <see cref="ApplicationMessageReceivedAsync"/>.</summary>
        public int MessageReceivedHandlerCount => ApplicationMessageReceivedAsync?.GetInvocationList().Length ?? 0;

        /// <summary>The number of handlers attached to <see cref="SessionLostAsync"/>.</summary>
        public int SessionLostHandlerCount => SessionLostAsync?.GetInvocationList().Length ?? 0;

        public string? ClientId { get; }

        public MqttProtocolVersion ProtocolVersion => MqttProtocolVersion.V500;

        /// <summary>
        /// The maximum number of QoS 1 messages the broker keeps in flight to this client.
        /// </summary>
        public ushort ReceiveMaximum { get; }

        /// <summary>
        /// When true (default), an acknowledgement is sent to the broker as soon as ordering allows. When false, acknowledgements
        /// wait for <see cref="FlushAcks"/>, modeling PUBACKs still in transit when the connection drops.
        /// </summary>
        public bool AutoFlushAcks { get; set; } = true;

        public bool IsConnected
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return _connected;
                }
            }
        }

        /// <summary>
        /// Every message delivered to this client's handler, in delivery order, redeliveries included.
        /// </summary>
        public IReadOnlyList<MqttApplicationMessage> ReceivedMessages
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return [.. _received];
                }
            }
        }

        /// <summary>
        /// Every QoS 1 message whose PUBACK reached the broker, in acknowledgement order.
        /// </summary>
        public IReadOnlyList<MqttApplicationMessage> AcknowledgedMessages
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return [.. _acknowledged];
                }
            }
        }

        /// <summary>
        /// Exceptions thrown by the message handler or by a <see cref="SessionLostAsync"/> handler.
        /// </summary>
        public IReadOnlyList<Exception> HandlerExceptions
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return [.. _handlerExceptions];
                }
            }
        }

        /// <summary>
        /// The number of QoS 1 messages delivered whose PUBACK has not reached the broker.
        /// </summary>
        public int InflightCount
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return _inflight.Count;
                }
            }
        }

        /// <summary>
        /// The number of messages queued at the broker for this client and not yet delivered.
        /// </summary>
        public int QueuedCount
        {
            get
            {
                lock (_broker.SyncRoot)
                {
                    return _queue.Count;
                }
            }
        }

        /// <summary>
        /// Connects with MQTT 5 semantics: <see cref="MqttClientOptions.CleanSession"/> (Clean Start) only decides whether an
        /// existing session is discarded now, while <see cref="MqttClientOptions.SessionExpiryInterval"/> decides whether the
        /// session outlives a later disconnect.
        /// </summary>
        public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            return ConnectCoreAsync(options, options.CleanSession, options.SessionExpiryInterval, cancellationToken);
        }

        public Task<MqttClientConnectResult> ConnectAsync(MqttConnectionSettings settings, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(settings);
            MqttClientOptions options = new(new MqttClientTcpOptions(settings.HostName, settings.TcpPort))
            {
                ClientId = ClientId!,
                CleanSession = settings.CleanStart,
                SessionExpiryInterval = (uint)settings.SessionExpiry.TotalSeconds,
            };

            return ConnectAsync(options, cancellationToken);
        }

        /// <summary>
        /// Reconnects with Clean Start = false, resuming the session if it still exists, and keeps the session expiry interval.
        /// </summary>
        public Task ReconnectAsync(CancellationToken cancellationToken = default)
        {
            MqttClientOptions options = _options ?? throw new InvalidOperationException("The client has never connected.");
            return ConnectCoreAsync(options, cleanStart: false, _sessionExpiryInterval, cancellationToken);
        }

        /// <summary>
        /// Disconnects normally. The session — subscriptions, shared-group memberships, and messages queued while disconnected —
        /// survives when the effective session expiry interval is non-zero: the connect value when <paramref name="options"/> is
        /// null, otherwise <see cref="MqttClientDisconnectOptions.SessionExpiryInterval"/>.
        /// </summary>
        public async Task DisconnectAsync(MqttClientDisconnectOptions? options = null, CancellationToken cancellationToken = default)
        {
            bool wasConnected;
            bool sessionEnded = false;
            lock (_broker.SyncRoot)
            {
                wasConnected = _connected;
                if (options != null)
                {
                    _sessionExpiryInterval = options.SessionExpiryInterval;
                }

                DropConnectionLocked();
                if (_sessionExpiryInterval == 0)
                {
                    sessionEnded = _sessionExists;
                    EndSessionLocked(reclaimShared: false);
                }
            }

            if (wasConnected)
            {
                await RaiseDisconnectedAsync(MqttClientDisconnectReason.NormalDisconnection);
            }

            if (sessionEnded)
            {
                await RaiseSessionLostAsync(MqttClientDisconnectReason.NormalDisconnection);
            }
        }

        /// <summary>
        /// Simulates a brief connection loss and a reconnect with the session intact: acknowledgements not yet received by the
        /// broker are lost, and every message still in flight is redelivered in order with DUP set, ahead of messages not yet sent.
        /// </summary>
        public async Task DisconnectAndReconnectPersistentAsync()
        {
            MqttClientConnectResult result;
            lock (_broker.SyncRoot)
            {
                ThrowIfDisposed();
                DropConnectionLocked();
                result = ConnectLocked(cleanStart: false);
            }

            await RaiseDisconnectedAsync(MqttClientDisconnectReason.UnspecifiedError);
            await RaiseConnectedAsync(result);
            Kick();
        }

        /// <summary>
        /// Simulates a crash after which the client's session ends: its subscriptions and shared-group memberships are removed and
        /// its undelivered messages discarded, except that with <paramref name="reclaimUnackedToSharedGroup"/> the messages it held
        /// from shared subscriptions — in flight first, then queued — are sent to a remaining member of the same group.
        /// </summary>
        public async Task CrashAndExpireSessionAsync(bool reclaimUnackedToSharedGroup = false)
        {
            bool wasConnected;
            bool sessionEnded;
            lock (_broker.SyncRoot)
            {
                wasConnected = _connected;
                sessionEnded = _sessionExists;
                DropConnectionLocked();
                EndSessionLocked(reclaimUnackedToSharedGroup);
            }

            if (wasConnected)
            {
                await RaiseDisconnectedAsync(MqttClientDisconnectReason.UnspecifiedError);
            }

            if (sessionEnded)
            {
                await RaiseSessionLostAsync(MqttClientDisconnectReason.UnspecifiedError);
            }
        }

        /// <summary>
        /// Raises <see cref="SessionLostAsync"/> without changing the client's connection or session state, as a session client
        /// does when it reports a session loss it detected on its own (for example after giving up on reconnecting).
        /// </summary>
        public Task TriggerSessionLostAsync(MqttClientDisconnectReason reason = MqttClientDisconnectReason.UnspecifiedError)
        {
            return RaiseSessionLostAsync(reason);
        }

        /// <summary>
        /// Sends every acknowledgement that ordering allows to the broker, when <see cref="AutoFlushAcks"/> is false.
        /// </summary>
        public void FlushAcks()
        {
            lock (_broker.SyncRoot)
            {
                FlushAcksLocked();
            }

            Kick();
        }

        /// <summary>
        /// Waits until this client has no message it can deliver and no handler running.
        /// </summary>
        public async Task WaitForIdleAsync(TimeSpan? timeout = null)
        {
            DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            int consecutiveIdle = 0;
            while (consecutiveIdle < 2)
            {
                bool idle;
                lock (_broker.SyncRoot)
                {
                    idle = IsIdleLocked();
                }

                consecutiveIdle = idle ? consecutiveIdle + 1 : 0;
                if (consecutiveIdle < 2)
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException($"Client '{ClientId}' did not become idle in time.");
                    }

                    await Task.Delay(1);
                }
            }
        }

        public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(applicationMessage);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_broker.SyncRoot)
            {
                ThrowIfDisposed();
                if (!_connected)
                {
                    throw new InvalidOperationException($"Client '{ClientId}' is not connected.");
                }

                return Task.FromResult(_broker.RouteLocked(applicationMessage));
            }
        }

        public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            cancellationToken.ThrowIfCancellationRequested();

            List<MqttClientSubscribeResultItem> items = [];
            lock (_broker.SyncRoot)
            {
                ThrowIfNotConnected();
                foreach (MqttTopicFilter filter in options.TopicFilters)
                {
                    items.Add(new MqttClientSubscribeResultItem(filter, _broker.SubscribeLocked(this, filter)));
                }
            }

            return Task.FromResult(new MqttClientSubscribeResult(NextPacketId(), items, string.Empty, []));
        }

        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            cancellationToken.ThrowIfCancellationRequested();

            List<MqttClientUnsubscribeResultItem> items = [];
            lock (_broker.SyncRoot)
            {
                ThrowIfNotConnected();
                foreach (string filter in options.TopicFilters)
                {
                    items.Add(new MqttClientUnsubscribeResultItem(filter, _broker.UnsubscribeLocked(this, filter)));
                }
            }

            return Task.FromResult(new MqttClientUnsubscribeResult(NextPacketId(), items, string.Empty, []));
        }

        public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return DisposeAsync(disposing: true, CancellationToken.None);
        }

        public ValueTask DisposeAsync(bool disposing)
        {
            return DisposeAsync(disposing, CancellationToken.None);
        }

        public ValueTask DisposeAsync(CancellationToken cancellationToken)
        {
            return DisposeAsync(disposing: true, cancellationToken);
        }

        public async ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken)
        {
            lock (_broker.SyncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                DropConnectionLocked();
            }

            await _disposeCts.CancelAsync();
            try
            {
                await _pumpTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            _disposeCts.Dispose();
            _signal.Dispose();
        }

        internal bool IsIdleLocked()
        {
            return !_dispatching && !CanDeliverLocked();
        }

        internal bool TryMatchNormalSubscriptionLocked(string topic, out MqttQualityOfServiceLevel qos)
        {
            qos = MqttQualityOfServiceLevel.AtMostOnce;
            bool matched = false;
            if (_sessionExists)
            {
                foreach (KeyValuePair<string, MqttQualityOfServiceLevel> subscription in _subscriptions)
                {
                    if (MqttTopicProcessor.DoesTopicMatchFilter(topic, subscription.Key))
                    {
                        matched = true;
                        qos = (MqttQualityOfServiceLevel)Math.Max((int)qos, (int)subscription.Value);
                    }
                }
            }

            return matched;
        }

        internal MqttQualityOfServiceLevel GetSharedQosLocked((string ShareName, string TopicFilter) key)
        {
            return _sharedSubscriptions.TryGetValue(key, out MqttQualityOfServiceLevel qos) ? qos : MqttQualityOfServiceLevel.AtLeastOnce;
        }

        internal void SetNormalSubscriptionLocked(string topicFilter, MqttQualityOfServiceLevel qos)
        {
            _subscriptions[topicFilter] = qos;
        }

        internal bool RemoveNormalSubscriptionLocked(string topicFilter)
        {
            return _subscriptions.Remove(topicFilter);
        }

        internal void SetSharedSubscriptionLocked((string ShareName, string TopicFilter) key, MqttQualityOfServiceLevel qos)
        {
            _sharedSubscriptions[key] = qos;
        }

        internal void RemoveSharedSubscriptionLocked((string ShareName, string TopicFilter) key)
        {
            _sharedSubscriptions.Remove(key);
        }

        internal void EnqueueLocked(MqttApplicationMessage message, (string ShareName, string TopicFilter)? sharedKey, bool atFront)
        {
            QueuedMessage queued = new(message, sharedKey);
            if (atFront)
            {
                _queue.AddFirst(queued);
            }
            else
            {
                _queue.AddLast(queued);
            }

            Kick();
        }

        private async Task<MqttClientConnectResult> ConnectCoreAsync(MqttClientOptions options, bool cleanStart, uint sessionExpiryInterval, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MqttClientConnectResult result;
            lock (_broker.SyncRoot)
            {
                ThrowIfDisposed();
                if (_connected)
                {
                    throw new InvalidOperationException($"Client '{ClientId}' is already connected.");
                }

                _options = options;
                _sessionExpiryInterval = sessionExpiryInterval;
                result = ConnectLocked(cleanStart);
            }

            await RaiseConnectedAsync(result);
            Kick();
            return result;
        }

        private MqttClientConnectResult ConnectLocked(bool cleanStart)
        {
            bool sessionPresent = _sessionExists && !cleanStart;
            if (!sessionPresent)
            {
                EndSessionLocked(reclaimShared: false);
            }

            _sessionExists = true;
            _connected = true;
            _epoch++;

            return new MqttClientConnectResult
            {
                ResultCode = MqttClientConnectResultCode.Success,
                IsSessionPresent = sessionPresent,
                ReceiveMaximum = ReceiveMaximum,
                SharedSubscriptionAvailable = true,
                WildcardSubscriptionAvailable = true,
                MaximumQoS = MqttQualityOfServiceLevel.AtLeastOnce,
            };
        }

        // Acknowledgements not yet received by the broker are lost with the connection, and every in-flight message goes back to the
        // front of the queue, in order, to be redelivered with DUP set.
        private void DropConnectionLocked()
        {
            _connected = false;
            _epoch++;

            for (int i = _inflight.Count - 1; i >= 0; i--)
            {
                QueuedMessage original = _inflight[i].Queued;
                MqttApplicationMessage redelivery = InMemoryMqttBroker.Clone(original.Message, original.Message.QualityOfServiceLevel);
                redelivery.Dup = true;
                _queue.AddFirst(new QueuedMessage(redelivery, original.SharedKey));
            }

            _inflight.Clear();
        }

        private void EndSessionLocked(bool reclaimShared)
        {
            List<QueuedMessage> reclaimable = reclaimShared ? [.. _inflight.Select(e => e.Queued), .. _queue] : [];

            foreach ((string, string) key in _sharedSubscriptions.Keys.ToList())
            {
                _broker.RemoveSharedMemberLocked(this, key);
            }

            _subscriptions.Clear();
            _sharedSubscriptions.Clear();
            _queue.Clear();
            _inflight.Clear();
            _sessionExists = false;

            foreach (QueuedMessage queued in reclaimable)
            {
                if (queued.SharedKey is { } key && queued.Message.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtMostOnce)
                {
                    _broker.ReclaimToSharedGroupLocked(queued.Message, key);
                }
            }
        }

        private bool CanDeliverLocked()
        {
            if (!_connected || _disposed || _queue.First == null)
            {
                return false;
            }

            return _queue.First.Value.Message.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce || _inflight.Count < ReceiveMaximum;
        }

        private bool TryTakeNextLocked(out MqttApplicationMessageReceivedEventArgs? args)
        {
            args = null;
            if (!CanDeliverLocked())
            {
                _dispatching = false;
                return false;
            }

            QueuedMessage queued = _queue.First!.Value;
            _queue.RemoveFirst();

            ushort packetId = NextPacketId();
            int epoch = _epoch;
            if (queued.Message.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce)
            {
                args = new MqttApplicationMessageReceivedEventArgs(ClientId!, queued.Message, packetId, (_, _) => Task.CompletedTask);
            }
            else
            {
                InflightEntry entry = new(queued, epoch);
                _inflight.Add(entry);
                args = new MqttApplicationMessageReceivedEventArgs(ClientId!, queued.Message, packetId, (_, _) => OnAcknowledged(entry));
            }

            _received.Add(queued.Message);
            _dispatching = true;
            return true;
        }

        private Task OnAcknowledged(InflightEntry entry)
        {
            lock (_broker.SyncRoot)
            {
                // An acknowledgement for a message from an earlier connection is abandoned, like the session client's queued acks.
                if (entry.Epoch != _epoch || !_inflight.Contains(entry))
                {
                    return Task.CompletedTask;
                }

                entry.LocallyAcked = true;
                if (AutoFlushAcks)
                {
                    FlushAcksLocked();
                }
            }

            Kick();

            return Task.CompletedTask;
        }

        private void FlushAcksLocked()
        {
            if (!_connected)
            {
                return;
            }

            while (_inflight.Count > 0 && _inflight[0].LocallyAcked)
            {
                _acknowledged.Add(_inflight[0].Queued.Message);
                _inflight.RemoveAt(0);
            }
        }

        private async Task PumpLoopAsync()
        {
            CancellationToken ct = _disposeCts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                while (true)
                {
                    MqttApplicationMessageReceivedEventArgs? args;
                    lock (_broker.SyncRoot)
                    {
                        if (!TryTakeNextLocked(out args))
                        {
                            break;
                        }
                    }

                    await DispatchAsync(args!);
                }
            }
        }

        private async Task DispatchAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            try
            {
                Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = ApplicationMessageReceivedAsync;
                if (handler != null)
                {
                    await handler(args);
                }
            }
            catch (Exception ex)
            {
                lock (_broker.SyncRoot)
                {
                    _handlerExceptions.Add(ex);
                }
            }

            if (args.AutoAcknowledge)
            {
                try
                {
                    await args.AcknowledgeAsync(CancellationToken.None);
                }
                catch (InvalidOperationException)
                {
                    // The handler already acknowledged it.
                }
            }
        }

        private async Task RaiseConnectedAsync(MqttClientConnectResult result)
        {
            Func<MqttClientConnectedEventArgs, Task>? handler = ConnectedAsync;
            if (handler != null)
            {
                await handler(new MqttClientConnectedEventArgs(result));
            }
        }

        private async Task RaiseDisconnectedAsync(MqttClientDisconnectReason reason)
        {
            Func<MqttClientDisconnectedEventArgs, Task>? handler = DisconnectedAsync;
            if (handler != null)
            {
                await handler(new MqttClientDisconnectedEventArgs(true, null, reason, "in-memory broker disconnect", [], null));
            }
        }

        // Notifies every subscriber, even if another one throws or returns a faulted task.
        private async Task RaiseSessionLostAsync(MqttClientDisconnectReason reason)
        {
            Func<MqttClientDisconnectedEventArgs, Task>? handlers = SessionLostAsync;
            if (handlers == null)
            {
                return;
            }

            MqttClientDisconnectedEventArgs args = new(true, null, reason, "in-memory broker session lost", [], null);
            foreach (Func<MqttClientDisconnectedEventArgs, Task> handler in handlers.GetInvocationList().Cast<Func<MqttClientDisconnectedEventArgs, Task>>())
            {
                try
                {
                    await handler(args);
                }
                catch (Exception ex)
                {
                    lock (_broker.SyncRoot)
                    {
                        _handlerExceptions.Add(ex);
                    }
                }
            }
        }

        private void Kick()
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private ushort NextPacketId()
        {
            int next = Interlocked.Increment(ref _packetId);
            return (ushort)((next - 1) % ushort.MaxValue + 1);
        }

        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        private void ThrowIfNotConnected()
        {
            ThrowIfDisposed();
            if (!_connected)
            {
                throw new InvalidOperationException($"Client '{ClientId}' is not connected.");
            }
        }

        private sealed record QueuedMessage(MqttApplicationMessage Message, (string ShareName, string TopicFilter)? SharedKey);

        private sealed class InflightEntry(QueuedMessage queued, int epoch)
        {
            public QueuedMessage Queued { get; } = queued;

            public int Epoch { get; } = epoch;

            public bool LocallyAcked { get; set; }
        }
    }
}
