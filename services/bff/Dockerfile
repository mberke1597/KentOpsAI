# KentOps BFF image. Build context = services/bff:  docker build -t kentops/bff:dev services/bff
# The same image runs the API (default) and the migrations Job (`--migrate`, see infra/platform/bff/migrations).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/ ./src/
RUN dotnet publish src/Kentops.Bff/Kentops.Bff.csproj -c Release -o /app/publish --no-self-contained -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true
# The aspnet base image ships the non-root user "app" (uid 1654).
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Kentops.Bff.dll"]
