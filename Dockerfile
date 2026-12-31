# syntax=docker/dockerfile:1.7

# === Stage 1: Build the SPA from source ===
# The frontend lives in this repository since M5 (Vue 3 + TSX + Element Plus). `pnpm build`
# also runs scripts/copy-ruffle.mjs, which stages the Ruffle WASM runtime (~28 MB) into
# public/ruffle — that directory is gitignored, so it only ever exists after a build.
FROM node:24-alpine AS frontend-build
ARG PNPM_VERSION=12.25.1
WORKDIR /fe
RUN npm i -g pnpm@${PNPM_VERSION}

# Manifests first: keeps the install layer cached across source-only edits.
# pnpm-workspace.yaml carries the `overrides` that pin a single Vue runtime plus the
# `allowBuilds` whitelist — without it pnpm 12 refuses to run esbuild's postinstall.
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile

COPY frontend/ ./
RUN pnpm build

# 产物直接落在 /fe 根（index.html + assets/ + public/ 的副本），和 package.json、src/、
# node_modules 同级 —— 运行阶段只需要产物，所以先按清单收进 /fe-out，再做一次干净的 COPY，
# 免得把源码与依赖打进运行镜像。
RUN mkdir -p /fe-out \
 && cp -a index.html favicon.svg assets ruffle /fe-out/

# === Stage 2: Restore + publish .NET server ===
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src

# Version build-args (forwarded by CI/release workflows, resolved from the git tag).
# Defaults produce 0.0.0.0 so a local `docker build` without args still works.
ARG VERSION=0.0.0.0
ARG ASSEMBLY_VERSION=0.0.0.0
ARG FILE_VERSION=0.0.0.0
ARG INFORMATIONAL_VERSION=0.0.0.0
ARG SOURCE_REVISION_ID=unknown

# Copy solution + central build files first for layer caching
COPY OpenList.slnx .
COPY Directory.Build.props .
COPY Directory.Packages.props .
COPY global.json .

# Copy every csproj the server depends on, so `dotnet restore` can resolve the
# project graph before the sources are copied — this keeps the restore layer
# cached across source-only edits.
#
# NOTE: OpenList.slnx also lists tests/OpenList.Tests. Restoring the *solution*
# would require that csproj to be copied too (and would pull in test-only
# packages), so restore targets the server project explicitly instead.
COPY src/OpenList.Core/OpenList.Core.csproj src/OpenList.Core/
COPY src/OpenList.Drivers/OpenList.Drivers.csproj src/OpenList.Drivers/
COPY src/OpenList.Infrastructure/OpenList.Infrastructure.csproj src/OpenList.Infrastructure/
COPY src/OpenList.Media.Domain/OpenList.Media.Domain.csproj src/OpenList.Media.Domain/
COPY src/OpenList.Media/OpenList.Media.csproj src/OpenList.Media/
COPY src/OpenList.Migrations.Sqlite/OpenList.Migrations.Sqlite.csproj src/OpenList.Migrations.Sqlite/
COPY src/OpenList.Migrations.Postgres/OpenList.Migrations.Postgres.csproj src/OpenList.Migrations.Postgres/
COPY src/OpenList.Server/OpenList.Server.csproj src/OpenList.Server/
COPY src/OpenList.Plugin.Abstractions/OpenList.Plugin.Abstractions.csproj src/OpenList.Plugin.Abstractions/
COPY src/OpenList.Plugin.Storage/OpenList.Plugin.Storage.csproj src/OpenList.Plugin.Storage/
COPY src/OpenList.Plugin.Scraper/OpenList.Plugin.Scraper.csproj src/OpenList.Plugin.Scraper/
COPY src/OpenList.Plugin.Hosting/OpenList.Plugin.Hosting.csproj src/OpenList.Plugin.Hosting/
COPY src/OpenList.Plugin.Subtitle/OpenList.Plugin.Subtitle.csproj src/OpenList.Plugin.Subtitle/
COPY src/OpenList.Plugin.Download/OpenList.Plugin.Download.csproj src/OpenList.Plugin.Download/
COPY src/OpenList.Plugin.Preview/OpenList.Plugin.Preview.csproj src/OpenList.Plugin.Preview/
COPY src/OpenList.Plugin.Notification/OpenList.Plugin.Notification.csproj src/OpenList.Plugin.Notification/
COPY src/OpenList.Plugin.Event/OpenList.Plugin.Event.csproj src/OpenList.Plugin.Event/
COPY plugins/official/ReadOnlyStorage/OpenList.Plugin.Official.ReadOnlyStorage.csproj plugins/official/ReadOnlyStorage/
COPY plugins/official/OfflineScraper/OpenList.Plugin.Official.OfflineScraper.csproj plugins/official/OfflineScraper/
COPY plugins/samples/OfflineCapabilities/OpenList.Plugin.Sample.OfflineCapabilities.csproj plugins/samples/OfflineCapabilities/
RUN dotnet restore src/OpenList.Server/OpenList.Server.csproj

# Copy source and publish. MSBuild version props are forwarded so the assemblies
# carry the tag-derived metadata (visible via file properties / dotnet --version).
COPY src/ src/
COPY plugins/official/ plugins/official/
COPY plugins/samples/ plugins/samples/
RUN dotnet publish src/OpenList.Server/OpenList.Server.csproj \
      -c Release -o /app/publish \
      -p:Version="$VERSION" \
      -p:AssemblyVersion="$ASSEMBLY_VERSION" \
      -p:FileVersion="$FILE_VERSION" \
      -p:InformationalVersion="$INFORMATIONAL_VERSION" \
      -p:SourceRevisionId="$SOURCE_REVISION_ID" \
 && test -s /app/publish/plugins/official/readonly-storage/plugin.json \
 && test -s /app/publish/plugins/official/readonly-storage/OpenList.Plugin.Official.ReadOnlyStorage.dll \
 && test -s /app/publish/plugins/official/offline-scraper/plugin.json \
 && test -s /app/publish/plugins/official/offline-scraper/OpenList.Plugin.Official.OfflineScraper.dll \
 && test -s /app/publish/plugin-samples/offline-capabilities/plugin.json \
 && test -s /app/publish/plugin-samples/offline-capabilities/OpenList.Plugin.Sample.OfflineCapabilities.dll \
 && test -s /app/publish/plugin-samples/offline-capabilities.zip

# Persist build metadata alongside the binary for runtime build-info display.
RUN printf 'semver=%s\nassemblyVer=%s\nfileVer=%s\ninformationalVer=%s\nsha=%s\n' \
      "$VERSION" "$ASSEMBLY_VERSION" "$FILE_VERSION" "$INFORMATIONAL_VERSION" "$SOURCE_REVISION_ID" \
      > /app/publish/VERSION

# === Stage 3: Runtime image ===
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS runtime
WORKDIR /app

# ICU for globalization (upstream Dockerfile convention).
# ffmpeg: the thumbnail service (/p?type=thumb) shells out to it for image scaling,
# embedded audio covers and video frame extraction — same model as Jellyfin, where
# FFmpeg ships with the image and is invoked as a separate process. ~90 MB on
# bookworm; users who don't want thumbnails simply leave thumb_enable=false and
# never pay for it at runtime (the binary is only ever executed on demand).
#
# PDF thumbnails need no extra package: they run in-process through PDFium pinned by
# the PDFtoImage package, which depends on SkiaSharp.NativeAssets.Linux.NoDependencies
# (fontconfig/harfbuzz are statically linked) and ships libpdfium.so per RID.
# Publish output grows by ~15 MB (libSkiaSharp.so 9.0 + libpdfium.so 5.7 on linux-x64).
RUN apt-get update && apt-get install -y --no-install-recommends libicu-dev ffmpeg \
 && rm -rf /var/lib/apt/lists/*

# .NET publish output
COPY --from=build /app/publish .

# Frontend output → /frontend (index.html + assets/ + ruffle/, no dist/ level).
# DistDir default ("../../frontend" relative to /app) resolves here, but we
# also set it explicitly via env to be unambiguous.
COPY --from=frontend-build /fe-out /frontend

RUN mkdir -p /app/data

ENV ASPNETCORE_URLS=http://0.0.0.0:5244
ENV OpenList__DistDir=/frontend
EXPOSE 5244

VOLUME ["/app/data"]

ENTRYPOINT ["dotnet", "OpenList.Server.dll"]
