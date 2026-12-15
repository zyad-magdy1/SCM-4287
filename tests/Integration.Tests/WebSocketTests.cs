using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Scm4287.Integration.Tests;

[Collection("Retail integration")]
[Trait("Category", "WebSocket")]
public sealed class WebSocketTests(RetailIntegrationFixture fixture)
{
    [Fact]
    public async Task One_connection_receives_create_update_and_cancel_events()
    {
        await fixture.ResetAsync();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {fixture.AdminToken}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await socket.ConnectAsync(fixture.WebSocketAddress, timeout.Token);

        await SendTextAsync(socket, "{\"action\":\"subscribe\",\"resourceId\":\"4287-R1\"}", timeout.Token);
        using var acknowledgement = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        Assert.Equal("ack", acknowledgement.RootElement.GetProperty("type").GetString());
        Assert.Equal("4287-R1", acknowledgement.RootElement.GetProperty("resourceId").GetString());

        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 1 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<OrderDto>()
            ?? throw new InvalidOperationException("Order response was empty.");

        using var createdEvent = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        AssertEvent(createdEvent, "4287-R1", "created", 4306);

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.AdminToken,
            new { resourceId = "4287-R1", quantity = 2 });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        using var updatedEvent = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        AssertEvent(updatedEvent, "4287-R1", "updated", 4305);

        using var deleteResponse = await fixture.SendAsync(
            HttpMethod.Delete,
            $"api/orders/{created.Id}",
            fixture.AdminToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        using var cancelledEvent = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        AssertEvent(cancelledEvent, "4287-R1", "cancelled", 4307);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Unknown_resource_subscription_returns_error_and_connection_remains_open()
    {
        await fixture.ResetAsync();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {fixture.AdminToken}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await socket.ConnectAsync(fixture.WebSocketAddress, timeout.Token);

        await SendTextAsync(socket, "{\"action\":\"subscribe\",\"resourceId\":\"unknown\"}", timeout.Token);
        using var error = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        Assert.Equal("error", error.RootElement.GetProperty("type").GetString());
        Assert.Equal("Unknown resourceId.", error.RootElement.GetProperty("message").GetString());
        Assert.Equal(WebSocketState.Open, socket.State);

        await SendTextAsync(socket, "{\"action\":\"subscribe\",\"resourceId\":\"4287-R1\"}", timeout.Token);
        using var acknowledgement = JsonDocument.Parse(await ReceiveTextAsync(socket, timeout.Token));
        Assert.Equal("ack", acknowledgement.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Moving_order_notifies_subscribers_of_both_resources()
    {
        await fixture.ResetAsync();
        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 3 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<OrderDto>()
            ?? throw new InvalidOperationException("Order response was empty.");

        using var oldResourceSocket = new ClientWebSocket();
        oldResourceSocket.Options.SetRequestHeader("Authorization", $"Bearer {fixture.AdminToken}");
        using var newResourceSocket = new ClientWebSocket();
        newResourceSocket.Options.SetRequestHeader("Authorization", $"Bearer {fixture.AdminToken}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await oldResourceSocket.ConnectAsync(fixture.WebSocketAddress, timeout.Token);
        await newResourceSocket.ConnectAsync(fixture.WebSocketAddress, timeout.Token);

        await SendTextAsync(oldResourceSocket, "{\"action\":\"subscribe\",\"resourceId\":\"4287-R1\"}", timeout.Token);
        await SendTextAsync(newResourceSocket, "{\"action\":\"subscribe\",\"resourceId\":\"4287-R2\"}", timeout.Token);
        using var oldAcknowledgement = JsonDocument.Parse(await ReceiveTextAsync(oldResourceSocket, timeout.Token));
        using var newAcknowledgement = JsonDocument.Parse(await ReceiveTextAsync(newResourceSocket, timeout.Token));
        Assert.Equal("ack", oldAcknowledgement.RootElement.GetProperty("type").GetString());
        Assert.Equal("ack", newAcknowledgement.RootElement.GetProperty("type").GetString());

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.AdminToken,
            new { resourceId = "4287-R2", quantity = 5 });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var releasedEvent = JsonDocument.Parse(await ReceiveTextAsync(oldResourceSocket, timeout.Token));
        using var reservedEvent = JsonDocument.Parse(await ReceiveTextAsync(newResourceSocket, timeout.Token));
        AssertEvent(releasedEvent, "4287-R1", "updated", 4307);
        AssertEvent(reservedEvent, "4287-R2", "updated", 4307);
        Assert.Equal(
            releasedEvent.RootElement.GetProperty("transactionId").GetString(),
            reservedEvent.RootElement.GetProperty("transactionId").GetString());
    }

    private static void AssertEvent(JsonDocument document, string resourceId, string eventType, int remaining)
    {
        var root = document.RootElement;
        Assert.True(Guid.TryParse(root.GetProperty("transactionId").GetString(), out _));
        Assert.Equal(resourceId, root.GetProperty("resourceId").GetString());
        Assert.Equal(eventType, root.GetProperty("eventType").GetString());
        Assert.Equal(remaining, root.GetProperty("remainingCapacity").GetInt32());
    }

    private static async Task SendTextAsync(ClientWebSocket socket, string value, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        await socket.SendAsync(
            new ArraySegment<byte>(bytes),
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken: cancellationToken);
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new WebSocketException("The server closed the WebSocket before sending the expected event.");
            }

            await message.WriteAsync(buffer.AsMemory(0, result.Count), cancellationToken);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.ToArray());
    }
}
