# Build from the repo root:  docker build -f docker/Dockerfile -t postfree-server .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore layer: only project/props files, so source edits don't bust the NuGet cache.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/PostFree.Core/PostFree.Core.csproj src/PostFree.Core/
COPY src/PostFree.Server/PostFree.Server.csproj src/PostFree.Server/
RUN dotnet restore src/PostFree.Server/PostFree.Server.csproj

COPY src/PostFree.Core/ src/PostFree.Core/
COPY src/PostFree.Server/ src/PostFree.Server/
RUN dotnet publish src/PostFree.Server/PostFree.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# Full glibc image (not chiseled/alpine): `git http-backend` needs the git binary, LibGit2Sharp's native lib needs glibc.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends git curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/repos /data/keys /data/mirrors \
    && chown -R app:app /data

WORKDIR /app
COPY --from=build /app .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    Storage__ReposPath=/data/repos \
    Storage__KeysPath=/data/keys \
    Storage__MirrorsPath=/data/mirrors
VOLUME ["/data/repos", "/data/keys", "/data/mirrors"]
EXPOSE 8080
USER app

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "PostFree.Server.dll"]
