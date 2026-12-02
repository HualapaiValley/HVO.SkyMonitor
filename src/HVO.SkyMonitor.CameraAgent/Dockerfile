# Dockerfile for HVO.SkyMonitor.CameraAgent
# Deployment platforms: linux/amd64 and linux/arm64
# Build with scripts/build:cameraagent-image (commit time and BuildKit timestamp rewriting).
# A raw docker build must supply the same SOURCE_DATE_EPOCH and exporter options for repeatability.

# Base images. The digests are pinned on the dotnet-sdk and dotnet-aspnet FROM lines because Dependabot updates
# only FROM lines (#1321). The stages below select those aliases by default; the ARM64 advisory build passes its
# resolved native image references through these arguments instead.
ARG DOTNET_SDK_IMAGE=dotnet-sdk
ARG DOTNET_ASPNET_IMAGE=dotnet-aspnet
# Build identity. The release script passes the release's version, which Directory.Build.targets requires to be the
# product version or a pre-release of it (#1310); a build given none is the product's development build, X.Y.Z-dev, and
# carries an empty version label. A build without a source revision stays marked "unknown", which the installer rejects.
ARG HVO_VERSION=""
ARG HVO_SOURCE_REVISION=unknown
FROM mcr.microsoft.com/dotnet/sdk:10.0.402@sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2 AS dotnet-sdk
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS dotnet-aspnet

# Stage 1: Build
FROM ${DOTNET_SDK_IMAGE} AS build
# BuildKit stamps WORKDIR mkdir operations with SOURCE_DATE_EPOCH even before its ARG declaration.
# Keep restore at / with absolute COPY destinations so epoch-only changes preserve the restore cache.
WORKDIR /
# Explicit release-image opt-in; Compose, advisory and developer builds publish IL by default.
ARG HVO_READY_TO_RUN=false
ARG HVO_CREATED
ARG TARGETARCH
COPY scripts/release:cameraagent-publish /src/scripts/release:cameraagent-publish
COPY scripts/cameraagent-release.targets /src/scripts/cameraagent-release.targets

# Copy solution and project files needed for restore
COPY Directory.Build.props /src/
COPY Directory.Build.targets /src/
COPY Directory.Packages.props /src/
COPY .editorconfig /src/
COPY global.json /src/
COPY HVO.SkyMonitor.v9.slnx /src/
COPY THIRD-PARTY-NOTICES.md /src/
COPY src/HVO.SkyMonitor.Deployment.Contracts/HVO.SkyMonitor.Deployment.Contracts.csproj /src/src/HVO.SkyMonitor.Deployment.Contracts/
COPY src/HVO.SkyMonitor.AgentCore/HVO.SkyMonitor.AgentCore.csproj /src/src/HVO.SkyMonitor.AgentCore/
COPY src/HVO.SkyMonitor.Astronomy/HVO.SkyMonitor.Astronomy.csproj /src/src/HVO.SkyMonitor.Astronomy/
COPY src/HVO.SkyMonitor.Catalog.Sqlite/HVO.SkyMonitor.Catalog.Sqlite.csproj /src/src/HVO.SkyMonitor.Catalog.Sqlite/
COPY src/HVO.SkyMonitor.Imaging/HVO.SkyMonitor.Imaging.csproj /src/src/HVO.SkyMonitor.Imaging/
COPY src/HVO.SkyMonitor.Processing/HVO.SkyMonitor.Processing.csproj /src/src/HVO.SkyMonitor.Processing/
COPY src/HVO.SkyMonitor.LocalFiles/HVO.SkyMonitor.LocalFiles.csproj /src/src/HVO.SkyMonitor.LocalFiles/
COPY src/HVO.SkyMonitor.Video.FFmpeg/HVO.SkyMonitor.Video.FFmpeg.csproj /src/src/HVO.SkyMonitor.Video.FFmpeg/
COPY src/HVO.SkyMonitor.Common/HVO.SkyMonitor.Common.csproj /src/src/HVO.SkyMonitor.Common/
COPY src/HVO.SkyMonitor.CameraAgent.Common/HVO.SkyMonitor.CameraAgent.Common.csproj /src/src/HVO.SkyMonitor.CameraAgent.Common/
COPY src/HVO.SkyMonitor.CameraAgent.Replay/HVO.SkyMonitor.CameraAgent.Replay.csproj /src/src/HVO.SkyMonitor.CameraAgent.Replay/
COPY src/HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj /src/src/HVO.SkyMonitor.CameraAgent.ReplayRunner/
COPY src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/HVO.SkyMonitor.CameraAgent.Modules.Zwo.csproj /src/src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/
COPY src/HVO.SkyMonitor.CameraAgent/HVO.SkyMonitor.CameraAgent.csproj /src/src/HVO.SkyMonitor.CameraAgent/

# Restore project dependencies into a source-independent cache layer.
RUN cd /src && dotnet restore src/HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj
RUN cd /src && ./scripts/release:cameraagent-publish restore

# Copy source code
COPY src/ /src/src/

# Restore again after Razor sources are present so implicit framework assets are discovered.
RUN cd /src && dotnet restore src/HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj
RUN cd /src && ./scripts/release:cameraagent-publish restore


# Build and publish. Every published assembly carries the informational version <version>+<revision>; .dockerignore
# excludes .git, so the SDK cannot derive the revision itself. The identity is declared after restore and the source
# copy, so a change of revision alone reuses those layers but republishes, because the stamped assemblies are the
# payload.
WORKDIR /src/src/HVO.SkyMonitor.CameraAgent
ARG HVO_VERSION
ARG HVO_SOURCE_REVISION
ARG SOURCE_DATE_EPOCH
RUN case "${HVO_SOURCE_REVISION}" in \
        unknown) ;; \
        *[!0-9a-f]*) false ;; \
        *) [ "${#HVO_SOURCE_REVISION}" -eq 40 ] ;; \
    esac \
    || { echo "HVO_SOURCE_REVISION must be a 40-character lowercase object ID or unknown." >&2; exit 64; } \
    && case "${HVO_VERSION}" in \
        "") ;; \
        [!0-9A-Za-z]*|*[!0-9A-Za-z]|*..*|*[!0-9A-Za-z.-]*) false ;; \
        *) [ "${#HVO_VERSION}" -le 128 ] ;; \
    esac \
    || { echo "HVO_VERSION must be empty or 1-128 ASCII letters, digits, periods, and hyphens." >&2; exit 64; } \
    && /src/scripts/release:cameraagent-publish publish -c Release -o /app/publish \
        ${HVO_VERSION:+"-p:Version=${HVO_VERSION}"} "-p:SourceRevisionId=${HVO_SOURCE_REVISION}" \
    && test "$(wc -c < /app/publish/wwwroot/_framework/blazor.web.js)" -gt 10000 \
    && grep -q 'window.Blazor' /app/publish/wwwroot/_framework/blazor.web.js
RUN case "${TARGETARCH}" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) exit 64 ;; esac \
    && dotnet publish ../HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj \
        --no-restore -c Release -r "${rid}" -o /app/replay-runner \
        ${HVO_VERSION:+"-p:Version=${HVO_VERSION}"} "-p:SourceRevisionId=${HVO_SOURCE_REVISION}"

# Apply permissions and exact source mtimes before copying the payload. Exporter rewriting only clamps NEWER times;
# a file retained in an existing checkout can predate the commit, unlike the same file in a fresh checkout.
# Doing this in the build stage also avoids a runtime overlay copy-up of the entire payload.
RUN chmod -R a+rX /app/publish /app/replay-runner \
    && if [ -n "${SOURCE_DATE_EPOCH}" ]; then \
        find /app/publish /app/replay-runner -exec touch -h -d "@${SOURCE_DATE_EPOCH}" {} +; \
    fi

# Export exactly the image's CameraAgent payload for clean native repeatability checks.
FROM scratch AS cameraagent-publish
COPY --from=build /app/publish /

# Stage 2: Runtime
FROM ${DOTNET_ASPNET_IMAGE} AS runtime-base
WORKDIR /app
ARG TARGETARCH

# Install health-check and ASI SDK runtime dependencies. The proprietary SDK is mounted separately.
# Freeze package bytes for both native architectures. Advance this snapshot with dependency updates;
# never replace it with a moving mirror, even when the base-image digest remains pinned.
# The x64 sandbox needs the systemd-run client and its version-matched shared library.
RUN sed -i -E 's@https?://[^ ]*(archive.ubuntu.com/ubuntu/?|security.ubuntu.com/ubuntu/?|ports.ubuntu.com/ubuntu-ports/?)@https://snapshot.ubuntu.com/ubuntu/20261125T000000Z@g' /etc/apt/sources.list.d/ubuntu.sources \
    && awk '/^URIs:/ { count++; if (NF < 2) bad=1; for (i=2; i<=NF; i++) if ($i !~ /^https:\/\/snapshot\.ubuntu\.com\/ubuntu\/[0-9]+T[0-9]+Z\/?$/) bad=1 } END { exit (count == 0 || bad) }' /etc/apt/sources.list.d/ubuntu.sources \
    && apt-get -o Acquire::Check-Valid-Until=false update \
    && apt-get install -y --no-install-recommends curl libusb-1.0-0 \
    && case "${TARGETARCH}" in \
        amd64) \
            apt-get install -y --no-install-recommends bubblewrap busybox-static util-linux libsystemd-shared \
            && staging="$(mktemp -d)" \
            && chown _apt "$staging" \
            && (cd "$staging" \
                && apt-get download "systemd=$(dpkg-query -W -f='${Version}' libsystemd-shared)" \
                && dpkg-deb --extract ./systemd_*.deb ./package \
                && install -m 0755 ./package/usr/bin/systemd-run /usr/bin/systemd-run) \
            && rm -rf "$staging" \
            && install -d -m 0755 /usr/share/hvo/custom-script-sandbox \
            && { printf '%s\n' hvo-custom-script-linux-x64-v4 \
                 && sha256sum /usr/bin/bwrap /usr/bin/busybox /usr/bin/prlimit /usr/bin/systemd-run; \
               } > /usr/share/hvo/custom-script-sandbox/prerequisites.sha256 \
            && chmod 0444 /usr/share/hvo/custom-script-sandbox/prerequisites.sha256 ;; \
        arm64) ;; \
        *) exit 64 ;; \
       esac \
    && rm -rf /var/lib/apt/lists/* /var/cache/apt/* /var/cache/ldconfig/aux-cache \
    && rm -f /var/lib/dpkg/status-old /var/lib/apt/extended_states \
    && find /var/log -type f -delete

# Copy published application. The build stage already applied the runtime permissions.
COPY --from=build /app/publish .
COPY --from=build /app/replay-runner /app/replay-runner

FROM runtime-base AS runtime-arm64

FROM runtime-base AS runtime-amd64
# The verifier checks package integrity. Availability still requires a successful non-root systemd scope probe.
ENV HVO_CUSTOM_SCRIPT_PACKAGE="hvo-custom-script-linux-x64-v4"
RUN ["dotnet", "HVO.SkyMonitor.CameraAgent.dll", "--verify-custom-script-package"]
LABEL io.hvo.skymonitor.custom-script-package="hvo-custom-script-linux-x64-v4"

FROM runtime-${TARGETARCH}

# Declared after the payload so that the package install stays cached across revisions. The version label is set
# explicitly so it never inherits the base image's operating-system version.
#
# The state-contract label identifies the fresh-install baseline for CameraAgent lifecycle operations.
# The catalog-manifest-version label identifies the highest supported catalog manifest. The v4
# catalog contract covers HYG 4.4, the composed HYG 4.4 + OpenNGC catalog, and standalone OpenNGC.
# The state-contracts label is the image's state contract (install contract section 6), which
# release.json's stateContracts.cameraAgent repeats: for each SQLite store an instance keeps,
# the schema this image writes and the schemas it reads. CameraAgentStateContractsLabelTests
# keeps it equal to the schema each store records when this image creates it. The created
# label is the release's created time, which only a release build passes (scripts/release:assets).
# The configuration-defaults label is the newest installer configuration-default generation this
# image runs (Refs #1779). A re-run of an existing install adopts a generation that needs the image's
# support, such as installer-defaults-2's cloud steps (which need Refs #1777), only on an image that
# declares it; CameraConfigurationDefaultsTests keeps it in step with the installer's registry.
ARG HVO_VERSION
ARG HVO_SOURCE_REVISION
ARG HVO_CREATED
LABEL io.hvo.skymonitor.component="CameraAgent" \
      io.hvo.skymonitor.state-contract="cameraagent-silo-state-v1" \
      io.hvo.skymonitor.identity-migration="20261128144428_InitialIdentity" \
      io.hvo.skymonitor.raw-ingress-schema="1" \
      io.hvo.skymonitor.catalog-manifest-version="4" \
      io.hvo.skymonitor.configuration-contract="cameraagent-install-v1" \
      io.hvo.skymonitor.configuration-defaults="installer-defaults-2" \
      io.hvo.skymonitor.catalog-contract="hvo-approved-catalogs-v4" \
      io.hvo.skymonitor.replay-runner-contract="local-replay-runner-v1" \
      io.hvo.skymonitor.first-boot-contract="cameraagent-first-boot-pause-v1" \
      io.hvo.skymonitor.state-contracts="{\"identity\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"rawIngress\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"causalSatellite\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"siloPublication\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"siloCatalog\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"environmentalObservations\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"timeLapses\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"nightlyProducts\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"localAutomations\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"orbitalElements\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"spaceWeather\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"calibrationFamilies\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"siloArchive\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"retainedIntegrity\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}},\"retainedValidation\":{\"writes\":1,\"reads\":{\"min\":1,\"max\":1}}}" \
      org.opencontainers.image.version="${HVO_VERSION}" \
      org.opencontainers.image.revision="${HVO_SOURCE_REVISION}" \
      org.opencontainers.image.created="${HVO_CREATED}"

# URLS owns the HTTP binding; clear the runtime image's inherited port default.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS= \
    ASPNETCORE_URLS=http://+:8080

# Expose port
EXPOSE 8080

# Health check
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
    CMD curl -f http://localhost:8080/health || exit 1

# Run application
ENTRYPOINT ["dotnet", "HVO.SkyMonitor.CameraAgent.dll"]
