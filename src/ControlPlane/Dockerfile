# syntax=docker/dockerfile:1

# ==============================================================================
# ControlPlane container image (T3.4).
# Build from repository root:
#   docker build -f src/ControlPlane/Dockerfile -t agents-platform/control-plane:local .
# ==============================================================================

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src

COPY src/Shared/Shared.csproj src/Shared/
COPY src/ControlPlane/ControlPlane.csproj src/ControlPlane/
RUN dotnet restore src/ControlPlane/ControlPlane.csproj

COPY src/Shared/ src/Shared/
COPY src/ControlPlane/ src/ControlPlane/
RUN dotnet publish src/ControlPlane/ControlPlane.csproj \
    -c Release \
    -o /out \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime

ARG CP_UID=10002
ARG CP_GID=10002

RUN groupadd --gid "${CP_GID}" controlplane \
    && useradd --uid "${CP_UID}" --gid "${CP_GID}" --home-dir /home/controlplane --create-home --shell /usr/sbin/nologin controlplane \
    && mkdir -p /app \
    && chown -R "${CP_UID}:${CP_GID}" /home/controlplane

COPY --from=build --chown=0:0 /out /app

ENV ASPNETCORE_URLS=http://+:8080;http://+:8081 \
    HOME=/tmp \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_NOLOGO=1

WORKDIR /app
EXPOSE 8080 8081

USER ${CP_UID}:${CP_GID}

ENTRYPOINT ["dotnet", "/app/ControlPlane.dll"]
