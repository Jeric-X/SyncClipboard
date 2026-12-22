#See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

ARG BUILD_CONFIGURATION=Release

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS base
WORKDIR /app
EXPOSE 5033

FROM --platform=$BUILDPLATFORM node:24-bookworm-slim AS webui
ARG BUILD_CONFIGURATION
WORKDIR /webui
COPY SyncClipboard.WebUI/ .
RUN node build.mjs "$BUILD_CONFIGURATION" \
    && cd "dist/$BUILD_CONFIGURATION" \
    && find . -type f -exec sha256sum {} + > /webui/checksums

FROM mcr.microsoft.com/dotnet/sdk:10.0.302-noble AS publish
ARG BUILD_CONFIGURATION
WORKDIR /src
COPY . .
COPY --from=webui /webui/dist /webui/dist
COPY --from=webui /webui/checksums /webui/checksums
RUN dotnet --info \
    && dotnet restore "./SyncClipboard.Server/SyncClipboard.Server.csproj" \
    && dotnet publish "./SyncClipboard.Server/SyncClipboard.Server.csproj" -c "$BUILD_CONFIGURATION" -o /app/publish /p:UseAppHost=false \
        /p:PrebuiltWebUI="/webui/dist/$BUILD_CONFIGURATION" \
    && cd /app/publish/wwwroot && sha256sum --check /webui/checksums

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
RUN test -s wwwroot/index.html && test ! -d node_modules && ! command -v node && ! command -v npm
ENTRYPOINT ["dotnet", "SyncClipboard.Server.dll", "--contentRoot", "/app/data"]
