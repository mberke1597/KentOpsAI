# Build context: apps/stub-odeme (docker build -t kentops/stub-odeme:dev apps/stub-odeme)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json StubOdeme.sln ./
COPY src/StubOdeme/StubOdeme.csproj src/StubOdeme/
RUN dotnet restore src/StubOdeme/StubOdeme.csproj
COPY src/ src/
RUN dotnet publish src/StubOdeme/StubOdeme.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true
COPY --from=build /app/publish .
# The aspnet image ships a non-root user "app" (uid 1654).
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "StubOdeme.dll"]
