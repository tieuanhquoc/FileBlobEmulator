# The web page. Node is only needed to build it and is not part of the image.
FROM node:24-alpine AS ui
WORKDIR /ui
RUN corepack enable
COPY ["src/web/storage-ui/package.json", "src/web/storage-ui/pnpm-lock.yaml", "./"]
RUN pnpm install --frozen-lockfile
COPY src/web/storage-ui .
RUN pnpm build

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS base
WORKDIR /app
EXPOSE 10000 10001 10002 10003 10004 10005 10006

# Update Alpine packages to get latest security fixes for BusyBox
# krb5-libs: the drivers of PostgreSQL and SQL Server look for it, and print an error without it.
RUN apk update && apk upgrade --no-cache && \
    apk add --no-cache icu-libs krb5-libs && \
    rm -rf /var/cache/apk/*

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["global.json", "Directory.Build.props", "BannedSymbols.txt", ".editorconfig", "./"]
COPY ["src/services/FileBlobEmulator/FileBlobEmulator.csproj", "src/services/FileBlobEmulator/"]
COPY ["src/tools/StorageMigrator/StorageMigrator.csproj", "src/tools/StorageMigrator/"]
RUN dotnet restore "src/services/FileBlobEmulator/FileBlobEmulator.csproj" && dotnet restore "src/tools/StorageMigrator/StorageMigrator.csproj"
COPY . .
COPY --from=ui /ui/dist src/web/storage-ui/dist
WORKDIR "/src/src/services/FileBlobEmulator"
RUN dotnet build "FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false && \
    dotnet publish "/src/src/tools/StorageMigrator/StorageMigrator.csproj" -c $BUILD_CONFIGURATION -o /app/migrator /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .

# A program of its own, started with "docker run --entrypoint migrate". It has its own copies of the libraries.
COPY --from=publish /app/migrator /opt/migrator
RUN printf '#!/bin/sh\nexec dotnet /opt/migrator/StorageMigrator.dll "$@"\n' > /usr/local/bin/migrate && chmod +x /usr/local/bin/migrate

# Create blob-data directory
RUN mkdir -p /app/blob-data

ENV BLOB_ROOT=/app/blob-data
# Inside a container the server has to accept connections from outside. Which ports are reachable is decided by "docker run -p".
ENV LISTEN_ADDRESS=0.0.0.0
# 8080 is the port of earlier images.
ENV BLOB_PORTS=10000,8080
# The base image sets this for ASP.NET Core. The ports above replace it.
ENV ASPNETCORE_HTTP_PORTS=
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD \
    wget -q -O /dev/null "http://127.0.0.1:${BLOB_PORTS%%,*}/health" || \
    wget -q -O /dev/null --no-check-certificate "https://127.0.0.1:${BLOB_PORTS%%,*}/health" || exit 1

ENTRYPOINT ["dotnet", "FileBlobEmulator.dll"]
