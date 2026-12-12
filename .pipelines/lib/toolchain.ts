import type { Ctx } from '@olivervea/pipelines';

/** An exact SDK tag: a node's cached `11.0-resolute` can be months old, and its AOT compiler then fails restore on a known vulnerability (NU1903). Same as the Dockerfile's. */
export const DOTNET_SDK_IMAGE = 'mcr.microsoft.com/dotnet/sdk:11.0.100-resolute';

// Leftover MSBuild nodes and the compiler server would hold the step's output pipe open after dotnet exits.
export const DOTNET_ENV = {
  MSBUILDDISABLENODEREUSE: '1',
  UseSharedCompilation: 'false',
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
};

/** Bun (the contract and the frontend), pinned to the version the repo's lockfiles were made with, and any other apt `packages` the step needs. */
export async function installBun(ctx: Ctx, ...packages: string[]) {
  await ctx.sh(
    `apt-get update -qq && apt-get install -y -qq unzip ${packages.join(' ')} >/dev/null`,
  );
  await ctx.sh(
    'curl -fsSL https://bun.sh/install | BUN_INSTALL=/usr/local bash -s bun-v1.4.3',
  );
}

/** What the Dockerfile's build stage adds to the SDK image for Native AOT. */
export const AOT_PACKAGES = ['clang', 'zlib1g-dev'];

/**
 * The firmware image's builder: ESP-IDF v5.5.6 (the bootloader and SDK the XIAOs run), pinned by digest. Its
 * reference is part of the firmware's version (tools/firmware-version.sh), so a new builder builds new firmware.
 */
export const FIRMWARE_BUILDER_IMAGE =
  'espressif/idf:v5.5.6@sha256:851f136a2c09cf17c13e952b9975606d7d1050be1480b1fd82c7ea4bce78cfb3';

/** rustup for the firmware's host tests; firmware/rust-toolchain.toml then installs its pinned nightly. */
export const RUST_IMAGE = 'rust:1.100.0-slim-trixie';
