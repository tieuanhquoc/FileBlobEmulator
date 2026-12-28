# The web page. Node is only needed to build it and is not part of the image.
FROM node:24-alpine AS ui
WORKDIR /ui
RUN corepack enable
COPY ["src/web/storage-ui/package.json", "src/web/storage-ui/pnpm-lock.yaml", "./"]
RUN pnpm install --frozen-lockfile
COPY src/web/storage-ui .
RUN pnpm build

# Not Alpine: its C library writes files with a system call that Docker refuses on older systems such as CentOS 7. Then
# nothing can be stored there. try-image.sh checks this.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS base
WORKDIR /app
EXPOSE 10000 10001 10002 10003 10004 10005 10006

# The upgrade brings security fixes that are newer than the base image. wget is for the health check.
# libgssapi-krb5-2: the drivers of PostgreSQL and SQL Server look for it, and print an error without it.
RUN apt-get update && apt-get upgrade -y && \
    apt-get install -y --no-install-recommends libgssapi-krb5-2 wget && \
    rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["global.json", "Directory.Build.props", "BannedSymbols.txt", ".editorconfig", "./"]
COPY ["src/services/FileBlobEmulator/FileBlobEmulator.csproj", "src/services/FileBlobEmulator/"]
COPY ["src/tools/StorageMigrator/StorageMigrator.csproj", "src/tools/StorageMigrator/"]
RUN dotnet restore "src/services/FileBlobEmulator/FileBlobEmulator.csproj"
COPY . .
COPY --from=ui /ui/dist src/web/storage-ui/dist
WORKDIR "/src/src/services/FileBlobEmulator"
RUN dotnet build "FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .

# The tool that the web page uses, also for "docker run --entrypoint migrate".
RUN printf '#!/bin/sh\nexec dotnet /app/migrator/StorageMigrator.dll "$@"\n' > /usr/local/bin/migrate && chmod +x /usr/local/bin/migrate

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
