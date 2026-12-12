# Build context is the REPO ROOT:
#   docker build -f services/model-gateway/Dockerfile -t kentops/model-gateway:dev .
# The PII pattern file is shared with the agents and is copied from contracts/ at build time.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY services/model-gateway/global.json ./
COPY services/model-gateway/src/Kentops.ModelGateway/ ./src/Kentops.ModelGateway/
RUN dotnet publish src/Kentops.ModelGateway/Kentops.ModelGateway.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out ./
COPY contracts/pii-patterns.yaml /app/contracts/pii-patterns.yaml
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
# The aspnet image ships the non-root user "app" (UID 1654).
USER app
ENTRYPOINT ["dotnet", "Kentops.ModelGateway.dll"]
