import { chmodSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';

/**
 * Puts `bytes` at `target`, the running wkvm. Windows can't overwrite a running exe (this one, or a `wkvm watch`
 * elsewhere) but can rename it, so there the old one goes aside as `<name>.<time>.old` first; copies no process
 * runs any more are removed on the next replace. Elsewhere the new file is renamed over the old.
 */
export function replaceBinary(
  target: string,
  bytes: Uint8Array,
  platform: NodeJS.Platform = process.platform,
  now: number = Date.now(),
): void {
  const temp = `${target}.new`;
  writeFileSync(temp, bytes);
  chmodSync(temp, 0o755);
  if (platform === 'win32') {
    removeOldCopies(target);
    renameSync(target, `${target}.${now}.old`);
  }
  renameSync(temp, target);
}

function removeOldCopies(target: string): void {
  const dir = dirname(target);
  const prefix = `${basename(target)}.`;
  for (const name of readdirSync(dir))
    if (name.startsWith(prefix) && name.endsWith('.old'))
      try {
        rmSync(join(dir, name));
      } catch {
        // Still running: the next replace removes it.
      }
}
