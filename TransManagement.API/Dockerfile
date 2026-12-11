FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY global.json ./
COPY TransManagement.Domain/TransManagement.Domain.csproj TransManagement.Domain/
COPY TransManagement.Application/TransManagement.Application.csproj TransManagement.Application/
COPY TransManagement.Infrastructure/TransManagement.Infrastructure.csproj TransManagement.Infrastructure/
COPY TransManagement.API/TransManagement.API.csproj TransManagement.API/

RUN dotnet restore TransManagement.API/TransManagement.API.csproj

COPY TransManagement.Domain/ TransManagement.Domain/
COPY TransManagement.Application/ TransManagement.Application/
COPY TransManagement.Infrastructure/ TransManagement.Infrastructure/
COPY TransManagement.API/ TransManagement.API/

RUN dotnet publish TransManagement.API/TransManagement.API.csproj \
    -c Release \
    -o /app/publish \
    /p:UseAppHost=false \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/.keys \
    && chown -R $APP_UID:$APP_UID /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080
USER $APP_UID

HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=5 \
    CMD curl -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "TransManagement.API.dll"]
