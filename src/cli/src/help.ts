import { type Command, commandKey } from './registry';

const signature = (command: Command): string => commandKey(command).padEnd(28);

export function usage(commands: readonly Command[]): string {
  return [
    'wkvm — Olve.WebKVM (the KVM switches) from the terminal',
    '',
    'Usage:',
    '  wkvm <command> [args] [options]',
    '',
    'Commands:',
    ...commands.map((c) => `  ${signature(c)} ${c.summary}`),
    '',
    'Global options (any command):',
    '  --json        Machine-readable JSON output on stdout',
    '  --verbose,-v  Diagnostic logging to stderr',
    "  --profile <n> Use profile <n> of ~/.wkvm (or WKVM_PROFILE; default 'default')",
    '  --help,-h     Show help for the command',
    '  --version     Print the CLI version (alone: `wkvm --version`)',
    '',
    'Run `wkvm <command> --help` for command-specific options.',
  ].join('\n');
}

export function nounHelp(commands: readonly Command[], noun: string): string {
  return [
    `wkvm ${noun} — commands:`,
    '',
    ...commands
      .filter((c) => c.noun === noun)
      .map((c) => `  ${signature(c)} ${c.summary}`),
  ].join('\n');
}

export function commandHelp(command: Command): string {
  return command.detail ?? `${commandKey(command)}   ${command.summary}`;
}
