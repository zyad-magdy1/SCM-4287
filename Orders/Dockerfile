FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish Orders/Orders.csproj -c Release -o /out
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
COPY Orders/inventory.wsdl .
EXPOSE 8000
ENTRYPOINT ["dotnet","Orders.dll"]
