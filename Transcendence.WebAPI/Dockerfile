FROM mcr.microsoft.com/dotnet/aspnet:11.0.1@sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Transcendence.WebAPI/Transcendence.WebAPI.csproj", "Transcendence.WebAPI/"]
COPY ["Transcendence.Data/Transcendence.Data.csproj", "Transcendence.Data/"]
COPY ["Transcendence.Service.Core/Transcendence.Service.Core.csproj", "Transcendence.Service.Core/"]
RUN dotnet restore "Transcendence.WebAPI/Transcendence.WebAPI.csproj"
COPY . .
WORKDIR "/src/Transcendence.WebAPI"
RUN dotnet build "Transcendence.WebAPI.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "Transcendence.WebAPI.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
ARG SOURCE_REVISION=unknown
ENV TRN_RELEASE_SHA=$SOURCE_REVISION
# curl is needed for the container HEALTHCHECK (aspnet image ships without it).
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
USER $APP_UID
WORKDIR /app
COPY --from=publish /app/publish .
# Readiness healthcheck travels with the image, so it applies in prod without editing the
# deployment compose; poll-deploy gates every rollout on it. /health/ready verifies Postgres + Redis.
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 \
    CMD curl -fsS http://localhost:8080/health/ready || exit 1
ENTRYPOINT ["dotnet", "Transcendence.WebAPI.dll"]
