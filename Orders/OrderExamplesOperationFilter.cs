using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

public sealed class OrderExamplesOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath?.TrimEnd('/');
        var method = context.ApiDescription.HttpMethod;

        if (path == "api/orders" && method == "POST")
        {
            SetRequestExample(operation, new OpenApiObject
            {
                ["resourceId"] = new OpenApiString("4287-R2"),
                ["quantity"] = new OpenApiInteger(3)
            });
            SetResponseExample(operation, "201", new OpenApiObject
            {
                ["id"] = new OpenApiString("d0000000-0000-0000-0000-000000000001"),
                ["resourceId"] = new OpenApiString("4287-R2"),
                ["quantity"] = new OpenApiInteger(3),
                ["status"] = new OpenApiString("active")
            });
            SetProblemExample(operation, "409", "Insufficient inventory capacity.");
            return;
        }

        if (path == "api/orders/{id}" && method == "GET")
        {
            SetResponseExample(operation, "200", new OpenApiObject
            {
                ["id"] = new OpenApiString("d0000000-0000-0000-0000-000000000001"),
                ["resourceId"] = new OpenApiString("4287-R2"),
                ["quantity"] = new OpenApiInteger(3),
                ["status"] = new OpenApiString("active")
            });
            return;
        }

        if (path == "api/orders/{id}" && method == "PUT")
        {
            SetRequestExample(operation, new OpenApiObject
            {
                ["resourceId"] = new OpenApiString("4287-R1"),
                ["quantity"] = new OpenApiInteger(4)
            });
            SetResponseExample(operation, "200", new OpenApiObject
            {
                ["id"] = new OpenApiString("d0000000-0000-0000-0000-000000000001"),
                ["resourceId"] = new OpenApiString("4287-R1"),
                ["quantity"] = new OpenApiInteger(4),
                ["status"] = new OpenApiString("active")
            });
            SetProblemExample(operation, "409", "Insufficient inventory capacity.");
        }
    }

    private static void SetRequestExample(OpenApiOperation operation, IOpenApiAny example)
    {
        if (operation.RequestBody?.Content.TryGetValue("application/json", out var mediaType) == true)
        {
            mediaType.Example = example;
        }
    }

    private static void SetResponseExample(OpenApiOperation operation, string statusCode, IOpenApiAny example)
    {
        if (operation.Responses.TryGetValue(statusCode, out var response)
            && response.Content.TryGetValue("application/json", out var mediaType))
        {
            mediaType.Example = example;
        }
    }

    private static void SetProblemExample(OpenApiOperation operation, string statusCode, string detail)
    {
        if (operation.Responses.TryGetValue(statusCode, out var response)
            && response.Content.TryGetValue("application/problem+json", out var mediaType))
        {
            mediaType.Example = new OpenApiObject
            {
                ["title"] = new OpenApiString("Conflict"),
                ["status"] = new OpenApiInteger(int.Parse(statusCode)),
                ["detail"] = new OpenApiString(detail)
            };
        }
    }
}
