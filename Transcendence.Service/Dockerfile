FROM mcr.microsoft.com/dotnet/runtime:11.0.1@sha256:2aab48e9619381d996363a9cdfc23d7f3b3c33a4d86f79e8c5c5b9be716ed7ab AS base
USER $APP_UID
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Transcendence.Service/Transcendence.Service.csproj", "Transcendence.Service/"]
COPY ["Transcendence.Service.Core/Transcendence.Service.Core.csproj", "Transcendence.Service.Core/"]
COPY ["Transcendence.Analytics.Columnar/Transcendence.Analytics.Columnar.csproj", "Transcendence.Analytics.Columnar/"]
COPY ["Transcendence.Data/Transcendence.Data.csproj", "Transcendence.Data/"]
RUN dotnet restore "Transcendence.Service/Transcendence.Service.csproj"
COPY . .
WORKDIR "/src/Transcendence.Service"
RUN dotnet build "Transcendence.Service.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
RUN case "$TARGETARCH" in amd64) rid=linux-x64;; arm64) rid=linux-arm64;; *) exit 1;; esac && \
    dotnet publish "Transcendence.Service.csproj" -c $BUILD_CONFIGURATION -r "$rid" --self-contained false -o /app/publish /p:UseAppHost=false

FROM base AS final
ARG SOURCE_REVISION=unknown
ENV TRN_RELEASE_SHA=$SOURCE_REVISION
WORKDIR /app
COPY --from=publish /app/publish .
# Liveness: the worker publishes the last job-progress timestamp to /tmp/worker-heartbeat. Mark the container
# unhealthy when that file is missing or older than 10 min (the in-process watchdog exits on the
# same condition to trigger a restart; this gives docker ps / monitoring visibility). coreutils only.
HEALTHCHECK --interval=60s --timeout=10s --start-period=240s --retries=3 \
    CMD test -f /tmp/worker-heartbeat && test $(( $(date +%s) - $(stat -c %Y /tmp/worker-heartbeat) )) -lt 600
ENTRYPOINT ["dotnet", "Transcendence.Service.dll"]
