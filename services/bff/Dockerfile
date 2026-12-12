# KentOps BFF image. Build context = the REPOSITORY ROOT (docs/knowledge is outside services/bff):
#   docker build -f services/bff/Dockerfile -t kentops/bff:dev .
# The same image runs the API (default), the migrations Job (`--migrate`) and the knowledge seed (`--reindex`).
# Excluded from the root context by services/bff/Dockerfile.dockerignore (BuildKit reads it next to the Dockerfile).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY services/bff/global.json ./
COPY services/bff/src/ ./src/
RUN dotnet publish src/Kentops.Bff/Kentops.Bff.csproj -c Release -o /app/publish --no-self-contained -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish ./
# Knowledge corpus (Knowledge:Path defaults to /app/knowledge). Read by --reindex and POST /internal/knowledge/reindex.
COPY docs/knowledge/ /app/knowledge/
# Real coordinates for GET /bff/map/features (same files the web bundles; Map:GeoPath defaults to /app/geo).
COPY web/src/data/geo/ /app/geo/
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true
# The aspnet base image ships the non-root user "app" (uid 1654).
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Kentops.Bff.dll"]
