# The contracts: the API's C# surface, OpenAPI document and TS client, and the device contract's C# records and
# JSON Schema, all under /repo/artifacts.
FROM oven/bun:1.4.3 AS spec
WORKDIR /repo/src/spec
COPY src/spec/ ./
RUN bun install --frozen-lockfile
RUN bun run build

# The SPA (src/frontend/dist); it ships as static files in the app's wwwroot.
# DELETE-WITH-THE-FRONTEND: this stage and the wwwroot COPY below.
FROM oven/bun:1.4.3 AS frontend
WORKDIR /repo/src/frontend
COPY src/frontend/package.json src/frontend/bun.lock ./
RUN bun install --frozen-lockfile
COPY src/frontend/ ./
COPY --from=spec /repo/artifacts/clients ../../artifacts/clients
RUN bun run build

# wkvm and olve (the shared sign-in, src/olve/), one binary each per platform, served at
# /download/<asset> by this image (Distribution/). VERSION is the pipeline run's version (the build
# step's versionArg); a local build reports `image`, source `dev`.
FROM oven/bun:1.4.3 AS cli
WORKDIR /repo/src/olve
COPY src/olve/package.json src/olve/bun.lock ./
RUN bun install --frozen-lockfile
COPY src/olve/ ./
WORKDIR /repo/src/cli
COPY src/cli/package.json src/cli/bun.lock ./
RUN bun install --frozen-lockfile
COPY src/cli/ ./
COPY --from=spec /repo/artifacts/clients ../../artifacts/clients
ARG VERSION=image
RUN for target in linux-x64 linux-arm64 darwin-arm64 darwin-x64 windows-x64; do \
      suffix="$target"; [ "$target" = windows-x64 ] && suffix=win-x64.exe; \
      bun build src/main.ts --compile --minify --target="bun-$target" \
        --define "process.env.WKVM_VERSION=\"$VERSION\"" --outfile "../../artifacts/cli/wkvm-$suffix" || exit 1; \
      (cd ../olve && bun build src/main.ts --compile --minify --target="bun-$target" \
        --define "process.env.OLVE_VERSION=\"$VERSION\"" --outfile "../../artifacts/cli/olve-$suffix") || exit 1; \
    done

# An exact SDK tag, the same as the pipeline's (.pipelines/lib/toolchain.ts).
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute AS build
RUN apt-get update && apt-get install -y clang zlib1g-dev
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY src/backend/Olve.WebKVM/Olve.WebKVM.csproj src/backend/Olve.WebKVM/
COPY src/backend/Olve.WebKVM.DeviceLink/Olve.WebKVM.DeviceLink.csproj src/backend/Olve.WebKVM.DeviceLink/
RUN dotnet restore src/backend/Olve.WebKVM -r linux-x64

COPY src/backend/Olve.WebKVM/ src/backend/Olve.WebKVM/
COPY src/backend/Olve.WebKVM.DeviceLink/ src/backend/Olve.WebKVM.DeviceLink/
COPY src/spec/main.tsp src/spec/
COPY src/spec/device/main.tsp src/spec/device/
COPY --from=spec /repo/artifacts artifacts
# The same run version as wkvm's (see the cli stage).
ARG VERSION=0.0.0
RUN dotnet publish src/backend/Olve.WebKVM -c Release -r linux-x64 -o /app -p:SkipSpecGen=true -p:Version=$VERSION

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /app .
# Static SPA served at / by UseStaticFiles + the index fallback (see Program.cs).
COPY --from=frontend /repo/src/frontend/dist ./wwwroot
COPY --from=cli /repo/artifacts/cli ./cli
# The XIAO firmware this image ships (Devices:FirmwareDirectory): the pipeline's firmware-build puts it in
# firmware/dist; a local build has only its README there, and ships none.
COPY firmware/dist/ ./firmware/

ENTRYPOINT ["./Olve.WebKVM"]
