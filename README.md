# SCM-4287 Retail

Phases 1–5 provide the InventoryService gRPC service, OrderService REST CRUD, SOAP availability, WebSocket notifications, JWT security, console clients, and focused xUnit tests.

## Assignment configuration

The root `assignment-config.json` is the source for:

- Assignment number: `4287`
- Project: `Retail`
- Initial capacity for `4287-R1`: `4307`
- Protected minimum for `4287-R1`: `2`
- Initial resource capacities: `4287-R1 = 4307`, `4287-R2 = 4312`, `4287-R3 = 4317`

InventoryService reads this file when it starts. Its gRPC address is configurable using `Grpc__Address` (default `http://0.0.0.0:50051`). OrderService's HTTP address uses `Orders__Address` (default `http://0.0.0.0:8000`); OrderService and its clients use `INVENTORY_URL` for the inventory gRPC address (default `http://localhost:50051`).

## Requirements

- .NET 10 SDK
- Git
- Docker, kind, and kubectl are needed only for the later deployment phase

Direct NuGet dependencies use pinned versions in the project files: Grpc.AspNetCore and Grpc.Net.Client `2.66.0`, Google.Protobuf `3.28.2`, Grpc.Tools `2.66.0`, Microsoft.AspNetCore.Authentication.JwtBearer `8.0.11`, Swashbuckle.AspNetCore `6.9.0`, CoreWCF.Http and CoreWCF.Primitives `1.9.2`, Microsoft.Bcl.Cryptography `10.0.16`, xUnit `2.9.2`, xunit.runner.visualstudio `2.8.2`, and Microsoft.NET.Test.Sdk `17.12.0`.

## Build and test

From the repository root:

```powershell
dotnet restore Retail.sln
dotnet build Retail.sln --no-restore
dotnet test Retail.sln --no-build
```

## Run the services and clients

Start InventoryService in one terminal:

```powershell
dotnet run --project Inventory/Inventory.csproj
```

Use another terminal to read availability, apply an adjustment, or reset inventory:

```powershell
dotnet run --project Clients/InventoryClient/InventoryClient.csproj -- get 4287-R1
dotnet run --project Clients/InventoryClient/InventoryClient.csproj -- adjust 4287-R2 -1 demo-adjustment
dotnet run --project Clients/InventoryClient/InventoryClient.csproj -- reset
```

OrderClient demonstrates reservations and exactly-once release by reservation ID:

```powershell
dotnet run --project Clients/OrderClient/OrderClient.csproj -- reserve 4287-R2 3 demo-order
dotnet run --project Clients/OrderClient/OrderClient.csproj -- release demo-order
```

Start OrderService in another terminal after InventoryService is running:

```powershell
$env:JWT_SECRET = "local-development-only-secret-value-32-bytes-minimum"
$env:INVENTORY_URL = "http://localhost:50051"
dotnet run --project Orders/Orders.csproj
```

REST endpoints:

- `POST /api/orders` creates an order (`201`) for any authenticated user, with invalid input (`400`), unknown resources (`404`), capacity conflicts (`409`), and unavailable inventory (`503`).
- `GET /api/orders/{id}` returns an order (`200`) or `404` for any authenticated user.
- `PUT /api/orders/{id}` updates resource and quantity for admins (`200`), returning `400`, `404`, `409`, or `503` as appropriate.
- `DELETE /api/orders/{id}` cancels and releases stock once for admins (`204`); missing orders return `404` and repeat cancellation returns `409`.
- `POST /api/reset` resets inventory and clears all orders; admins only (`204`).

The request examples are in `Orders/Orders.http`. Swagger UI is available at `/swagger`, and the exported OpenAPI document is `Orders/openapi.json`. The OrderService gRPC calls use a two-second deadline; updates that touch two resources compensate the first inventory change if the second fails. A failed compensation is logged and returned as `503` for reconciliation.

All REST endpoints require a signed JWT. Creating and reading orders require any valid token; updating, deleting, and resetting require the `admin` role. `JWT_SECRET` must be supplied through the environment and contain at least 32 UTF-8 bytes.

Generate short-lived local tokens for the dummy `admin` and `user` accounts:

```powershell
$env:JWT_SECRET = "local-development-only-secret-value-32-bytes-minimum"
$env:ADMIN_TOKEN = & .\tools\New-DemoToken.ps1 -User admin
$env:USER_TOKEN = & .\tools\New-DemoToken.ps1 -User user
$env:WS_TOKEN = $env:ADMIN_TOKEN
```

`POST /api/reset` resets inventory through gRPC and clears all orders; it is admin-only. WebSocket handshakes also require a bearer JWT. SOAP and gRPC remain internal: the Kubernetes Services are `ClusterIP`, and Docker Compose binds OrderService to `127.0.0.1`. Use port-forwarding for local SOAP/gRPC checks; never commit a real signing key or token.

```powershell
kubectl -n scm-4287 port-forward svc/orders 8000:8000
kubectl -n scm-4287 port-forward svc/inventory 50051:50051
```

## SOAP availability

OrderService exposes SOAP 1.1 `GetAvailability(resourceId)` at `POST /soap`. CoreWCF generates the WSDL at `/soap?wsdl` (also available through `/soap/wsdl`); this runtime WSDL is the contract source. The operation reads through InventoryService gRPC, and an unknown resource returns a SOAP Fault. XML request examples are in `Orders/soap/`.

With both services running, the SOAP console client creates an order through REST, verifies that SOAP availability reflects the reduced capacity, sends an unknown-resource request, and cancels the order:

```powershell
dotnet run --project Clients/SoapClient/SoapClient.csproj
```

## WebSocket notifications

The persistent WebSocket endpoint is `/ws`. Connect with a bearer JWT in the handshake's `Authorization` header, then send `{"action":"subscribe","resourceId":"4287-R1"}`. The server acknowledges valid resources with JSON and returns a JSON validation error for malformed requests or unknown resources. Each successful create, update, or cancel sends `transactionId`, `resourceId`, `eventType`, and `remainingCapacity` to subscribers of every affected resource.

Set `WS_TOKEN` to a valid OrderService JWT (the commands above use the local admin token) and run the console demo while both services are running. It keeps one connection open while it creates, updates, and cancels an order:

```powershell
dotnet run --project Clients/WebSocketClient/WebSocketClient.csproj
```

The in-memory inventory is protected by a lock. A rejected operation leaves its state unchanged. Reset restores the configured capacities and clears reservation and adjustment IDs.
