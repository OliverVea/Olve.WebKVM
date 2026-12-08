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

ENTRYPOINT ["./Olve.WebKVM"]
