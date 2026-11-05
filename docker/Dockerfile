# Build from the repo root:  docker build -f docker/Dockerfile -t postfree-server .
# Pin another git:            docker build -f docker/Dockerfile --build-arg GIT_VERSION=2.55.0 -t postfree-server .
ARG GIT_VERSION=2.56.0

# git built from the kernel.org release tarball (checksum verified) on the runtime image's own OS, so the server's
# `git http-backend` is the version chosen here, not whatever the distro ships.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS git
ARG GIT_VERSION
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl xz-utils make gcc libc6-dev \
        zlib1g-dev libcurl4-openssl-dev libexpat1-dev libssl-dev libpcre2-dev \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /tmp/git
# NOTE: NO_RUST keeps the build toolchain to gcc (Rust is optional in git 2.x and older versions ignore the flag). Git 3.0
# makes Rust mandatory: then add cargo/rustc to the apt line above and drop NO_RUST.
ENV GIT_MAKE_FLAGS="prefix=/opt/git NO_TCLTK=1 NO_GETTEXT=1 NO_PERL=1 NO_PYTHON=1 NO_RUST=1 USE_LIBPCRE2=1"
RUN curl -fsSLO "https://mirrors.edge.kernel.org/pub/software/scm/git/git-${GIT_VERSION}.tar.xz" \
    && curl -fsSL https://mirrors.edge.kernel.org/pub/software/scm/git/sha256sums.asc | grep " git-${GIT_VERSION}.tar.xz\$" | sha256sum -c - \
    && tar -xJf "git-${GIT_VERSION}.tar.xz" --strip-components=1 \
    && make -j"$(nproc)" $GIT_MAKE_FLAGS all \
    && make $GIT_MAKE_FLAGS INSTALL_STRIP=-s install \
    && rm -rf /opt/git/share/man /opt/git/share/doc \
    && /opt/git/bin/git --version

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore layer: only project/props files, so source edits don't bust the NuGet cache.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/PostFree.Core/PostFree.Core.csproj src/PostFree.Core/
COPY src/PostFree.Plugins.Abstractions/PostFree.Plugins.Abstractions.csproj src/PostFree.Plugins.Abstractions/
COPY src/PostFree.Server/PostFree.Server.csproj src/PostFree.Server/
RUN dotnet restore src/PostFree.Server/PostFree.Server.csproj -p:Configuration=Release

COPY src/PostFree.Core/ src/PostFree.Core/
COPY src/PostFree.Plugins.Abstractions/ src/PostFree.Plugins.Abstractions/
COPY src/PostFree.Server/ src/PostFree.Server/
RUN dotnet publish src/PostFree.Server/PostFree.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# Full glibc image (not chiseled/alpine): the bundled git and LibGit2Sharp's native lib need glibc.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG GIT_VERSION
LABEL org.opencontainers.image.description="PostFree server (bundled git ${GIT_VERSION})" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.source="https://github.com/almesalati/PostFree"
# Only git's runtime libraries; curl is for the health check.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl zlib1g libcurl4t64 libexpat1 libssl3t64 libpcre2-8-0 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/repos /data/keys /data/mirrors \
    && chown -R app:app /data

COPY --from=git /opt/git /opt/git
WORKDIR /app
COPY --from=build /app .
COPY LICENSE THIRD-PARTY-NOTICES.txt /app/

ENV PATH=/opt/git/bin:$PATH \
    Git__Executable=/opt/git/bin/git \
    ASPNETCORE_HTTP_PORTS=8080 \
    Storage__ReposPath=/data/repos \
    Storage__KeysPath=/data/keys \
    Storage__MirrorsPath=/data/mirrors
VOLUME ["/data/repos", "/data/keys", "/data/mirrors"]
EXPOSE 8080
USER app

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "PostFree.Server.dll"]
