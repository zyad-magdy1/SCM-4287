# SCM-4287 Retail

Phase 1 provides the InventoryService gRPC service, an OrderService client stub, two console clients, and focused xUnit tests.

## Assignment configuration

The root `assignment-config.json` is the source for:

- Assignment number: `4287`
- Project: `Retail`
- Initial capacity for `4287-R1`: `4307`
- Protected minimum for `4287-R1`: `2`
- Initial resource capacities: `4287-R1 = 4307`, `4287-R2 = 4312`, `4287-R3 = 4317`

InventoryService reads this file when it starts. Its gRPC address is configurable using `Grpc__Address` (default `http://0.0.0.0:50051`). OrderService's HTTP address uses `Orders__Address` (default `http://0.0.0.0:8000`); OrderService and both clients use `INVENTORY_URL` for the inventory gRPC address (default `http://localhost:50051`).

## Requirements

- .NET 10 SDK
- Git
- Docker, kind, and kubectl are needed only for the later deployment phase

Direct NuGet dependencies use pinned versions in the project files: Grpc.AspNetCore and Grpc.Net.Client `2.66.0`, Google.Protobuf `3.28.2`, Grpc.Tools `2.66.0`, xUnit `2.9.2`, xunit.runner.visualstudio `2.8.2`, and Microsoft.NET.Test.Sdk `17.12.0`.

## Build and test

From the repository root:

```powershell
dotnet restore Retail.sln
dotnet build Retail.sln --no-restore
dotnet test Retail.sln --no-build
```

## Run the gRPC service and clients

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

The in-memory inventory is protected by a lock. A rejected operation leaves its state unchanged. Reset restores the configured capacities and clears reservation and adjustment IDs.
