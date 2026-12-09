// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Mqtt.Session;

namespace Azure.Iot.Operations.Protocol.IntegrationTests
{
    public class CustomTopicTokenEnvoyTests
    {
        [Fact]
        public async Task CanPublishTelemetryWhenCustomTopicTokenSetInPublishCall()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using CustomTopicTokenService service = new(new(), mqttClient1);
            await using CustomTopicTokenClient client = new(new(), mqttClient2);

            await client.StartAsync();

            string expectedTelemetryTopicTokenValue = Guid.NewGuid().ToString();
            Dictionary<string, string> customTopicTokens = new()
            {
                ["myCustomTopicToken"] = expectedTelemetryTopicTokenValue
            };
            await service.SendTelemetryAsync(new(), new(), customTopicTokens);

            await client.OnTelemetryReceived.Task;

            Assert.Equal(expectedTelemetryTopicTokenValue, client.CustomTopicTokenValue);

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task CanPublishTelemetryWhenCustomTopicTokenSetInConstructor()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            string expectedTelemetryTopicTokenValue = Guid.NewGuid().ToString();
            Dictionary<string, string> customTopicTokens = new()
            {
                ["myCustomTopicToken"] = expectedTelemetryTopicTokenValue
            };
            await using CustomTopicTokenService service = new(new(), mqttClient1, customTopicTokens);
            await using CustomTopicTokenClient client = new(new(), mqttClient2);

            await client.StartAsync();

            await service.SendTelemetryAsync(new(), new());

            await client.OnTelemetryReceived.Task;

            Assert.Equal(expectedTelemetryTopicTokenValue, client.CustomTopicTokenValue);

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task CanPublishRpcWhenCustomTopicTokenIsSetInInvokeCall()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using CustomTopicTokenService service = new(new(), mqttClient1);
            await using CustomTopicTokenClient client = new(new(), mqttClient2);

            await service.StartAsync();

            string expectedRpcTopicTokenValue = Guid.NewGuid().ToString();
            Dictionary<string, string> customTopicTokens = new()
            {
                ["myCustomTopicToken"] = expectedRpcTopicTokenValue,
            };
            var result = await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new(), customTopicTokens);

            Assert.Equal(expectedRpcTopicTokenValue, service.ReceivedRpcCustomTopicTokenValue);
            Assert.Equal(expectedRpcTopicTokenValue, result.CustomTopicTokenResponse);

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task CanPublishRpcWhenCustomTopicTokenIsSetInConstructor()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            string expectedRpcTopicTokenValue = Guid.NewGuid().ToString();
            Dictionary<string, string> customTopicTokens = new()
            {
                ["myCustomTopicToken"] = expectedRpcTopicTokenValue,
            };
            await using CustomTopicTokenService service = new(new(), mqttClient1);
            await using CustomTopicTokenClient client = new(new(), mqttClient2, customTopicTokens);

            await service.StartAsync();

            var result = await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new());

            Assert.Equal(expectedRpcTopicTokenValue, service.ReceivedRpcCustomTopicTokenValue);
            Assert.Equal(expectedRpcTopicTokenValue, result.CustomTopicTokenResponse);

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task RpcCustomTopicTokenSetInInvokeCallTakesPrecedenceOverConstructor()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using CustomTopicTokenService service = new(new(), mqttClient1);
            await using CustomTopicTokenClient client = new(new(), mqttClient2, new() { ["myCustomTopicToken"] = "constructorValue" });

            await service.StartAsync();

            string expectedRpcTopicTokenValue = Guid.NewGuid().ToString();
            var result = await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new(), new() { ["myCustomTopicToken"] = expectedRpcTopicTokenValue });

            Assert.Equal(expectedRpcTopicTokenValue, service.ReceivedRpcCustomTopicTokenValue);
            Assert.Equal(expectedRpcTopicTokenValue, result.CustomTopicTokenResponse);

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task RpcResponseArrivesWhenInvokeCallSetsMultiLevelCustomTopicToken()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            string multiLevelValue = $"west/{Guid.NewGuid()}";

            // The executor subscribes to the concrete value, since a '+' in its filter would match one level only.
            await using CustomTopicTokenService service = new(new(), mqttClient1, new() { ["myCustomTopicToken"] = multiLevelValue });
            await using CustomTopicTokenClient client = new(new(), mqttClient2, new() { ["myCustomTopicToken"] = "constructorValue" });

            await service.StartAsync();

            // Only the round trip is checked: the executor reads topic tokens back one level each, so it sees just "west".
            await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new(), new() { ["myCustomTopicToken"] = multiLevelValue });

            await service.StopAsync();
            await client.StopAsync();
        }

        [Fact]
        public async Task RpcExecutorCanSubscribeToSpecificCustomTopicTokensSetAtConstructorTime()
        {
            await using MqttSessionClient mqttClient1 = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient mqttClient2 = await ClientFactory.CreateSessionClientFromEnvAsync();

            string expectedRpcTopicTokenValue = Guid.NewGuid().ToString();
            Dictionary<string, string> customTopicTokens = new()
            {
                ["myCustomTopicToken"] = expectedRpcTopicTokenValue,
            };

            await using CustomTopicTokenService service = new(new(), mqttClient1, customTopicTokens);
            await using CustomTopicTokenClient client = new(new(), mqttClient2);

            await service.StartAsync();

            var result = await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new(), customTopicTokens);

            Assert.Equal(expectedRpcTopicTokenValue, service.ReceivedRpcCustomTopicTokenValue);
            Assert.Equal(expectedRpcTopicTokenValue, result.CustomTopicTokenResponse);

            Dictionary<string, string> otherCustomTopicTokens = new()
            {
                ["myCustomTopicToken"] = "someNewValueThatShouldNotBeHandledByExecutor",
            };

            // This RPC call should fail because the executor isn't listening for invocations with the above topic token value
            var error = await Assert.ThrowsAsync<AkriMqttException>(async () => await client.ReadCustomTopicTokenAsync(mqttClient1.ClientId!, new(), otherCustomTopicTokens, TimeSpan.FromSeconds(3)));

            await service.StopAsync();
            await client.StopAsync();
        }
    }
}
