using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using Xunit;

namespace Scm4287.Integration.Tests;

[Collection("Retail integration")]
[Trait("Category", "Security")]
public sealed class SecurityTests(RetailIntegrationFixture fixture)
{
    [Fact]
    public async Task Missing_token_is_rejected()
    {
        using var response = await fixture.SendAsync(HttpMethod.Get, "health", token: null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("invalid-signature")]
    [InlineData("expired")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-audience")]
    public async Task Invalid_token_variants_are_rejected(string tokenKind)
    {
        var token = tokenKind switch
        {
            "malformed" => "not.a.valid-token",
            "invalid-signature" => fixture.CreateToken(
                "user",
                signingSecret: "different-test-signing-key-with-32-bytes"),
            "expired" => fixture.CreateToken(
                "user",
                expiresAt: DateTimeOffset.UtcNow.AddMinutes(-2),
                issuedAt: DateTimeOffset.UtcNow.AddMinutes(-5)),
            "wrong-issuer" => fixture.CreateToken("user", issuer: "wrong-issuer"),
            "wrong-audience" => fixture.CreateToken("user", audience: "wrong-audience"),
            _ => throw new ArgumentOutOfRangeException(nameof(tokenKind), tokenKind, "Unknown token kind.")
        };

        using var response = await fixture.SendAsync(HttpMethod.Get, "health", token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Non_admin_is_forbidden_from_update_delete_and_reset_without_state_changes()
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

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 4 });
        using var deleteResponse = await fixture.SendAsync(
            HttpMethod.Delete,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        using var resetResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/reset",
            fixture.UserToken);

        Assert.Equal(HttpStatusCode.Forbidden, updateResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, deleteResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, resetResponse.StatusCode);

        using var getResponse = await fixture.SendAsync(
            HttpMethod.Get,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        Assert.Equal(created, await getResponse.Content.ReadFromJsonAsync<OrderDto>());
        Assert.Equal(4304, (await fixture.GetAvailabilityAsync()).Remaining);
    }

    [Fact]
    public async Task WebSocket_handshake_rejects_a_missing_token()
    {
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(
            () => socket.ConnectAsync(fixture.WebSocketAddress, CancellationToken.None));
    }
}
