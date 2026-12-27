ARG NODE_VERSION=26-alpine
ARG DOTNET_VERSION=10.0
# The base of the slim runner image (the `runner` target).
ARG RUNNER_BASE=ubuntu:24.04

FROM node:${NODE_VERSION} AS frontend-build
WORKDIR /app

# Install git (required by vp config prepare script)
RUN apk add --no-cache git || (apt-get update && apt-get install -y --no-install-recommends git && rm -rf /var/lib/apt/lists/*)

# Copy workspace config and lockfile
COPY package.json pnpm-workspace.yaml pnpm-lock.yaml ./
COPY frontend/package.json frontend/

# Install the pnpm that package.json's packageManager pins, so the lockfile is
# read by the version that wrote it. Corepack (Node <=24) reads the pin itself
# when given no version; Node 25+ no longer ships corepack, so there the pin is
# read from package.json (minus any +sha suffix) and installed with npm. No pin
# fails the build rather than guessing a version.
RUN if command -v corepack >/dev/null 2>&1; then \
      corepack enable && corepack prepare --activate; \
    else \
      pnpm_version="$(node -p "(/^pnpm@([^+]+)/.exec(require('./package.json').packageManager || '') || [])[1] || ''")" && \
      if [ -z "$pnpm_version" ]; then \
        echo "package.json has no pnpm packageManager pin to install" >&2; \
        exit 1; \
      fi && \
      npm install -g "pnpm@$pnpm_version"; \
    fi && \
    pnpm --version && \
    pnpm install --frozen-lockfile

# Copy frontend source and build
COPY frontend/ frontend/
WORKDIR /app/frontend
RUN pnpm run build

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

# Optional informational version override stamped by CI (see
# docs/adr/0012-ghcr-image-tagging-strategy.md). Empty by default so local and
# compose builds keep the version from Directory.Build.props.
ARG VERSION=

COPY ILD.sln ./
COPY ILD.Data/ILD.Data.csproj ILD.Data/
COPY ILD.Core/ILD.Core.csproj ILD.Core/
COPY ILD.Api/ILD.Api.csproj ILD.Api/
COPY ILD.Tests/ILD.Tests.csproj ILD.Tests/
COPY ILD.McpServer/ILD.McpServer.csproj ILD.McpServer/
COPY ILD.WorkItemServer/ILD.WorkItemServer.csproj ILD.WorkItemServer/
RUN dotnet restore
COPY . .
RUN mkdir -p /certs && \
  if [ -d /src/certs ]; then cp -a /src/certs/. /certs/; fi
WORKDIR /src/ILD.Api
RUN dotnet publish -c Release -o /app/publish --no-restore ${VERSION:+-p:Version=$VERSION}

# Build the MCP server so it can be shipped alongside ILD.Api
WORKDIR /src/ILD.McpServer
RUN dotnet publish -c Release -o /app/mcp-server --no-restore ${VERSION:+-p:Version=$VERSION}

# The same server for the slim runner image, self-contained: a run has no .NET of ILD's, and the one its project
# brings may be too old to run the server, or absent. Started through its apphost, /app/ild-mcp-server, the path
# the agent's MCP config names in both images.
ARG TARGETARCH
RUN rid="linux-$( [ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo x64 )" && \
    dotnet publish -c Release -r "$rid" --self-contained -p:PublishSingleFile=true \
      -o /app/mcp-server-runner ${VERSION:+-p:Version=$VERSION}

# ILD itself. Runs, chats and sign-ins never execute here: they get containers of their own from the `runner` image
# below (pods in Kubernetes), so this image holds no language toolchain, browser or second user. It keeps git, for
# ILD's mirrors and base clones, and Node with npm, which install the coding agents onto /data and check their versions.
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
WORKDIR /app

ARG NODE_RUNTIME_VERSION=26.15.0
ARG NPM_VERSION=12.2.3
ARG WITH_CERTS=0
# Not APP_UID/APP_GID: the .NET base images set those as ENV (1654), and an ENV wins over an ARG of the same
# name, which silently made ild uid 1654.
ARG ILD_UID=10001
ARG ILD_GID=10001

# gosu: the entrypoint drops from root to ild. netcat: it waits for PostgreSQL.
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates gosu netcat-openbsd && \
    mkdir -p /usr/local/share/ca-certificates && \
    rm -rf /var/lib/apt/lists/*

# Create the runtime user up front. ILD runs as this non-root user (the
# entrypoint drops to it via gosu) and owns /app, /data and /worktrees;
# the managed coding-agent installs land under /data owned by ild. Reuses
# any existing user/group at the configured UID/GID. A rootful engine's socket
# is not given this group but another gid (ILD_CONTAINER_SOCKET_GRANT, ILD_CONTAINER_SOCKET_GID).
RUN existing_group="$(getent group "${ILD_GID}" | cut -d: -f1 || true)" && \
    if [ -n "$existing_group" ] && [ "$existing_group" != "ild" ]; then \
      groupmod -n ild "$existing_group"; \
    elif [ -z "$existing_group" ]; then \
      groupadd --gid ${ILD_GID} ild; \
    fi && \
    existing_user="$(getent passwd "${ILD_UID}" | cut -d: -f1 || true)" && \
    if [ -n "$existing_user" ] && [ "$existing_user" != "ild" ]; then \
      usermod -l ild -g ild -d /home/ild -m -s /usr/sbin/nologin "$existing_user"; \
    elif [ -z "$existing_user" ]; then \
      useradd --uid ${ILD_UID} --gid ${ILD_GID} --create-home --home-dir /home/ild --shell /usr/sbin/nologin ild; \
    fi

# Coding agents (Pi, OpenCode, Claude Code) are intentionally NOT baked into
# the image. They are installed on demand onto the persistent /data volume
# from Settings → AI Providers (npm-based), so they can be updated without
# rebuilding the image and survive redeploys; a run gets the same versions in
# its container (docs/adr/0035-run-toolchains.md).
#
# NPM_VERSION replaces the npm that ships with Node. Empty keeps Node's bundled
# npm. The smoke check runs it as ild with a throwaway HOME and fails the build
# unless it reports NPM_VERSION. libatomic1 is a runtime dependency of the
# official Node 26 binaries; it is installed explicitly so the autoremove below
# keeps it.
RUN apt-get update && \
  apt-get install -y --no-install-recommends curl xz-utils libatomic1 && \
  if [ "$NODE_RUNTIME_VERSION" = "latest" ]; then \
    NODE_RUNTIME_VERSION=$(curl -fsSL https://nodejs.org/dist/index.json | sed -n 's/.*"version":"\(v[^"]*\)".*/\1/p' | head -n1 | sed 's/^v//'); \
  fi && \
  case "$(dpkg --print-architecture)" in \
    amd64) NODE_ARCH=x64 ;; \
    arm64) NODE_ARCH=arm64 ;; \
    armhf) NODE_ARCH=armv7l ;; \
    *) echo "Unsupported architecture: $(dpkg --print-architecture)" >&2; exit 1 ;; \
  esac && \
  curl -fsSL "https://nodejs.org/dist/v${NODE_RUNTIME_VERSION}/node-v${NODE_RUNTIME_VERSION}-linux-${NODE_ARCH}.tar.xz" -o node.tar.xz && \
  tar -xf node.tar.xz -C /usr/local --strip-components=1 && \
  rm node.tar.xz && \
  if [ -n "$NPM_VERSION" ]; then \
    npm install -g --prefix /usr/local --cache /tmp/npm-install-cache --no-audit --no-fund "npm@$NPM_VERSION" && \
    rm -rf /tmp/npm-install-cache /root/.npm && \
    smoke_home="$(mktemp -d)" && \
    chown "${ILD_UID}:${ILD_GID}" "$smoke_home" && \
    actual="$(gosu "${ILD_UID}:${ILD_GID}" env HOME="$smoke_home" sh -lc 'npm --version')"; \
    rm -rf "$smoke_home"; \
    if [ "$actual" != "$NPM_VERSION" ]; then \
      echo "npm reports '$actual', but NPM_VERSION=$NPM_VERSION" >&2; \
      exit 1; \
    fi; \
  fi && \
  apt-get purge -y curl xz-utils && \
  apt-get autoremove -y && \
  rm -rf /var/lib/apt/lists/*

COPY --from=build /certs /tmp/extra-certs
RUN if [ "$WITH_CERTS" = "1" ]; then \
      copied=0; \
      for cert in /tmp/extra-certs/*.crt /tmp/extra-certs/*.pem; do \
        [ -e "$cert" ] || continue; \
        cp "$cert" /usr/local/share/ca-certificates/; \
        copied=1; \
      done; \
      if [ "$copied" -eq 1 ]; then update-ca-certificates; fi; \
    fi && \
    rm -rf /tmp/extra-certs

# --chown on the COPY itself: a follow-up `chown -R /app` would rewrite every
# file into an extra layer, shipping the published output twice.
COPY --from=build --chown=ild:ild /app/publish ./
COPY --from=build --chown=ild:ild /app/mcp-server/ ./
COPY --from=frontend-build --chown=ild:ild /app/frontend/dist ./wwwroot
ENV HOME=/home/ild
ENV ILD_DATA_PATH=/data
ENV ILD_WORKTREES_PATH=/worktrees
# ILD runs from this image: runs, chats and sign-ins go to containers, or to pods in Kubernetes
# (ILD.Core/Services/RunHosts/RunHostOptions.cs). Not a setting; nothing else sets it.
ENV ILD_IMAGE=1
# Port of the agent egress proxy (ADR-0019), which each run's and chat's container is pointed at.
ENV ILD_NETWORK_PROXY_PORT=3128

# The agent-config store holds the provider logins and is ILD's alone
# (docs/adr/0031-model-gateway.md).
RUN mkdir -p /data /worktrees /home/ild/.agent-config && \
  chown ild:ild /app /data /worktrees /home/ild/.agent-config && \
  chmod 0700 /home/ild/.agent-config

COPY entrypoint.sh /entrypoint.sh
RUN sed -i 's/\r$//' /entrypoint.sh && chmod +x /entrypoint.sh

EXPOSE 8080
ENTRYPOINT ["/bin/sh", "/entrypoint.sh"]
CMD ["dotnet", "ILD.Api.dll"]

# The Azure Artifacts credential provider the toolchain store gives each .NET SDK (docs/adr/0035-run-toolchains.md),
# pinned like mise: its package is downloaded from nuget.org at the pinned version, checked against the SHA-256 below
# (one package serves every architecture) and installed once from the folder alone, as the store installs it, so a
# version that does not exist or does not install fails the build. To bump, change the version and the sum.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS credprovider
ARG ARTIFACTS_CREDPROVIDER_VERSION=2.0.5
ARG ARTIFACTS_CREDPROVIDER_SHA256=bcaf73a243dd61d1bc7d07bc2e70f297e024cfec6ccd92fb8ae138d399d31e07
RUN id=microsoft.artifacts.credentialprovider.nuget.tool && \
    package="/nuget-credprovider/$id.$ARTIFACTS_CREDPROVIDER_VERSION.nupkg" && \
    mkdir -p /nuget-credprovider && \
    curl -fsSL -o "$package" "https://api.nuget.org/v3-flatcontainer/$id/$ARTIFACTS_CREDPROVIDER_VERSION/$id.$ARTIFACTS_CREDPROVIDER_VERSION.nupkg" && \
    echo "$ARTIFACTS_CREDPROVIDER_SHA256  $package" | sha256sum -c - && \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet tool install Microsoft.Artifacts.CredentialProvider.NuGet.Tool \
      --version "$ARTIFACTS_CREDPROVIDER_VERSION" --source /nuget-credprovider --tool-path /tmp/credprovider-check && \
    test -x /tmp/credprovider-check/nuget-plugin-microsoft-artifacts-credential-provider

# The dotnet-ef global tool, for `dotnet ef` in a run (migrations): the runner image has no .NET SDK, so it is installed
# here and copied in. Pinned to the EF Core major of the repository: bump it together with the Microsoft.EntityFrameworkCore.*
# packages. Its package is downloaded from nuget.org and checked against the SHA-256 below. The tool path is the same in
# both stages because the apphost finds its .store folder next to itself. To bump, change the version and the sum.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS dotnet-ef
ARG DOTNET_EF_VERSION=10.0.16
ARG DOTNET_EF_SHA256=c0b787bf1af90d874b251c800449049f408d891bb353fe6aa1aff9c36a596a8e
RUN package="/dotnet-ef-src/dotnet-ef.$DOTNET_EF_VERSION.nupkg" && \
    mkdir -p /dotnet-ef-src && \
    curl -fsSL -o "$package" "https://api.nuget.org/v3-flatcontainer/dotnet-ef/$DOTNET_EF_VERSION/dotnet-ef.$DOTNET_EF_VERSION.nupkg" && \
    echo "$DOTNET_EF_SHA256  $package" | sha256sum -c - && \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet tool install dotnet-ef \
      --version "$DOTNET_EF_VERSION" --source /dotnet-ef-src --tool-path /usr/local/share/ild/dotnet-ef && \
    test -x /usr/local/share/ild/dotnet-ef/dotnet-ef

# The slim image a loop run's pod or container runs under (docs/adr/0035-run-toolchains.md): an OS, the tools every
# project uses (git, a shell, a compiler, curl, jq, ripgrep), python3 for scripted edits, dotnet-ef for migrations, socat for the declared forwards, Chrome and mise. No language toolchain and no coding agent: ILD
# installs the ones a repository needs, at the versions it picks, into a shared store the run mounts read-only, so a
# node project does not carry a .NET SDK. The same image installs them: ILD runs mise in it against the store.
# The MCP server is the self-contained build, at the path the agent's MCP config names. tini is the init, which reaps
# what a killed command leaves behind. /ild-run and /ild-chat are the runner's, so the named volume a container run host mounts there
# starts out writable by it (a volume takes the ownership of the image directory).
FROM ${RUNNER_BASE} AS runner
ARG RUNNER_UID=10001
# Pinned like Node and npm, so a new mise release cannot change the image without a commit. mise's apt repository
# lists only its newest version, so apt cannot hold a pin: the .deb for the pinned version is downloaded from the
# repository's pool and checked against the SHA-256 below, one per architecture. To bump, change the version and both sums.
# Do not go back below 2026.12.15: older mise cannot install npm: tools when the toolchain store is on NFS.
ARG MISE_VERSION=2026.12.15
ARG MISE_SHA256_AMD64=c1ec0caaa8cb90e9786635d03b3e6142cda0f7535ba5e6cb324ecde67de8acd4
ARG MISE_SHA256_ARM64=319aad30a4c41947e33b8847b00c25fb86ee240988f64f29822403e213c12539
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
      bash tini git ca-certificates curl wget gnupg xz-utils unzip zip jq ripgrep build-essential socat \
      libicu74 tzdata python3 libatomic1 zlib1g procps less openssh-client && \
    arch="$(dpkg --print-architecture)" && \
    case "$arch" in amd64) mise_sha="$MISE_SHA256_AMD64" ;; arm64) mise_sha="$MISE_SHA256_ARM64" ;; *) echo "no mise package for $arch" >&2; exit 1 ;; esac && \
    wget -qO /tmp/mise.deb "https://mise.jdx.dev/deb/pool/main/mise_${MISE_VERSION}_${arch}.deb" && \
    echo "$mise_sha  /tmp/mise.deb" | sha256sum -c - && \
    apt-get install -y --no-install-recommends /tmp/mise.deb && rm /tmp/mise.deb && \
    rm -rf /var/lib/apt/lists/* && \
    # A forward's host name is answered from /etc/hosts, which a run with DNS off still has to read: fail the build if the resolver stops doing that.
    grep -Eq '^hosts:.*[[:space:]]files([[:space:]]|$)' /etc/nsswitch.conf && \
    # .NET and ICU look time zones up under /usr/share/zoneinfo: fail the build if the zone files are missing.
    test -f /usr/share/zoneinfo/Europe/Oslo && \
    python3 --version && \
    (getent group ${RUNNER_UID} >/dev/null || groupadd --gid ${RUNNER_UID} runner) && \
    (getent passwd ${RUNNER_UID} >/dev/null || useradd --uid ${RUNNER_UID} --gid ${RUNNER_UID} --no-create-home --home-dir /tmp --shell /bin/bash runner) && \
    git config --system --add safe.directory '*' && \
    mkdir -p /app /ild-run /ild-chat /opt/ild-tools /opt/ild-toolchains /opt/ild-repo-tools && chown ${RUNNER_UID}:${RUNNER_UID} /ild-run /ild-chat /opt/ild-tools /opt/ild-toolchains /opt/ild-repo-tools && chmod 0755 /ild-run /ild-chat
# Chrome, for the chrome-devtools MCP server agents drive a browser with: it needs system libraries the store cannot
# provide, so it is part of the image, at /opt/google/chrome/chrome where Puppeteer's stable channel looks. Google publishes
# google-chrome-stable for amd64 and arm64 only. Its recommends are left out, so the fonts are named here: text
# (Liberation), emoji and symbols. runner-fonts.conf is the default for each generic family, which the added fonts
# would otherwise leave to chance. RUNNER_WITH_CHROME=0 builds the image without Chrome or any of these.
ARG RUNNER_WITH_CHROME=1
RUN --mount=type=bind,source=runner-fonts.conf,target=/tmp/runner-fonts.conf \
    if [ "$RUNNER_WITH_CHROME" = "1" ]; then \
      arch="$(dpkg --print-architecture)"; \
      case "$arch" in \
        amd64|arm64) \
          apt-get update && \
          wget -q -O /tmp/google-chrome.deb "https://dl.google.com/linux/direct/google-chrome-stable_current_${arch}.deb" && \
          apt-get install -y --no-install-recommends /tmp/google-chrome.deb fontconfig fonts-liberation fonts-noto-color-emoji fonts-symbola && \
          rm -f /tmp/google-chrome.deb && rm -rf /var/lib/apt/lists/* && \
          install -m 0644 /tmp/runner-fonts.conf /etc/fonts/local.conf && \
          for font in 'sans\-serif=Liberation Sans' 'system\-ui=Liberation Sans' 'serif=Liberation Serif' 'monospace=Liberation Mono' 'emoji=Noto Color Emoji'; do \
            got="$(fc-match -f '%{family}' "${font%%=*}")"; \
            [ "$got" = "${font#*=}" ] || { echo "fc-match ${font%%=*} gives '$got', not '${font#*=}'" >&2; exit 1; }; \
          done ;; \
        *) echo "Skipping Chrome: no upstream package for $arch" >&2 ;; \
      esac; \
    fi
COPY --from=build --chown=${RUNNER_UID}:${RUNNER_UID} /app/mcp-server-runner/ /app/
COPY --from=credprovider /nuget-credprovider/ /usr/local/share/ild/nuget-credprovider/
COPY --from=dotnet-ef /usr/local/share/ild/dotnet-ef/ /usr/local/share/ild/dotnet-ef/
RUN ln -s /usr/local/share/ild/dotnet-ef/dotnet-ef /usr/local/bin/dotnet-ef
ENV HOME=/tmp
USER ${RUNNER_UID}
WORKDIR /app
ENTRYPOINT ["/usr/bin/tini", "--"]
CMD ["sleep", "infinity"]

# The default target: what `docker build .` makes.
FROM final AS ild
