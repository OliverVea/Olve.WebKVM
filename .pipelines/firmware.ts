import { readFile, writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import {
  HelmRelease,
  implement,
  serviceUrl,
  Source,
  step,
  type Ctx,
} from '@olivervea/pipelines';
import { BETA_TOKEN, FIRMWARE_EMU, IMAGE } from './config';
import { FIRMWARE_BUILDER_IMAGE, installBun } from './lib/toolchain';

const OCI_MANIFEST = 'application/vnd.oci.image.manifest.v1+json';
const LAYER = 'application/vnd.oci.image.layer.v1.tar+gzip';
const EMPTY_CONFIG = 'application/vnd.oci.empty.v1+json';

const sha256 = (bytes: Uint8Array) =>
  `sha256:${createHash('sha256').update(bytes).digest('hex')}`;

/**
 * Built firmware kept in the registry next to the app image (`<image.repository>-firmware:<version>`), as an OCI
 * artifact whose one layer is `firmware/dist/` as a tar.gz. The version is a hash of the firmware's inputs, so a
 * hit holds exactly the bytes this tree would build.
 */
class FirmwareCache {
  private readonly base: string;
  private readonly tag: string;

  constructor(
    private readonly ctx: Ctx,
    repository: string,
    version: string,
  ) {
    const slash = repository.indexOf('/');
    this.base = `https://${repository.slice(0, slash)}/v2/${repository.slice(slash + 1)}-firmware`;
    this.tag = version.replace(/[^A-Za-z0-9_.-]/g, '-');
  }

  /** The cached `dist.tar.gz`, or null when there is none (or the registry can't be read). */
  async pull(): Promise<Uint8Array | null> {
    try {
      const manifest = await this.ctx.http.fetch(`${this.base}/manifests/${this.tag}`, {
        headers: { Accept: OCI_MANIFEST },
      });
      if (!manifest.ok) return null;
      const { layers } = (await manifest.json()) as { layers: { digest: string }[] };
      const blob = await this.ctx.http.fetch(`${this.base}/blobs/${layers[0]!.digest}`);
      if (!blob.ok) return null;
      const bytes = new Uint8Array(await blob.arrayBuffer());
      return sha256(bytes) === layers[0]!.digest ? bytes : null;
    } catch (error) {
      this.ctx.log('the firmware cache could not be read; building', {
        error: String(error),
      });
      return null;
    }
  }

  /** Whether the tag exists (false when the registry can't be read). */
  async exists(): Promise<boolean> {
    try {
      const res = await this.ctx.http.fetch(`${this.base}/manifests/${this.tag}`, {
        method: 'HEAD',
        headers: { Accept: OCI_MANIFEST },
      });
      return res.ok;
    } catch {
      return false;
    }
  }

  /** Stores `dist.tar.gz` (or another one-layer artifact); a failure is logged, never fatal. */
  async push(tarGz: Uint8Array, layerType = LAYER) {
    try {
      const config = new TextEncoder().encode('{}');
      const layer = await this.blob(tarGz);
      const empty = await this.blob(config);
      const manifest = JSON.stringify({
        schemaVersion: 2,
        mediaType: OCI_MANIFEST,
        artifactType: 'application/vnd.olve.webkvm.firmware.v1',
        config: { mediaType: EMPTY_CONFIG, digest: empty, size: config.length },
        layers: [{ mediaType: layerType, digest: layer, size: tarGz.length }],
      });
      const put = await this.ctx.http.fetch(`${this.base}/manifests/${this.tag}`, {
        method: 'PUT',
        headers: { 'Content-Type': OCI_MANIFEST },
        body: manifest,
      });
      if (!put.ok) throw new Error(`manifest: HTTP ${put.status}`);
      this.ctx.log('firmware cached', { tag: this.tag });
    } catch (error) {
      this.ctx.log('the firmware could not be cached', { error: String(error) });
    }
  }

  private async blob(bytes: Uint8Array): Promise<string> {
    const digest = sha256(bytes);
    if (
      (await this.ctx.http.fetch(`${this.base}/blobs/${digest}`, { method: 'HEAD' })).ok
    )
      return digest;
    const start = await this.ctx.http.fetch(`${this.base}/blobs/uploads/`, {
      method: 'POST',
    });
    const location = start.headers.get('Location');
    if (start.status !== 202 || !location)
      throw new Error(`upload: HTTP ${start.status}`);
    const url = new URL(location, this.base);
    url.searchParams.set('digest', digest);
    const put = await this.ctx.http.fetch(url.toString(), {
      method: 'PUT',
      headers: { 'Content-Type': 'application/octet-stream' },
      body: bytes,
    });
    if (put.status !== 201) throw new Error(`blob: HTTP ${put.status}`);
    return digest;
  }
}

// Rust (the nightly firmware/rust-toolchain.toml pins, and ldproxy), and libclang for esp-idf-sys's bindgen, on the
// ESP-IDF image, whose IDF the build uses instead of downloading one (tools/firmware-build.sh).
const PREPARE = `
set -eu
apt-get update -qq
apt-get install -y -qq --no-install-recommends libclang-dev >/dev/null
curl -fsSL https://sh.rustup.rs | sh -s -- -y -q --profile minimal --default-toolchain none
. "$HOME/.cargo/env"
cd firmware/xiao && cargo install -q --locked ldproxy
`;

/**
 * Builds the firmware's release image and its `-next` twin (tools/firmware-build.sh) into `firmware/dist/` of the
 * tree, which the app image then ships (Devices:FirmwareDirectory). The same firmware inputs give the same version
 * (tools/firmware-version.sh), and a version built before comes from the registry instead of being built again.
 * The output is the commit's tree with the firmware in it: the image build reads that, not the plain source.
 */
export const firmwareBuild = implement(
  step({
    name: 'firmware-build',
    description:
      "Builds the XIAO firmware image and its -next twin with ESP-IDF v5.5.6 (tools/firmware-build.sh), or takes them from the registry when this version (a hash of the firmware's inputs) was built before, and puts them into firmware/dist of the tree the app image is built from.",
    image: FIRMWARE_BUILDER_IMAGE,
    input: { source: Source },
    output: Source,
    config: [IMAGE],
    timeoutSeconds: 3600,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    const env = { FIRMWARE_RECIPE: FIRMWARE_BUILDER_IMAGE };
    const version = await ctx.sh.text('bash tools/firmware-version.sh', {
      cwd: tree,
      env,
    });
    const cache = new FirmwareCache(ctx, ctx.config.image.repository, version);
    const archive = `${ctx.tmpDir}/dist.tar.gz`;
    const cached = await cache.pull();
    if (cached) {
      await writeFile(archive, cached);
      await ctx.sh(`tar -xzf ${archive} -C firmware/dist`, { cwd: tree });
      ctx.log('firmware from the cache', { version });
    } else {
      await installBun(ctx);
      await ctx.sh(PREPARE, { cwd: tree });
      // The ESP-IDF build (about 1 GB) goes to the container's own filesystem: the step's work volume is limited to
      // 1 GiB and evicts the pod. A link, not CARGO_TARGET_DIR: esp-idf-sys finds the crate's components (the
      // websocket client) from the target directory's parent.
      await ctx.sh(
        'mkdir -p /var/tmp/xiao-target && ln -sfn /var/tmp/xiao-target firmware/xiao/target',
        {
          cwd: tree,
        },
      );
      await ctx.sh(
        // The step's log keeps stderr: the build's own output goes there too. Under the pod's shell export.sh can't
        // find its own path; IDF_PATH_FORCE makes it take the image's IDF_PATH.
        'export IDF_PATH_FORCE=1 && . "$IDF_PATH/export.sh" 1>&2 && . "$HOME/.cargo/env" && bash tools/firmware-build.sh firmware/dist 1>&2',
        { cwd: tree, env, idleTimeoutSeconds: 900 },
      );
      await ctx.sh(
        `tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -czf ${archive} -C firmware/dist firmware.bin firmware.json next bootloader.bin partition-table.bin`,
        { cwd: tree },
      );
      await cache.push(new Uint8Array(await readFile(archive)));
      // Only the tree and its firmware go on to the image build.
      await ctx.sh(
        'rm -rf firmware/xiao/target firmware/protocol/target src/spec/node_modules artifacts',
        {
          cwd: tree,
        },
      );
    }
    const manifest = await ctx.readJson<{ version: string; sha256: string }>(
      `${tree}/firmware/dist/firmware.json`,
    );
    if (manifest.version !== version) {
      throw new Error(`firmware/dist holds ${manifest.version}, not ${version}`);
    }
    ctx.log('firmware ready', {
      version,
      sha256: manifest.sha256,
      cached: cached !== null,
    });
    return {
      repo: source.repo,
      sha: source.sha,
      tree: await ctx.output.dir(tree, { name: 'tree' }),
    };
  },
);

// esp-emu, the ESP32 emulator the firmware's emulated OTA tests run on: pinned by version and by SHA-256.
const EMULATOR = {
  url: 'https://github.com/espressif/esp-emulator/releases/download/v1.5.0/esp-emu-1.5.0-x86_64-unknown-linux-gnu.tar.gz',
  sha256: '6913e0dca08023ed0e298499a05ef05518feecfca8c6812ca93ebd9fe5adb9c9',
  binary: 'esp-emu-1.5.0-x86_64-unknown-linux-gnu/esp-emu',
};

/**
 * What firmware-emu tests, as one key: the release image and the `-next` image it updates from (app, bootloader and
 * partition table), the emulator, and the harness that drives it. A pass leaves a marker under this key in the
 * firmware registry (`<image.repository>-firmware:emu-passed-<key>`), so a run with the same key skips the step:
 * WebKVM's side of the update is then still exercised by beta-device's virtual XIAO against the new beta server.
 */
async function emuKey(tree: string): Promise<string> {
  const h = createHash('sha256');
  const dist = `${tree}/firmware/dist`;
  const files = [
    `${dist}/firmware.bin`,
    `${dist}/next/firmware.bin`,
    `${dist}/bootloader.bin`,
    `${dist}/partition-table.bin`,
    `${tree}/tools/firmware-emu.py`,
    `${tree}/src/deploy/helm/files/virtual-xiao/webkvm_device.py`,
  ];
  h.update(`emulator ${EMULATOR.sha256}\n`);
  for (const f of files) {
    h.update(`${f.slice(tree.length)} `);
    h.update(
      createHash('sha256')
        .update(await readFile(f))
        .digest('hex') + '\n',
    );
  }
  return h.digest('hex').slice(0, 32);
}

/**
 * The release image's OTA and rollback on esp-emu against beta (tools/firmware-emu.py): a device set up with
 * beta's machine token boots the `-next` image, and beta updates it to the image it ships, with resets standing in
 * for power cuts mid-download, after the boot slot is set, during the trial and after the confirm; otadata is read
 * back after each. Skipped when it passed before on the same images, emulator and harness (`emuKey`). Fails while
 * `firmwareEmu.linkHost` is unset: beta-device runs only after this step passed or was skipped that way.
 */
export const firmwareEmu = implement(
  step({
    name: 'firmware-emu',
    description:
      "Runs the release firmware on esp-emu against beta (tools/firmware-emu.py): an emulated device on the -next image is updated by beta to the shipped one, with resets mid-download, after the boot slot is set, during the trial and after the confirm, otadata read back after each; and a held update's reported app and bootloader hashes. Skipped when it passed before on the same release and -next images, esp-emu and harness (a marker in the firmware registry). Fails while firmwareEmu.linkHost is unset: beta-device runs only after it passed.",
    image: FIRMWARE_BUILDER_IMAGE,
    input: { firmware: Source, release: HelmRelease },
    secrets: [BETA_TOKEN],
    config: [FIRMWARE_EMU, IMAGE],
    timeoutSeconds: 1800,
  }),
  async ({ firmware, release }, ctx) => {
    const tree = await ctx.files.fetch(firmware.tree);
    const key = await emuKey(tree);
    const passed = new FirmwareCache(
      ctx,
      ctx.config.image.repository,
      `emu-passed-${key}`,
    );
    if (await passed.exists())
      return ctx.skip(
        `passed before on the same release and -next images, esp-emu and harness (emu-passed-${key})`,
      );
    const linkHost = ctx.config.firmwareEmu?.linkHost;
    // A failure, not a skip: a skipped step would let the run on to beta-device and prod with the OTA never emulated.
    if (!linkHost)
      throw new Error(
        'firmwareEmu.linkHost is unset: the emulated OTA must pass before beta-device',
      );
    const manifest = await ctx.readJson<{ version: string }>(
      `${tree}/firmware/dist/firmware.json`,
    );
    const emu = `${ctx.tmpDir}/emu`;
    await ctx.sh(
      `set -eu
mkdir -p ${emu} && cd ${emu}
curl -fsSL -o emu.tar.gz ${EMULATOR.url}
echo "${EMULATOR.sha256}  emu.tar.gz" | sha256sum -c -
tar -xzf emu.tar.gz`,
    );
    const dist = `${tree}/firmware/dist`;
    await ctx.sh(`cp ${dist}/bootloader.bin ${dist}/partition-table.bin ${dist}/next/`);
    const url = release.url ?? serviceUrl(release);
    await ctx.sh(
      `export IDF_PATH_FORCE=1 && . "$IDF_PATH/export.sh" 1>&2 && python tools/firmware-emu.py --emu ${emu}/${EMULATOR.binary} --api ${url} --link-host ${linkHost} --old firmware/dist/next --new-dir firmware/dist --new-version '${manifest.version}' --token-env BETA_TOKEN --work ${ctx.tmpDir}/work 1>&2`,
      { cwd: tree, env: { BETA_TOKEN: ctx.secrets.BETA_TOKEN }, idleTimeoutSeconds: 600 },
    );
    ctx.log('emulated OTA cases passed', { version: manifest.version });
    await passed.push(
      new TextEncoder().encode(
        JSON.stringify({
          version: manifest.version,
          emulator: EMULATOR.url,
          run: ctx.run.number,
        }),
      ),
      'application/vnd.olve.webkvm.emu-pass.v1+json',
    );
  },
);
