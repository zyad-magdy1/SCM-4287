using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Xml.Linq;
using Xunit;

namespace Scm4287.Integration.Tests;

[Collection("Retail integration")]
[Trait("Category", "Soap")]
public sealed class SoapTests(RetailIntegrationFixture fixture)
{
    [Fact]
    public async Task Soap_availability_reflects_a_rest_order()
    {
        await fixture.ResetAsync();
        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 7 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        _ = await createResponse.Content.ReadFromJsonAsync<OrderDto>()
            ?? throw new InvalidOperationException("Order response was empty.");

        using var response = await SendSoapRequestAsync("valid-request.xml");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("4287-R1", document.Descendants().Single(node => node.Name.LocalName == "resourceId").Value);
        Assert.Equal("4300", document.Descendants().Single(node => node.Name.LocalName == "remaining").Value);
    }

    [Fact]
    public async Task Unknown_soap_resource_returns_a_fault()
    {
        await fixture.ResetAsync();
        using var response = await SendSoapRequestAsync("unknown-resource-request.xml");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(document.Descendants(), node => node.Name.LocalName == "Fault");
    }

    private async Task<HttpResponseMessage> SendSoapRequestAsync(string fileName)
    {
        var requestXml = await File.ReadAllTextAsync(
            Path.Combine(fixture.RepositoryRoot, "Orders", "soap", fileName));
        using var request = new HttpRequestMessage(HttpMethod.Post, "soap");
        request.Headers.TryAddWithoutValidation("SOAPAction", "\"urn:scm4287:inventory/GetAvailability\"");
        request.Content = new StringContent(requestXml, Encoding.UTF8, "text/xml");
        return await fixture.Client.SendAsync(request);
    }
}
