import { dlopen, FFIType } from 'bun:ffi';

/**
 * A Windows console shows output in its code page (437 or 1252 in Windows PowerShell 5.1), which garbles UTF-8 such
 * as labels and the login QR code. On Windows, wkvm switches it to UTF-8 while it runs and restores the page on exit.
 */
export function useUtf8Console(): void {
  if (process.platform !== 'win32') return;
  try {
    const { symbols } = dlopen('kernel32.dll', {
      GetConsoleOutputCP: { args: [], returns: FFIType.u32 },
      SetConsoleOutputCP: { args: [FFIType.u32], returns: FFIType.i32 },
    });
    const previous = symbols.GetConsoleOutputCP();
    if (previous === 0 || previous === UTF8) return;
    if (!symbols.SetConsoleOutputCP(UTF8)) return;
    process.on('exit', () => symbols.SetConsoleOutputCP(previous));
  } catch {
    // No console or no FFI: the output stays as it is.
  }
}

const UTF8 = 65001;
