using CoreWCF;
using Grpc.Core;
using Scm4287.Contracts;

[ServiceContract(Namespace = "urn:scm4287:inventory")]
public interface IAvailabilitySoapService
{
    [OperationContract(
        Name = "GetAvailability",
        Action = "urn:scm4287:inventory/GetAvailability",
        ReplyAction = "urn:scm4287:inventory/GetAvailabilityResponse")]
    Task<AvailabilitySoapResponse> GetAvailabilityAsync(AvailabilitySoapRequest request);
}

[MessageContract(
    IsWrapped = true,
    WrapperName = "GetAvailability",
    WrapperNamespace = "urn:scm4287:inventory")]
public sealed class AvailabilitySoapRequest
{
    [MessageBodyMember(Name = "resourceId", Namespace = "urn:scm4287:inventory", Order = 1)]
    public string ResourceId { get; set; } = string.Empty;
}

[MessageContract(
    IsWrapped = true,
    WrapperName = "GetAvailabilityResponse",
    WrapperNamespace = "urn:scm4287:inventory")]
public sealed class AvailabilitySoapResponse
{
    [MessageBodyMember(Name = "resourceId", Namespace = "urn:scm4287:inventory", Order = 1)]
    public string ResourceId { get; set; } = string.Empty;

    [MessageBodyMember(Name = "remaining", Namespace = "urn:scm4287:inventory", Order = 2)]
    public int Remaining { get; set; }
}

[ServiceBehavior(IncludeExceptionDetailInFaults = false)]
public sealed class AvailabilitySoapService(InventoryApi.InventoryApiClient inventory) : IAvailabilitySoapService
{
    public async Task<AvailabilitySoapResponse> GetAvailabilityAsync(AvailabilitySoapRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ResourceId))
        {
            throw new FaultException("Resource ID is required.");
        }

        try
        {
            var stock = await inventory.GetAvailabilityAsync(
                new AvailabilityRequest { ResourceId = request.ResourceId },
                deadline: DateTime.UtcNow.AddSeconds(2));

            return new AvailabilitySoapResponse
            {
                ResourceId = stock.ResourceId,
                Remaining = stock.Remaining
            };
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
        {
            throw new FaultException("Unknown resource ID.");
        }
        catch (RpcException)
        {
            throw new FaultException("InventoryService is unavailable.");
        }
    }
}
