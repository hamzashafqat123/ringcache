# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/RingCache.Core/RingCache.Core.csproj src/RingCache.Core/
COPY src/RingCache.Node/RingCache.Node.csproj src/RingCache.Node/
COPY src/RingCache.Source/RingCache.Source.csproj src/RingCache.Source/
RUN dotnet restore src/RingCache.Node/RingCache.Node.csproj && dotnet restore src/RingCache.Source/RingCache.Source.csproj
COPY src/RingCache.Core/ src/RingCache.Core/
COPY src/RingCache.Node/ src/RingCache.Node/
COPY src/RingCache.Source/ src/RingCache.Source/
RUN dotnet publish src/RingCache.Node/RingCache.Node.csproj -c Release -o /app/node --no-restore /p:UseAppHost=false \
 && dotnet publish src/RingCache.Source/RingCache.Source.csproj -c Release -o /app/source --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS source
WORKDIR /app
COPY --from=build /app/source .
USER app
ENTRYPOINT ["dotnet", "RingCache.Source.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS node
WORKDIR /app
COPY --from=build /app/node .
USER app
ENTRYPOINT ["dotnet", "RingCache.Node.dll"]
