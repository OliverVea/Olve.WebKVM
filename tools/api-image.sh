#!/usr/bin/env bash
# The AOT check: in-process API tests run JIT, so serialization gaps only a trimmed native binary has
# (a missing JsonSerializable, reflection) show up here or on beta. Starts the app twice and runs the API
# tests against both in base-URL mode: on the InMemory driver, where they may press the switches they
# create and set up fake devices, and on the ESPHome driver with the fake XIAOs' test credentials
# (EspHomeTests). Both listen on 127.0.0.1 at a free port, where the tests' fake XIAOs are too. Then the wkvm
# scenarios (tools/cli-scenarios.sh) install wkvm from the InMemory app and run against it, presses included.
#
#   tools/api-image.sh            builds the Docker image and runs it (needs Docker, on Linux: host networking)
#   tools/api-image.sh --native   publishes the AOT binary as the Dockerfile does, with the SPA in its wwwroot,
#                                 and runs it here: the pipeline's image-test, since a step pod has no Docker.
#                                 Needs bun, and clang and zlib1g-dev as the Dockerfile's build stage does
set -euo pipefail
cd "$(dirname "$0")/.."

mode="${1:-}"
case "$mode" in
  "" | --native) ;;
  *) echo "usage: tools/api-image.sh [--native]" >&2; exit 2 ;;
esac

key="api-image-test-signing-key-that-is-long-enough"
auth=(Auth__SigningKey="$key" Auth__Authority=api-test Auth__Audience=api-test)
# A machine token of this run's own for the wkvm scenarios: the app gets only its sha256.
scenario_token="olve-webkvm_$(head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n')"
scenario_hash=$(printf '%s' "$scenario_token" | sha256sum | cut -d' ' -f1)
# FakeXiao's test credentials (src/backend/Olve.WebKVM.ApiTests/FakeXiao.cs).
xiao=(Kvm__EspHome__Username=apitest Kvm__EspHome__Password=apitest-xiao-password)

declare -A started
if [[ "$mode" == "--native" ]]; then
  app=$(mktemp -d)
  logs=$(mktemp -d)
  trap 'kill "${started[@]}" 2>/dev/null || true; wait 2>/dev/null || true; rm -rf "$app" "$logs"' EXIT
  deps() { [[ -d node_modules ]] || bun install --frozen-lockfile; }
  (cd src/spec && deps && bun run build >/dev/null)
  # A step pod's workspace holds 1 GiB: the frontend's packages go once dist/ is built, unless they were here before.
  frontend_deps=$([[ -d src/frontend/node_modules ]] && echo kept || true)
  (cd src/frontend && deps && bun run build)
  [[ -n "$frontend_deps" ]] || rm -rf src/frontend/node_modules
  dotnet publish src/backend/Olve.WebKVM -c Release -r linux-x64 -o "$app" -p:SkipSpecGen=true -v q -nologo
  # Into the wwwroot the publish made for the OpenAPI document, as the Dockerfile's COPY does.
  mkdir -p "$app/wwwroot"
  cp -r src/frontend/dist/. "$app/wwwroot/"
  # This platform's wkvm and olve, where the Dockerfile's cli stage puts every platform's, for /download.
  (cd src/cli && deps && bun build src/main.ts --compile --minify --outfile "$app/cli/wkvm-linux-x64" >/dev/null)
  (cd src/cli && bun build node_modules/@olivervea/olve-session/src/main.ts --compile --minify --outfile "$app/cli/olve-linux-x64" >/dev/null)
  start() {
    local name=$1
    shift
    (cd "$app" && exec env Host=127.0.0.1 Port=0 "$@" ./Olve.WebKVM) >"$logs/$name.log" 2>&1 &
    started[$name]=$!
  }
  log() { cat "$logs/$1.log"; }
else
  # A tag of its own, so two checkouts testing at once don't run each other's image.
  image="olve-webkvm:api-test-$$"
  docker build -t "$image" .
  trap 'docker rm -f "${started[@]}" >/dev/null 2>&1 || true; docker rmi "$image" >/dev/null 2>&1 || true' EXIT
  start() {
    local name=$1 kv args=()
    shift
    for kv in Host=127.0.0.1 Port=0 "$@"; do args+=(-e "$kv"); done
    started[$name]=$(docker run -d --network host "${args[@]}" "$image")
  }
  log() { docker logs "${started[$1]}" 2>&1; }
fi

# The address an app started with Port=0 listens on, from its log.
listening() {
  local address
  for _ in $(seq 120); do
    address=$(log "$1" | grep -oE 'Now listening on: http://[0-9.]+:[0-9]+' | head -n1 | cut -d' ' -f4 || true)
    if [[ -n "$address" ]]; then
      echo "$address"
      return
    fi
    sleep 0.5
  done
  echo "The $1 app didn't start listening:" >&2
  log "$1" >&2
  return 1
}

start inmemory "${auth[@]}" Kvm__Driver=InMemory
start esphome "${auth[@]}" Kvm__Driver=EspHome "${xiao[@]}"
# For wkvm: each switch acts like a KC-KVM842, its serial log telling the HDMI signal (the signal scenarios).
start simulated "${auth[@]}" Kvm__Driver=InMemory Kvm__InMemory__Simulate=true Auth__Tokens__scenarios="$scenario_hash"
url=$(listening inmemory)
esphome_url=$(listening esphome)
simulated_url=$(listening simulated)
# The PWA and caching tests skip on a target without the SPA; here it must be there.
curl -fsS -o /dev/null "$url/" || { echo "The app serves no SPA at $url/" >&2; exit 1; }

# The InMemory driver drives no hardware, so API_MAY_PRESS=1 lets the tests press the switches they create, and
# API_FAKE_DEVICES=1 lets them set up fake devices on the device link.
API_BASE_URL="$url" API_ESPHOME_BASE_URL="$esphome_url" \
  API_SIGNING_KEY="$key" API_ISSUER=api-test API_AUDIENCE=api-test API_MAY_PRESS=1 API_FAKE_DEVICES=1 \
  dotnet test --project src/backend/Olve.WebKVM.ApiTests

# wkvm from the app's own /download, against the simulating InMemory app: it drives no hardware, so the @presses
# scenarios run.
WKVM_TOKEN="$scenario_token" WKVM_SCENARIO_MAY_PRESS=1 tools/cli-scenarios.sh "$simulated_url"
