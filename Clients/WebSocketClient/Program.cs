using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

const string resourceId = "4287-R1";
var ordersAddress = Environment.GetEnvironmentVariable("ORDERS_URL") ?? "http://localhost:8000";
var token = Environment.GetEnvironmentVariable("WS_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("Set WS_TOKEN to a valid OrderService JWT.");
    return 2;
}

var baseAddress = new Uri(ordersAddress.EndsWith('/') ? ordersAddress : $"{ordersAddress}/");
var webSocketUri = new UriBuilder(baseAddress)
{
    Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
    Path = "/ws"
}.Uri;

using var socket = new ClientWebSocket();
socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
using var httpClient = new HttpClient { BaseAddress = baseAddress };
httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
await socket.ConnectAsync(webSocketUri, CancellationToken.None);
await SendJsonAsync(socket, new { action = "subscribe", resourceId });

using (var acknowledgement = await ReceiveJsonAsync(socket))
{
    var root = acknowledgement.RootElement;
    if (root.GetProperty("type").GetString() != "ack"
        || root.GetProperty("resourceId").GetString() != resourceId)
    {
        Console.Error.WriteLine($"Subscription failed: {root}");
        return 1;
    }

    Console.WriteLine($"Subscribed to {resourceId} on one open WebSocket connection.");
}

string? orderId = null;
try
{
    using var createResponse = await httpClient.PostAsJsonAsync(
        "api/orders",
        new { resourceId, quantity = 1 });
    await EnsureStatusAsync(createResponse, HttpStatusCode.Created, "Create order");
    using (var orderDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
    {
        orderId = orderDocument.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidDataException("OrderService returned an order without an ID.");
    }

    await ReceiveEventAsync(socket, resourceId, "created");

    using var updateResponse = await httpClient.PutAsJsonAsync(
        $"api/orders/{orderId}",
        new { resourceId, quantity = 2 });
    await EnsureStatusAsync(updateResponse, HttpStatusCode.OK, "Update order");
    await ReceiveEventAsync(socket, resourceId, "updated");

    using var deleteResponse = await httpClient.DeleteAsync($"api/orders/{orderId}");
    await EnsureStatusAsync(deleteResponse, HttpStatusCode.NoContent, "Cancel order");
    orderId = null;
    await ReceiveEventAsync(socket, resourceId, "cancelled");
    return 0;
}
finally
{
    if (orderId is not null)
    {
        using var cleanupResponse = await httpClient.DeleteAsync($"api/orders/{orderId}");
        if (cleanupResponse.StatusCode != HttpStatusCode.NoContent)
        {
            Console.Error.WriteLine($"Order cleanup failed: HTTP {(int)cleanupResponse.StatusCode}");
        }
    }
}

static async Task SendJsonAsync(ClientWebSocket socket, object value)
{
    var payload = JsonSerializer.SerializeToUtf8Bytes(value);
    await socket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
}

static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket socket)
{
    const int maximumMessageSize = 4096;
    var buffer = new byte[1024];
    using var message = new MemoryStream();
    WebSocketReceiveResult result;

    do
    {
        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            throw new WebSocketException("OrderService closed the WebSocket connection.");
        }

        if (result.MessageType != WebSocketMessageType.Text)
        {
            throw new InvalidDataException("OrderService returned a non-text WebSocket message.");
        }

        if (message.Length + result.Count > maximumMessageSize)
        {
            throw new InvalidDataException("OrderService returned an oversized WebSocket message.");
        }

        message.Write(buffer, 0, result.Count);
    }
    while (!result.EndOfMessage);

    return JsonDocument.Parse(message.ToArray());
}

static async Task ReceiveEventAsync(ClientWebSocket socket, string expectedResourceId, string expectedEventType)
{
    using var message = await ReceiveJsonAsync(socket);
    var root = message.RootElement;
    var transactionId = root.GetProperty("transactionId").GetString();
    var resourceId = root.GetProperty("resourceId").GetString();
    var eventType = root.GetProperty("eventType").GetString();
    var remainingCapacity = root.GetProperty("remainingCapacity").GetInt32();

    if (string.IsNullOrWhiteSpace(transactionId)
        || resourceId != expectedResourceId
        || eventType != expectedEventType)
    {
        throw new InvalidDataException($"Unexpected WebSocket event: {root}");
    }

    Console.WriteLine(
        $"Event {eventType}: transactionId={transactionId}, resourceId={resourceId}, remainingCapacity={remainingCapacity}");
}

static async Task EnsureStatusAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string operation)
{
    if (response.StatusCode != expectedStatus)
    {
        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException($"{operation} returned HTTP {(int)response.StatusCode}: {body}");
    }
}
