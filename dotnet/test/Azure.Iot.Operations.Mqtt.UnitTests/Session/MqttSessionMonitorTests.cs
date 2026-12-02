// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Mqtt.Session;
using Azure.Iot.Operations.Mqtt.Session.Exceptions;
using Azure.Iot.Operations.Protocol;
using Azure.Iot.Operations.Protocol.Connection;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.UnitTests;
using MQTTnet.Exceptions;

namespace Azure.Iot.Operations.Mqtt.UnitTests.Session
{
    public class MqttSessionMonitorTests
    {
        [Fact]
        public async Task MqttSessionClient_IsAnMqttSessionMonitor()
        {
            using MockMqttClient mockClient = new();
            await using MqttSessionClient sessionClient = new(mockClient);

            Assert.IsAssignableFrom<IMqttSessionMonitor>(sessionClient);
        }

        [Fact]
        public async Task MqttSessionClient_RaisesSessionLostThroughMonitorInterface()
        {
            using MockMqttClient mockClient = new();
            await using MqttSessionClient sessionClient = new(mockClient);
            try
            {
                await sessionClient.ConnectAsync(GetClientOptions());

                IMqttSessionMonitor monitor = sessionClient;
                TaskCompletionSource<MqttClientDisconnectedEventArgs> sessionLostTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task OnSessionLost(MqttClientDisconnectedEventArgs args)
                {
                    sessionLostTcs.TrySetResult(args);
                    return Task.CompletedTask;
                }

                monitor.SessionLostAsync += OnSessionLost;

                // The reconnection succeeds, but the broker no longer holds the session.
                mockClient.OnConnectAttempt += (args) =>
                    Task.FromResult(MQTTnet.MqttClientConnectResultFactory.Create(MockMqttClient.SuccessfulInitialConnAck, MQTTnet.Formatter.MqttProtocolVersion.V500));

                await mockClient.SimulateServerInitiatedDisconnectAsync(new MqttCommunicationException("some disconnect"));

                MqttClientDisconnectedEventArgs sessionLostArgs = await sessionLostTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.IsType<MqttSessionExpiredException>(sessionLostArgs.Exception);

                monitor.SessionLostAsync -= OnSessionLost;
            }
            finally
            {
                await sessionClient.DisconnectAsync();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MqttSessionClient_FaultySessionLostSubscriberDoesNotBlockOthersOrQueuedRequests(bool throwSynchronously)
        {
            using MockMqttClient mockClient = new();
            await using MqttSessionClient sessionClient = new(mockClient);
            try
            {
                TaskCompletionSource disconnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                sessionClient.DisconnectedAsync += (args) =>
                {
                    disconnectedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                await sessionClient.ConnectAsync(GetClientOptions());

                int faultySubscriberCalls = 0;
                sessionClient.SessionLostAsync += (args) =>
                {
                    Interlocked.Increment(ref faultySubscriberCalls);
                    return throwSynchronously
                        ? throw new InvalidOperationException("subscriber threw")
                        : FaultAsync();
                };

                TaskCompletionSource<MqttClientDisconnectedEventArgs> secondSubscriberTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                sessionClient.SessionLostAsync += (args) =>
                {
                    secondSubscriberTcs.TrySetResult(args);
                    return Task.CompletedTask;
                };

                TaskCompletionSource requestEnqueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
                mockClient.OnConnectAttempt += async (args) =>
                {
                    // Let the reconnection succeed without the session only once the publish has been queued.
                    await requestEnqueued.Task;
                    return MQTTnet.MqttClientConnectResultFactory.Create(MockMqttClient.SuccessfulInitialConnAck, MQTTnet.Formatter.MqttProtocolVersion.V500);
                };

                await mockClient.SimulateServerInitiatedDisconnectAsync(new MqttCommunicationException("some disconnect"));
                await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));

                Task<MqttClientPublishResult> publishTask = sessionClient.PublishAsync(new MqttApplicationMessage("someTopic"));
                requestEnqueued.TrySetResult();

                MqttClientDisconnectedEventArgs sessionLostArgs = await secondSubscriberTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.IsType<MqttSessionExpiredException>(sessionLostArgs.Exception);
                Assert.Equal(1, Volatile.Read(ref faultySubscriberCalls));

                await Assert.ThrowsAsync<MqttSessionExpiredException>(() => publishTask.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                await sessionClient.DisconnectAsync();
            }

            static async Task FaultAsync()
            {
                await Task.Yield();
                throw new InvalidOperationException("subscriber faulted");
            }
        }

        [Fact]
        public async Task MqttSessionClient_RaisesSessionLostOnceWhenExplicitlyClosed()
        {
            using MockMqttClient mockClient = new();
            await using MqttSessionClient sessionClient = new(mockClient);
            await sessionClient.ConnectAsync(GetClientOptions());

            int sessionLostCount = 0;
            IMqttSessionMonitor monitor = sessionClient;
            monitor.SessionLostAsync += (args) =>
            {
                Interlocked.Increment(ref sessionLostCount);
                return Task.CompletedTask;
            };

            await sessionClient.DisconnectAsync();

            Assert.Equal(1, Volatile.Read(ref sessionLostCount));
        }

        private static MqttClientOptions GetClientOptions() =>
            new(new MqttConnectionSettings("someHostname", "someClientId"))
            {
                CleanSession = true,
                SessionExpiryInterval = 10,
            };
    }
}
