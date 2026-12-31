// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Endpoints, streams and wire helpers shared by the end-to-end streaming tests. Each test uses its own broker.
    internal static class StreamingKit
    {
        internal const string Topic = "streaming/echo";

        // A guard against a hung test; no test waits for time to pass.
        internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        internal static readonly Utf8JsonSerializer Serializer = new();

        [CommandTopic(Topic)]
        internal sealed class Invoker(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandInvoker<string, string>(context, client, "echo", Serializer);

        [CommandTopic(Topic)]
        internal sealed class Executor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "echo", Serializer);

        [CommandTopic(Topic)]
        [CompleteDelivery]
        internal sealed class StrictInvoker(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandInvoker<string, string>(context, client, "echo", Serializer);

        [CommandTopic(Topic)]
        [CompleteDelivery]
        internal sealed class StrictExecutor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "echo", Serializer);

        [CommandTopic(Topic)]
        [ServiceGroupId("group")]
        internal sealed class SharedExecutor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "echo", Serializer);

        [CommandTopic(Topic)]
        [ServiceGroupId("group")]
        [CompleteDelivery]
        internal sealed class SharedStrictExecutor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "echo", Serializer);

        internal static async IAsyncEnumerable<StreamEntry<string>> Requests(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new(payload);
            }
        }

        // A __stream value without its producer ID, as the tests write and compare them: c:0:first:10 for c:0:first:<guid>:10.
        internal static string? WithoutProducer(string? stream) => stream == null ? null : Regex.Replace(stream, ":[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}", string.Empty);

        // Adds the producer ID to such a value; one that is a status or malformed stays as it is.
        internal static string WithProducer(string stream, Guid producerId) => Regex.Replace(stream, @"^(d:\d+|c:\d+:(?:first|last|alive))(?=:|$)", $"$1:{producerId}");

        // Yields one request, then each next one once its gate is released.
        internal static async IAsyncEnumerable<StreamEntry<string>> GatedRequests(string first, params (Task Gate, string Payload)[] next)
        {
            yield return new(first);
            foreach ((Task gate, string payload) in next)
            {
                await gate;
                yield return new(payload);
            }
        }

        // Never ends unless canceled.
        internal static async IAsyncEnumerable<StreamEntry<string>> OpenRequests(string first, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new(first);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        internal static async IAsyncEnumerable<StreamEntry<string>> Echo(IAsyncEnumerable<StreamEntry<string>> requests)
        {
            await foreach (StreamEntry<string> request in requests)
            {
                yield return new($"echo {request.Payload}", new StreamMessageMetadata { UserData = request.Metadata.UserData });
            }
        }

        // A handler that echoes, and hands its exchange to the test.
        internal static Func<IAsyncEnumerable<StreamEntry<string>>, IExecutorExchangeHandle, IAsyncEnumerable<StreamEntry<string>>> EchoAndCapture(TaskCompletionSource<IExecutorExchangeHandle> executorExchange)
        {
            return (requests, exchange) =>
            {
                executorExchange.TrySetResult(exchange);
                return Echo(requests);
            };
        }

        internal static async IAsyncEnumerable<StreamEntry<string>> Responses(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new(payload);
            }
        }

        internal static async Task<List<T>> ReadAllAsync<T>(IAsyncEnumerable<T> entries)
        {
            List<T> read = [];
            await foreach (T entry in entries)
            {
                read.Add(entry);
            }

            return read;
        }

        internal static async Task<(List<T> Entries, AkriMqttException Error)> ReadUntilErrorAsync<T>(IAsyncEnumerable<T> entries)
        {
            List<T> read = [];
            try
            {
                await foreach (T entry in entries)
                {
                    read.Add(entry);
                }
            }
            catch (AkriMqttException ex)
            {
                return (read, ex);
            }

            throw new Xunit.Sdk.XunitException($"The stream ended without an error after {read.Count} entries.");
        }

        internal static async Task<AkriMqttException> FaultOf(Task completion)
        {
            return await Assert.ThrowsAnyAsync<AkriMqttException>(() => completion.WaitAsync(Wait));
        }

        // For a state no awaitable signals; it spins without sleeping and gives up after Wait.
        internal static async Task WaitForAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + Wait;
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
                await Task.Yield();
            }
        }

        internal static string? Property(MqttApplicationMessage message, string name)
        {
            return message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;
        }
    }

    // A plain client that records every message on its filters and can publish crafted streaming messages.
    internal sealed class WireTap
    {
        private readonly List<MqttApplicationMessage> _messages = [];

        private WireTap(InMemoryMqttClient client)
        {
            Client = client;
        }

        internal InMemoryMqttClient Client { get; }

        // The producer of every message this tap crafts, unless a test names another one.
        internal Guid ProducerId { get; } = Guid.NewGuid();

        internal IReadOnlyList<MqttApplicationMessage> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        internal static async Task<WireTap> CreateAsync(InMemoryMqttBroker broker, params string[] filters)
        {
            WireTap tap = new(await broker.ConnectClientAsync("tap-" + Guid.NewGuid().ToString("N")));
            tap.Client.ApplicationMessageReceivedAsync += args =>
            {
                lock (tap._messages)
                {
                    tap._messages.Add(args.ApplicationMessage);
                }

                return Task.CompletedTask;
            };

            foreach (string filter in filters)
            {
                await tap.Client.SubscribeAsync(new MqttClientSubscribeOptions(filter, MqttQualityOfServiceLevel.AtLeastOnce));
            }

            return tap;
        }

        // The __stream values recorded on one topic, in order, without their producer IDs.
        internal List<string?> Streams(string topic) => Messages.Where(m => m.Topic == topic).Select(m => StreamingKit.WithoutProducer(StreamingKit.Property(m, AkriSystemProperties.Stream))).ToList();

        // Publishes a request-direction message as an invoker would.
        internal Task<MqttClientPublishResult> PublishRequestAsync(Guid correlationId, string stream, string? payload = null, int? status = null, string? responseTopic = "clients/tap/streaming/echo", Action<MqttApplicationMessage>? edit = null)
        {
            MqttApplicationMessage message = Build(StreamingKit.Topic, correlationId, stream, payload, status, ProducerId);
            if (responseTopic != null)
            {
                StreamHeaderCodec.AddRequestProperties(message, responseTopic, "tap");
            }

            edit?.Invoke(message);
            return Client.PublishAsync(message);
        }

        // Publishes a response-direction message as an executor would, to the response topic of the invoker named "invoker".
        internal Task<MqttClientPublishResult> PublishResponseAsync(Guid correlationId, string stream, int? status = null, string? payload = null, Guid? producerId = null)
        {
            return Client.PublishAsync(Build($"clients/invoker/{StreamingKit.Topic}", correlationId, stream, payload, status, producerId ?? ProducerId));
        }

        private MqttApplicationMessage Build(string topic, Guid correlationId, string stream, string? payload, int? status, Guid producerId)
        {
            MqttApplicationMessage message = StreamHeaderCodec.Create(topic, correlationId.ToByteArray(), StreamingKit.WithProducer(stream, producerId), 10);
            if (status != null)
            {
                message.AddUserProperty(AkriSystemProperties.Status, status.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (payload != null)
            {
                StreamHeaderCodec.AddPayload(message, StreamingKit.Serializer.ToBytes(payload), []);
            }

            return message;
        }
    }

    // Holds the PUBACK of the messages hold selects until Release completes, and every SUBACK until SubscribeGate completes.
    internal sealed class HeldClient(IMqttPubSubClient inner, Func<MqttApplicationMessage, bool> hold, ConcurrentQueue<string> log) : IMqttPubSubClient
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync
        {
            add => inner.ApplicationMessageReceivedAsync += value;
            remove => inner.ApplicationMessageReceivedAsync -= value;
        }

        public string? ClientId => inner.ClientId;

        public MqttProtocolVersion ProtocolVersion => inner.ProtocolVersion;

        public async Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
        {
            MqttClientPublishResult result = await inner.PublishAsync(applicationMessage, cancellationToken);
            if (hold(applicationMessage))
            {
                await Release.Task;
                log.Enqueue($"accepted {StreamingKit.WithoutProducer(StreamingKit.Property(applicationMessage, AkriSystemProperties.Stream))}");
            }

            return result;
        }

        public Task SubscribeGate { get; init; } = Task.CompletedTask;

        public async Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            MqttClientSubscribeResult result = await inner.SubscribeAsync(options, cancellationToken);
            await SubscribeGate.WaitAsync(cancellationToken);
            return result;
        }

        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default) => inner.UnsubscribeAsync(options, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(bool disposing) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
