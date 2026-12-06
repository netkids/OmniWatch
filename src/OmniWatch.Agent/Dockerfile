# Multi-arch lightweight field agent container (linux/amd64 + linux/arm64)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/OmniWatch.Tunnel/ src/OmniWatch.Tunnel/
COPY src/OmniWatch.Agent/ src/OmniWatch.Agent/
RUN dotnet publish src/OmniWatch.Agent/OmniWatch.Agent.csproj -c Release -o /app/publish --no-self-contained

FROM mcr.microsoft.com/dotnet/runtime:10.0-alpine
WORKDIR /app
COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "OmniWatch.Agent.dll"]
