import { describe, expect, test } from 'bun:test';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { browserCommand } from '../src/browser';

const url =
  'https://kvm-beta.ovea.pro/dex/auth?response_type=code&client_id=olve-webkvm&redirect_uri=http%3A%2F%2F127.0.0.1%3A48671%2Fcallback&scope=openid+profile+email+offline_access&state=s&code_challenge=c&code_challenge_method=S256';

describe('opening the browser', () => {
  test.each(['win32', 'darwin', 'linux'] as const)(
    'on %s the URL reaches the opener whole, every query parameter with it',
    (platform) => {
      const command = browserCommand(platform, url);
      const launched = new URL(command.at(-1)!);
      expect(launched.href).toBe(url);
      expect([...launched.searchParams.keys()]).toEqual([
        'response_type',
        'client_id',
        'redirect_uri',
        'scope',
        'state',
        'code_challenge',
        'code_challenge_method',
      ]);
    },
  );

  test("on Windows it doesn't go through cmd, which ends a command at each &", () => {
    expect(browserCommand('win32', url)).toEqual([
      'rundll32',
      'url.dll,FileProtocolHandler',
      url,
    ]);
  });
});

describe('console output', () => {
  // Windows PowerShell 5.1 shows UTF-8 in its own code page ("…" became "â€¦"); only the QR code needs more.
  test('what wkvm prints is ASCII, outside comments and the QR code', () => {
    const dir = join(import.meta.dir, '../src');
    const files = readdirSync(dir, { recursive: true, encoding: 'utf8' }).filter(
      (f) => f.endsWith('.ts') && !f.endsWith('terminal-qr.ts'),
    );
    const found = files.flatMap((file) =>
      readFileSync(join(dir, file), 'utf8')
        .split('\n')
        .map((line, i) => ({ at: `${file}:${i + 1}`, line }))
        .filter(
          ({ line }) => !/^\s*(\/\/|\*|\/\*)/.test(line) && /[^\x00-\x7f]/.test(line),
        )
        .map(({ at, line }) => `${at}: ${line.trim()}`),
    );
    expect(found).toEqual([]);
  });
});
