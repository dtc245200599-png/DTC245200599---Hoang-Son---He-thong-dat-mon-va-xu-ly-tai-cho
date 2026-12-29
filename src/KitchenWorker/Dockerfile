FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY src/Shared.Contracts/Shared.Contracts.csproj src/Shared.Contracts/
COPY src/KitchenWorker/KitchenWorker.csproj src/KitchenWorker/
RUN dotnet restore src/KitchenWorker/KitchenWorker.csproj
COPY src/Shared.Contracts/ src/Shared.Contracts/
COPY src/KitchenWorker/ src/KitchenWorker/
RUN dotnet publish src/KitchenWorker/KitchenWorker.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "KitchenWorker.dll"]
