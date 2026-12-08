import { describe, expect, test } from 'bun:test';
import { mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { replaceBinary } from '../src/replace';

const dirWith = (files: Record<string, string>) => {
  const dir = mkdtempSync(join(tmpdir(), 'wkvm-replace-'));
  for (const [name, text] of Object.entries(files)) writeFileSync(join(dir, name), text);
  return dir;
};

describe('replacing the wkvm binary', () => {
  // Catches: wkvm update failing on Windows, where a running exe can be renamed but not overwritten.
  test('on Windows the running binary is renamed aside before the new one takes its name', () => {
    const dir = dirWith({ 'wkvm.exe': 'old', 'wkvm.exe.1.old': 'older' });
    const target = join(dir, 'wkvm.exe');
    replaceBinary(target, new TextEncoder().encode('new'), 'win32', 2);
    expect(readFileSync(target, 'utf8')).toBe('new');
    expect(readdirSync(dir).sort()).toEqual(['wkvm.exe', 'wkvm.exe.2.old']);
    expect(readFileSync(join(dir, 'wkvm.exe.2.old'), 'utf8')).toBe('old');
  });

  test('elsewhere the new binary replaces the old in place', () => {
    const dir = dirWith({ wkvm: 'old' });
    const target = join(dir, 'wkvm');
    replaceBinary(target, new TextEncoder().encode('new'), 'linux');
    expect(readFileSync(target, 'utf8')).toBe('new');
    expect(readdirSync(dir)).toEqual(['wkvm']);
  });
});
