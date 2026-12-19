FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Ecommerce.Contracts/Ecommerce.Contracts.csproj src/Ecommerce.Contracts/
COPY src/Orders.APi/Orders.Api.csproj src/Orders.APi/
RUN dotnet restore src/Orders.APi/Orders.Api.csproj
COPY src/Ecommerce.Contracts/ src/Ecommerce.Contracts/
COPY src/Orders.APi/ src/Orders.APi/
RUN dotnet publish src/Orders.APi/Orders.Api.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "Orders.Api.dll"]