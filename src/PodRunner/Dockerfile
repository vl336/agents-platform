# syntax=docker/dockerfile:1

# ==============================================================================
# Base sandbox image for agents-platform PodRunner (T2.4).
# Derived harness images (e.g. Dockerfile.agy) build `FROM agents-platform/pod-runner-base`.
# Build from repository root:
#   docker build -f src/PodRunner/Dockerfile -t agents-platform/pod-runner-base:local .
# ==============================================================================

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src

COPY src/Shared/Shared.csproj src/Shared/
COPY src/PodRunner/PodRunner.csproj src/PodRunner/
RUN dotnet restore src/PodRunner/PodRunner.csproj

COPY src/Shared/ src/Shared/
COPY src/PodRunner/ src/PodRunner/
RUN dotnet publish src/PodRunner/PodRunner.csproj \
    -c Release \
    -o /out \
    --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0-noble AS runtime

ARG AGENT_UID=10001
ARG AGENT_GID=10001

# Install minimal runtime tools required by PodRunner and agent harnesses (git, gh, CA certs).
# curl is removed after installing gh to keep the runtime attack surface minimal.
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        git \
    && mkdir -p -m 0755 /etc/apt/keyrings \
    && curl -fsSL -o /etc/apt/keyrings/githubcli-archive-keyring.gpg \
        https://cli.github.com/packages/githubcli-archive-keyring.gpg \
    && chmod go+r /etc/apt/keyrings/githubcli-archive-keyring.gpg \
    && echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/githubcli-archive-keyring.gpg] https://cli.github.com/packages stable main" \
        > /etc/apt/sources.list.d/github-cli.list \
    && DEBIAN_FRONTEND=noninteractive apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends gh \
    && DEBIAN_FRONTEND=noninteractive apt-get purge -y --auto-remove curl \
    && rm -rf /var/lib/apt/lists/* /tmp/*

# Create fixed non-root user/group compatible with Kubernetes securityContext.fsGroup.
# Also allow git operations directly in /workspace when a PVC root is owned by root:fsGroup.
RUN groupadd --gid "${AGENT_GID}" agent \
    && useradd --uid "${AGENT_UID}" --gid "${AGENT_GID}" --home-dir /home/agent --create-home --shell /bin/bash agent \
    && mkdir -p /app /workspace /home/agent/.config /home/agent/.cache /home/agent/.local/share \
    && chown -R "${AGENT_UID}:${AGENT_GID}" /home/agent /workspace \
    && chmod 0775 /workspace \
    && git config --system --add safe.directory /workspace

COPY --from=build --chown=0:0 /out /app

ENV HOME=/home/agent \
    WORKSPACE_DIR=/workspace \
    XDG_CONFIG_HOME=/home/agent/.config \
    XDG_CACHE_HOME=/home/agent/.cache \
    XDG_DATA_HOME=/home/agent/.local/share \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_NOLOGO=1

WORKDIR /workspace

# Numeric UID:GID (resolved at build time) is required by Kubernetes runAsNonRoot: true.
USER ${AGENT_UID}:${AGENT_GID}

ENTRYPOINT ["dotnet", "/app/PodRunner.dll"]
