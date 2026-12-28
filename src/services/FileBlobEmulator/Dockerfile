FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
# The drivers of PostgreSQL and SQL Server look for libgssapi, and print an error without it.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
RUN mkdir blob-data logs && chown "${APP_UID}" blob-data logs
USER "${APP_UID}"
ENV LISTEN_ADDRESS=0.0.0.0
ENV ASPNETCORE_HTTP_PORTS=
EXPOSE 10000 10001 10002 10004 10005

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["global.json", "Directory.Build.props", "BannedSymbols.txt", ".editorconfig", "./"]
COPY ["src/services/FileBlobEmulator/FileBlobEmulator.csproj", "src/services/FileBlobEmulator/"]
COPY ["src/tools/StorageMigrator/StorageMigrator.csproj", "src/tools/StorageMigrator/"]
RUN dotnet restore "src/services/FileBlobEmulator/FileBlobEmulator.csproj"
COPY . .
WORKDIR "/src/src/services/FileBlobEmulator"
RUN dotnet build "./FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./FileBlobEmulator.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "FileBlobEmulator.dll"]
