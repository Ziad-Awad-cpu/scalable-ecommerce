FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Ecommerce.Contracts/Ecommerce.Contracts.csproj src/Ecommerce.Contracts/
COPY src/Notifications.Worker/Notifications.Worker.csproj src/Notifications.Worker/
RUN dotnet restore src/Notifications.Worker/Notifications.Worker.csproj
COPY src/Ecommerce.Contracts/ src/Ecommerce.Contracts/
COPY src/Notifications.Worker/ src/Notifications.Worker/
RUN dotnet publish src/Notifications.Worker/Notifications.Worker.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "Notifications.Worker.dll"]