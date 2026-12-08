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

# wkvm, one binary per platform, served at /download/<asset> by this image (Distribution/). The image
# build has no version input, so they report `wkvm image` (from source it is `wkvm dev`).
FROM oven/bun:1.4.3 AS cli
WORKDIR /repo/src/cli
COPY src/cli/package.json src/cli/bun.lock ./
RUN bun install --frozen-lockfile
COPY src/cli/ ./
COPY --from=spec /repo/artifacts/clients ../../artifacts/clients
RUN for target in linux-x64 linux-arm64 darwin-arm64 darwin-x64 windows-x64; do \
      out="wkvm-$target"; [ "$target" = windows-x64 ] && out=wkvm-win-x64.exe; \
      bun build src/main.ts --compile --minify --target="bun-$target" \
        --define 'process.env.WKVM_VERSION="image"' --outfile "../../artifacts/cli/$out" || exit 1; \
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
RUN dotnet publish src/backend/Olve.WebKVM -c Release -r linux-x64 -o /app -p:SkipSpecGen=true

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /app .
# Static SPA served at / by UseStaticFiles + the index fallback (see Program.cs).
COPY --from=frontend /repo/src/frontend/dist ./wwwroot
COPY --from=cli /repo/artifacts/cli ./cli

ENTRYPOINT ["./Olve.WebKVM"]
