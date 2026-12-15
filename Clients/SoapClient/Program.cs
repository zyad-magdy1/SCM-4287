using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var ordersAddress = Environment.GetEnvironmentVariable("ORDERS_URL") ?? "http://localhost:8000";
var adminToken = Environment.GetEnvironmentVariable("ADMIN_TOKEN");
if (string.IsNullOrWhiteSpace(adminToken))
{
    Console.Error.WriteLine("Set ADMIN_TOKEN to a valid OrderService JWT.");
    return 2;
}

var baseAddress = new Uri(ordersAddress.EndsWith('/') ? ordersAddress : $"{ordersAddress}/");
var validRequest = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "soap", "valid-request.xml"));
var faultRequest = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "soap", "unknown-resource-request.xml"));

using var client = new HttpClient { BaseAddress = baseAddress };
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
var initialAvailability = await SendSoapAsync(client, validRequest);
if (initialAvailability.StatusCode != HttpStatusCode.OK)
{
    Console.Error.WriteLine($"Initial SOAP request failed: {(int)initialAvailability.StatusCode}");
    Console.Error.WriteLine(initialAvailability.Body);
    return 1;
}

var initialRemaining = ReadRemaining(initialAvailability.Body);
using var createContent = new StringContent(
    JsonSerializer.Serialize(new { resourceId = "4287-R1", quantity = 1 }),
    Encoding.UTF8,
    "application/json");
using var createResponse = await client.PostAsync("api/orders", createContent);

if (createResponse.StatusCode != HttpStatusCode.Created)
{
    Console.Error.WriteLine($"REST order creation failed: {(int)createResponse.StatusCode}");
    Console.Error.WriteLine(await createResponse.Content.ReadAsStringAsync());
    return 1;
}

var orderBody = await createResponse.Content.ReadAsStringAsync();
using var orderDocument = JsonDocument.Parse(orderBody);
var orderId = orderDocument.RootElement.GetProperty("id").GetString()
    ?? throw new InvalidOperationException("OrderService returned an order without an ID.");

try
{
    var validResponse = await SendSoapAsync(client, validRequest);
    var remainingAfterOrder = ReadRemaining(validResponse.Body);
    Console.WriteLine($"REST POST /api/orders => HTTP {(int)createResponse.StatusCode}; order {orderId}");
    Console.WriteLine($"SOAP GetAvailability before REST order: {initialRemaining}");
    Console.WriteLine($"SOAP GetAvailability after REST order: {(int)validResponse.StatusCode}; remaining {remainingAfterOrder}");
    Console.WriteLine(validResponse.Body);

    if (validResponse.StatusCode != HttpStatusCode.OK || remainingAfterOrder != initialRemaining - 1)
    {
        Console.Error.WriteLine("SOAP availability did not reflect the REST-created order.");
        return 1;
    }

    var faultResponse = await SendSoapAsync(client, faultRequest);
    var faultDocument = XDocument.Parse(faultResponse.Body);
    var containsFault = faultDocument.Descendants().Any(element => element.Name.LocalName == "Fault");
    Console.WriteLine($"SOAP unknown-resource request => HTTP {(int)faultResponse.StatusCode}; SOAP Fault: {containsFault}");
    Console.WriteLine(faultResponse.Body);

    return faultResponse.StatusCode == HttpStatusCode.InternalServerError && containsFault ? 0 : 1;
}
finally
{
    using var deleteResponse = await client.DeleteAsync($"api/orders/{orderId}");
    if (deleteResponse.StatusCode != HttpStatusCode.NoContent)
    {
        Console.Error.WriteLine($"Order cleanup failed: {(int)deleteResponse.StatusCode}");
    }
}

static async Task<(HttpStatusCode StatusCode, string Body)> SendSoapAsync(HttpClient client, string xml)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "soap")
    {
        Content = new StringContent(xml, Encoding.UTF8, "text/xml")
    };
    request.Headers.Add("SOAPAction", "\"urn:scm4287:inventory/GetAvailability\"");

    using var response = await client.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    return (response.StatusCode, body);
}

static int ReadRemaining(string xml)
{
    var document = XDocument.Parse(xml);
    var remaining = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "remaining")
        ?? throw new InvalidDataException("SOAP response did not contain a remaining value.");
    return int.Parse(remaining.Value);
}
