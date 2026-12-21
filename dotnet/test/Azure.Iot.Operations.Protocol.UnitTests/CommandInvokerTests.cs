// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.protobuf;
using Google.Protobuf.WellKnownTypes;

namespace Azure.Iot.Operations.Protocol.UnitTests
{

    internal class InvokerStub : CommandInvoker<string, string>
    {
        public InvokerStub(ApplicationContext applicationContext, IMqttPubSubClient mqttClient, string? commandName = "myCmd") : base(applicationContext, mqttClient, commandName!, new Utf8JsonSerializer()) { }
    }

    internal class InvokerStubProtobuf : CommandInvoker<string, string>
    {
        public InvokerStubProtobuf(ApplicationContext applicationContext, IMqttPubSubClient mqttClient) : base(applicationContext, mqttClient, "myCmd", new ProtobufSerializer<Empty, Empty>()) { }
    }

    public class CommandInvokerTests
    {
        [Fact]
        public async Task MqttProtocolVersionUnknownThrowsException()
        {
            MockMqttPubSubClient mock = new("mockClient", MqttProtocolVersion.Unknown);
            InvokerStub stub = new(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "mock/stub",
            };

            var exception = await Assert.ThrowsAsync<AkriMqttException>(() => stub.InvokeCommandAsync("request"));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, exception.Kind);
            Assert.True(exception.IsShallow);
            Assert.False(exception.IsRemote);
            Assert.Equal("MQTTClient.ProtocolVersion", exception.PropertyName);
            Assert.Equal(MqttProtocolVersion.Unknown, exception.PropertyValue);
            Assert.Null(exception.CorrelationId);
        }

        [Fact]
        public async Task MqttProtocolVersion310ThrowsException()
        {
            MockMqttPubSubClient mock = new("mockClient", MqttProtocolVersion.V310);
            InvokerStub stub = new(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "mock/stub",
            };

            var exception = await Assert.ThrowsAsync<AkriMqttException>(() => stub.InvokeCommandAsync("request"));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, exception.Kind);
            Assert.True(exception.IsShallow);
            Assert.False(exception.IsRemote);
            Assert.Equal("MQTTClient.ProtocolVersion", exception.PropertyName);
            Assert.Equal(MqttProtocolVersion.V310, exception.PropertyValue);
            Assert.Null(exception.CorrelationId);
        }

        [Fact]
        public async Task MqttProtocolVersion311ThrowsException()
        {
            MockMqttPubSubClient mock = new("mockClient", MqttProtocolVersion.V311);
            InvokerStub stub = new(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "mock/stub",
            };

            var exception = await Assert.ThrowsAsync<AkriMqttException>(() => stub.InvokeCommandAsync("request"));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, exception.Kind);
            Assert.True(exception.IsShallow);
            Assert.False(exception.IsRemote);
            Assert.Equal("MQTTClient.ProtocolVersion", exception.PropertyName);
            Assert.Equal(MqttProtocolVersion.V311, exception.PropertyValue);
            Assert.Null(exception.CorrelationId);
        }

        [Theory]
        [InlineData("default", "call", "call")]
        [InlineData("west/building22", "west/building22", "west/building22")]
        [InlineData("default", "west/building22", "west/building22")]
        [InlineData(null, "call", "+")]
        [InlineData(null, "west/building22", "+/+")]
        public async Task AdditionalTopicTokensTakePrecedenceAndTheSubscriptionMatches(string? defaultValue, string callValue, string subscribedValue)
        {
            MockMqttPubSubClient mock = new("mockClient");
            InvokerStub stub = new(new ApplicationContext(), mock) { RequestTopicPattern = "command/{executorId}/mockCommand" };
            if (defaultValue != null)
            {
                stub.TopicTokenMap["executorId"] = defaultValue;
            }

            using CancellationTokenSource cts = new();

            Task invokeTask = stub.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", callValue } }, cancellationToken: cts.Token);

            Assert.Equal($"command/{callValue}/mockCommand", mock.MessagePublished.Topic);
            Assert.Equal($"clients/mockClient/command/{subscribedValue}/mockCommand", mock.SubscribedTopicReceived);
            Assert.True(MqttTopicProcessor.DoesTopicMatchFilter(mock.MessagePublished.ResponseTopic!, mock.SubscribedTopicReceived!), $"{mock.SubscribedTopicReceived} does not match {mock.MessagePublished.ResponseTopic}");
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => invokeTask);
        }

        [Fact]
        public async Task InvokeWithExecutorIdAndCustomResponse()
        {
            MockMqttPubSubClient mock = new("mockClient");
            InvokerStub stub = new(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "not-uns/prefix/{invokerClientId}"
            };

            stub.TopicTokenMap["invokerClientId"] = "mockClient";

            // A default the call overrides: the call's executorId must win, and the response subscription must still match it.
            stub.TopicTokenMap["executorId"] = "default";

            // Generated clients also pass invokerClientId on every call, equal to the default; the subscription must stay this client's own.
            var invokeTask = stub.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "stubServer" }, { "invokerClientId", "mockClient" } });
            Assert.Equal("not-uns/prefix/mockClient/command/stubServer/mockCommand", mock.SubscribedTopicReceived);
            Assert.Equal("command/stubServer/mockCommand", mock.MessagePublished.Topic);

            var responseMsg = new MqttApplicationMessage("not-uns/prefix/mockClient/command/stubServer/mockCommand")
            {
                PayloadSegment = Encoding.UTF8.GetBytes("\"hola\""),
                PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                CorrelationData = mock.MessagePublished.CorrelationData,
            };

            responseMsg.AddUserProperty(AkriSystemProperties.Status, "200");

            await mock.SimulateNewMessage(responseMsg);

            ExtendedResponse<string> response = await invokeTask;
            Assert.Equal("hola", response.Response);
            Assert.NotNull(response.ResponseMetadata?.CorrelationId);
            Assert.Equal(new Guid(mock.MessagePublished.CorrelationData!), response.ResponseMetadata?.CorrelationId);
        }

        [Theory]
        [InlineData(2, 10)]
        [InlineData(5, 50)]
        [InlineData(10, 100)]
        public async Task InvokeConcurrentLegalRequests(int maxConcurrentRequests, int totalRequests)
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "clients/mockClient",
            };

            // Complete maxConcurrentRequests concurrent requests totalRequests times in a row
            for (int i = 0; i < totalRequests; i += maxConcurrentRequests)
            {
                var tasks = new Task[maxConcurrentRequests];
                for (int j = 0; j < maxConcurrentRequests; j++)
                {
                    var task = invoker.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", $"executor{j}" } });
                    Assert.Equal("clients/mockClient/command/+/mockCommand", mock.SubscribedTopicReceived);
                    Assert.Equal($"command/executor{j}/mockCommand", mock.MessagePublished.Topic);

                    tasks[j] = task;

                    var response = new MqttApplicationMessage($"clients/mockClient/command/executor{j}/mockCommand")
                    {
                        PayloadSegment = Encoding.UTF8.GetBytes($"\"testPayload{j}\""),
                        PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                        CorrelationData = mock.MessagePublished.CorrelationData,
                    };

                    response.AddUserProperty(AkriSystemProperties.Status, "200");

                    await mock.SimulateNewMessage(response);
                    var invokerResponse = await task;

                    Assert.Equal($"testPayload{j}", invokerResponse.Response);
                }
                await Task.WhenAll(tasks);
            }
        }

        [Theory]
        [InlineData(2, 4)]
        [InlineData(5, 50)]
        [InlineData(10, 100)]
        public async Task InvokeConcurrentRequestsWithFreshness(int maxConcurrentRequests, int totalRequests)
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "clients/mockClient",
            };

            // Complete maxConcurrentRequests concurrent requests totalRequests times in a row
            for (int i = 0; i < totalRequests; i += maxConcurrentRequests)
            {
                var tasks = new Task[maxConcurrentRequests];
                for (int j = 0; j < maxConcurrentRequests; j++)
                {
                    var task = invoker.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } });
                    Assert.Equal("clients/mockClient/command/+/mockCommand", mock.SubscribedTopicReceived);
                    Assert.Equal($"command/someExecutor/mockCommand", mock.MessagePublished.Topic);

                    tasks[j] = task;

                    var response = new MqttApplicationMessage($"clients/mockClient/command/someExecutor/mockCommand")
                    {
                        PayloadSegment = Encoding.UTF8.GetBytes($"\"resp Payload\""),
                        PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                        CorrelationData = mock.MessagePublished.CorrelationData,
                    };

                    response.AddUserProperty(AkriSystemProperties.Status, "200");

                    await mock.SimulateNewMessage(response);
                    var invokerResponse = await task;

                    Assert.Equal($"resp Payload", invokerResponse.Response);
                }
                await Task.WhenAll(tasks);
            }
        }

        [Fact]
        public async Task InvokeOneRequestIllegalTimeout()
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
            };

            var invokeTask = invoker.InvokeCommandAsync("req Payload", null, commandTimeout: TimeSpan.FromSeconds(-1));

            var ex = await Assert.ThrowsAsync<AkriMqttException>(() => invokeTask);
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, ex.Kind);
            Assert.True(ex.IsShallow);
            Assert.False(ex.IsRemote);
            Assert.Equal("commandTimeout", ex.PropertyName);
            Assert.Equal(TimeSpan.FromSeconds(-1), ex.PropertyValue);
            Assert.Null(ex.CorrelationId);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task InvokerSequenceSameRequests(int numberOfRequests)
        {
            int numberOfResponses = 0;
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                // Each request is different
                RequestTopicPattern = string.Concat("command/{executorId}/mockCommand"),
                ResponseTopicPrefix = "clients/mockClient",
            };

            for (int i = 0; i < numberOfRequests; i++)
            {
                var invokeTask = invoker.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } });
                Assert.Equal("command/someExecutor/mockCommand", mock.MessagePublished.Topic);

                var response = new MqttApplicationMessage($"clients/mockClient/command/someExecutor/mockCommand")
                {
                    PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                    PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                    CorrelationData = mock.MessagePublished.CorrelationData,
                };

                response.AddUserProperty(AkriSystemProperties.Status, "200");

                await mock.SimulateNewMessage(response);

                var invokerResponse = await invokeTask;
                Assert.Equal("testPayload", invokerResponse.Response);
                numberOfResponses++;
            }
            Assert.Equal(numberOfRequests, numberOfResponses);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task InvokerSequenceDifferentRequest(int numberOfRequests)
        {
            int numberOfResponses = 0;
            List<ExtendedResponse<string>> responses = new();

            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = string.Concat("command/{executorId}/mockCommand"),
                ResponseTopicPrefix = "clients/mockClient",
            };

            for (int i = 0; i < numberOfRequests; i++)
            {
                // Each request is different
                var invokeTask = invoker.InvokeCommandAsync($"req Payload{i}", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } });
                Assert.Equal($"command/someExecutor/mockCommand", mock.MessagePublished.Topic);

                var response = new MqttApplicationMessage($"clients/mockClient/command/someExecutor/mockCommand")
                {
                    PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                    PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                    CorrelationData = mock.MessagePublished.CorrelationData,
                };

                response.AddUserProperty(AkriSystemProperties.Status, "200");

                await mock.SimulateNewMessage(response);

                var invokerResponse = await invokeTask;
                Assert.Equal("testPayload", invokerResponse.Response);

                // Keep track of each different response
                if (!responses.Contains(invokerResponse))
                {
                    responses.Add(invokerResponse);
                }
                else
                {
                    throw new Exception("Same response recieved");
                }

                numberOfResponses++;
            }
            Assert.Equal(numberOfRequests, numberOfResponses);
            Assert.Equal(responses.Count, numberOfResponses);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(100)]
        public async Task InvokerSequenceFirstRequestTimesOut(int numberOfRequests)
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = string.Concat("command/{executorId}/mockCommand"),
                ResponseTopicPrefix = "clients/mockClient",
            };

            List<ExtendedResponse<string>> responses = new();

            for (int i = 0; i < numberOfRequests; i++)
            {
                var invokeTask = invoker.InvokeCommandAsync($"req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } }, commandTimeout: TimeSpan.FromSeconds(3));
                Assert.Equal($"command/someExecutor/mockCommand", mock.MessagePublished.Topic);

                if (i == 0)
                {
                    // First request times out
                    var response = new MqttApplicationMessage($"clients/mockClient/command/someExecutor/timeOut")
                    {
                        PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                        PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                        CorrelationData = mock.MessagePublished.CorrelationData,
                    };

                    response.AddUserProperty(AkriSystemProperties.Status, "200");

                    await mock.SimulateNewMessage(response);

                    var ex = await Assert.ThrowsAsync<AkriMqttException>(() => invokeTask);
                    Assert.Equal(AkriMqttErrorKind.Timeout, ex.Kind);
                    Assert.False(ex.IsShallow);
                    Assert.False(ex.IsRemote);
                    Assert.Equal(new Guid(mock.MessagePublished.CorrelationData!), ex.CorrelationId);
                }
                else
                {
                    // Subsequent requests are sent successfully
                    var response = new MqttApplicationMessage($"clients/mockClient/command/someExecutor/mockCommand")
                    {
                        PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                        PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                        CorrelationData = mock.MessagePublished.CorrelationData,
                    };

                    response.AddUserProperty(AkriSystemProperties.Status, "200");

                    await mock.SimulateNewMessage(response);

                    var invokerResponse = await invokeTask;
                    Assert.Equal("testPayload", invokerResponse.Response);
                    responses.Add(invokerResponse);
                }
            }
            Assert.Equal(numberOfRequests - 1, responses.Count);
        }

        [Fact]
        public async Task InvokerDisconnectsBeforePuback()
        {
            ApplicationContext applicationContext = new ApplicationContext();
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(applicationContext, mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "clients/mockClient",
            };

            // Default timeout
            CommandRequestMetadata requestMetadata = new();
            requestMetadata.UserData["_dropPubAck"] = "true";
            var invokeRequest = invoker.InvokeCommandAsync(
                "req Payload",
                requestMetadata,
                additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } },
                commandTimeout: TimeSpan.FromSeconds(3));
            Assert.Equal("command/someExecutor/mockCommand", mock.MessagePublished.Topic);

            // Puback dropped, invoker disconnects
            var ex = await Assert.ThrowsAsync<AkriMqttException>(() => invokeRequest);
            Assert.Equal(AkriMqttErrorKind.MqttError, ex.Kind);
            Assert.False(ex.IsShallow);
            Assert.False(ex.IsRemote);
            Assert.Equal("myCmd", ex.CommandName);
            Assert.Equal(new Guid(mock.MessagePublished.CorrelationData!), ex.CorrelationId);

            // Invoker reconnects and receives response
            invokeRequest = invoker.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } });

            var response = new MqttApplicationMessage("clients/mockClient/command/someExecutor/mockCommand")
            {
                PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                CorrelationData = mock.MessagePublished.CorrelationData,
            };

            response.AddUserProperty(AkriSystemProperties.Status, "200");

            await mock.SimulateNewMessage(response);

            var invokerResponse = await invokeRequest;
            Assert.Equal("testPayload", invokerResponse.Response);
        }

        [Fact]
        public async Task InvokerTimesOutAndResendsNewRequest()
        {
            ApplicationContext applicationContext = new ApplicationContext();
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(applicationContext, mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "clients/mockClient",
            };

            CommandRequestMetadata requestMetadata = new();
            requestMetadata.UserData["_dropPubAck"] = "true";

            var firstInvoke = invoker.InvokeCommandAsync("req Payload", requestMetadata, additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } }, commandTimeout: TimeSpan.FromSeconds(3));
            Assert.Equal("command/someExecutor/mockCommand", mock.MessagePublished.Topic);

            // Puback dropped, invoker disconnects
            var ex = await Assert.ThrowsAsync<AkriMqttException>(() => firstInvoke);
            Assert.Equal(AkriMqttErrorKind.MqttError, ex.Kind);
            Assert.False(ex.IsShallow);
            Assert.False(ex.IsRemote);
            Assert.Equal(new Guid(mock.MessagePublished.CorrelationData!), ex.CorrelationId);

            var secondInvoke = invoker.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } });
            // Invoker reconnects and receives response
            var response = new MqttApplicationMessage("clients/mockClient/command/someExecutor/mockCommand")
            {
                PayloadSegment = Encoding.UTF8.GetBytes("\"testPayload\""),
                PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                CorrelationData = mock.MessagePublished.CorrelationData,
            };

            response.AddUserProperty(AkriSystemProperties.Status, "200");

            await mock.SimulateNewMessage(response);

            var invokerResponse = await secondInvoke;
            Assert.Equal("testPayload", invokerResponse.Response);
        }

        [Fact]
        public async Task InvokerThrowsIfAccessedWhenDisposed()
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
            };

            await invoker.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.InvokeCommandAsync("someRequest", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } }));
        }

        [Fact]
        public async Task InvokerThrowsIfCancellationRequested()
        {
            var mock = new MockMqttPubSubClient("mockClient");
            await using var invoker = new InvokerStub(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
            };

            CancellationTokenSource cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() => invoker.InvokeCommandAsync("someRequest", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "someExecutor" } }, cancellationToken: cts.Token));
        }

        [Fact]
        public async Task InvokeCommand_RequestCarriesHighPriorityProperty()
        {
            // ADR 31: every mRPC request PUBLISH must be marked with the broker's high-priority
            // backpressure-bypass property. The broker keys off the property's presence alone, so
            // assert it is present exactly once rather than asserting its (empty) value.
            MockMqttPubSubClient mock = new("mockClient");
            await using InvokerStub stub = new(new ApplicationContext(), mock)
            {
                RequestTopicPattern = "command/{executorId}/mockCommand",
                ResponseTopicPrefix = "clients/mockClient",
            };

            using CancellationTokenSource cts = new();
            var invokeTask = stub.InvokeCommandAsync("req Payload", additionalTopicTokenMap: new Dictionary<string, string> { { "executorId", "stubServer" } }, cancellationToken: cts.Token);

            Assert.NotNull(mock.MessagePublished.UserProperties);
            Assert.Equal(1, mock.MessagePublished.UserProperties!.Count(p => p.Name == AkriSystemProperties.HighPriority));

            // We only care about the published request; tear the invocation down explicitly so the
            // task is observed rather than left dangling (dispose would otherwise cancel it unobserved).
            cts.Cancel();
            await Assert.ThrowsAsync<AkriMqttException>(() => invokeTask);
        }
    }
}
