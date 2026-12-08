import type { Command } from '../registry';
import { deviceCommands } from './device';
import { logCommands } from './log';
import { loginCommand, logoutCommand } from './login';
import { profileCommands } from './profile';
import { requestCommands } from './request';
import { machineCommands, presetCommands } from './sets';
import { switchCommands } from './switch';
import { updateCommand } from './update';
import { watchCommands } from './watch';

/** Every command, in `wkvm help` order. Every API operation has one (docs/design/cli.md). */
export const commands: readonly Command[] = [
  loginCommand,
  logoutCommand,
  ...profileCommands,
  ...switchCommands,
  ...requestCommands,
  ...machineCommands,
  ...presetCommands,
  ...deviceCommands,
  ...logCommands,
  ...watchCommands,
  updateCommand,
];
