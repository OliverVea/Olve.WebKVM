import { chmodSync, renameSync, writeFileSync } from 'node:fs';
import { cliDownloadsDownload } from '@api/index';
import { call } from '../api';
import { VERSION } from '../cli';
import { CliError, describe } from '../errors';
import type { Command } from '../registry';

/** The download for the platform this binary runs on, as install.sh and install.ps1 pick it. */
export function assetFor(platform: string, arch: string): string | undefined {
  const key = `${platform}-${arch}`;
  return {
    'linux-x64': 'wkvm-linux-x64',
    'linux-arm64': 'wkvm-linux-arm64',
    'darwin-arm64': 'wkvm-darwin-arm64',
    'darwin-x64': 'wkvm-darwin-x64',
    'win32-x64': 'wkvm-win-x64.exe',
  }[key];
}

export const updateCommand: Command = {
  noun: 'update',
  summary:
    "Replace this wkvm with the profile's server build (the one /install.sh installs)",
  detail: `wkvm update

  Downloads the wkvm the server was built with (GET /download/<asset>) and replaces this binary
  with it, so wkvm matches the server's contract. From source (bun run) there is nothing to replace.`,
  async run(ctx) {
    const asset = assetFor(process.platform, process.arch);
    if (!asset)
      throw new CliError(`No wkvm is published for ${process.platform}-${process.arch}.`);
    if (VERSION === 'dev')
      throw new CliError('This wkvm runs from source: there is no binary to replace.');
    const bytes = await call(
      cliDownloadsDownload({ client: ctx.api, path: { asset }, parseAs: 'arrayBuffer' }),
    );
    const target = process.execPath;
    const temp = `${target}.new`;
    try {
      writeFileSync(temp, new Uint8Array(bytes as unknown as ArrayBuffer));
      chmodSync(temp, 0o755);
      renameSync(temp, target);
    } catch (error) {
      throw new CliError(`Could not replace ${target}: ${describe(error)}`);
    }
    ctx.out.emit({ asset, path: target }, () =>
      ctx.out.line(`Updated ${target} from ${ctx.apiUrl}.`),
    );
  },
};
