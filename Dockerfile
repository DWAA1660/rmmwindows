FROM mcr.microsoft.com/dotnet/sdk:10.0 AS agent-build
WORKDIR /build/agent
COPY agent/LibraryRmm.Agent.csproj ./
RUN dotnet restore --runtime win-x64
COPY agent/ ./
RUN dotnet publish --configuration Release --runtime win-x64 --self-contained true --no-restore -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --output /publish

# Linux agents: the same project published self-contained for x64 and ARM64 (endpoints never need .NET installed).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS agent-build-linux
WORKDIR /build/agent
COPY agent/LibraryRmm.Agent.csproj ./
# Restore both RIDs in one pass: separate restores overwrite project.assets.json, leaving only the last RID.
RUN dotnet restore -p:RuntimeIdentifiers='"linux-x64;linux-arm64"'
COPY agent/ ./
RUN for rid in linux-x64 linux-arm64; do \
      dotnet publish --configuration Release --runtime $rid --self-contained true --no-restore -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --output /publish/$rid/library-rmm-agent/agent || exit 1; \
    done

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS companion-build
WORKDIR /build/companion
COPY companion/ ./
COPY agent/SupportProtocol.cs agent/SupportSelfTests.cs /build/agent/
RUN dotnet publish LibraryRmm.Support.csproj --configuration Release --runtime win-x64 --self-contained true -p:EnableWindowsTargeting=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --output /publish

FROM node:24-bookworm-slim AS agent-package
RUN apt-get update && apt-get install -y --no-install-recommends zip && rm -rf /var/lib/apt/lists/*
COPY --from=agent-build /publish /package/agent
COPY --from=companion-build /publish /package/agent/companion
COPY installer/Install-Agent.ps1 installer/Uninstall-Agent.ps1 installer/README.md /package/
COPY installer/package-agent.mjs /build/package-agent.mjs
COPY agent/LibraryRmm.Agent.csproj /build/agent.csproj
RUN node /build/package-agent.mjs /package /output /build/agent.csproj
COPY --from=agent-build-linux /publish /package-linux
COPY installer/linux/install.sh installer/linux/uninstall.sh /package-linux/linux-x64/library-rmm-agent/
COPY installer/linux/install.sh installer/linux/uninstall.sh /package-linux/linux-arm64/library-rmm-agent/
RUN for rid in linux-x64 linux-arm64; do node /build/package-agent.mjs /package-linux/$rid/library-rmm-agent /output /build/agent.csproj $rid || exit 1; done
COPY installer/FirewallRelay.ps1 installer/Install-FirewallRelay.ps1 installer/Uninstall-FirewallRelay.ps1 installer/FirewallRelay-README.md /relay/
RUN zip -j /output/library-rmm-firewall-relay-windows.zip /relay/*

FROM node:24-bookworm-slim AS web-build
WORKDIR /build/web
COPY web/package*.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

FROM node:24-bookworm-slim AS runtime
ARG APP_VERSION=development
ENV NODE_ENV=production HOST=0.0.0.0 PORT=3000 APP_VERSION=$APP_VERSION
WORKDIR /app/server
COPY server/package*.json ./
RUN npm ci --omit=dev && npm cache clean --force
COPY --chown=node:node server/ ./
COPY --chown=node:node installer/Bootstrap-Agent.ps1 /app/installer/Bootstrap-Agent.ps1
COPY --chown=node:node installer/linux/bootstrap.sh /app/installer/linux/bootstrap.sh
COPY --chown=node:node agent/UpdateDiagnostics.cs /app/agent/UpdateDiagnostics.cs
RUN npm test
COPY --from=web-build --chown=node:node /build/web/dist /app/web/dist
COPY --from=agent-package --chown=node:node /output /app/downloads
RUN mkdir -p /data && chown node:node /data
USER node
EXPOSE 3000
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=4 CMD node -e "fetch('http://127.0.0.1:3000/api/health').then(r=>{if(!r.ok)process.exit(1)}).catch(()=>process.exit(1))"
CMD ["node", "src/index.mjs"]
