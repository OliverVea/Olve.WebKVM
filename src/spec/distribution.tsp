import "@typespec/http";
import "./errors.tsp";

using Http;

namespace Service;

/** The `wkvm` binary this server was built with (the same commit). */
model CliBinary {
  @header contentType: "application/octet-stream";
  @header contentDisposition: string;
  @body body: bytes;
}

model ShellScript {
  @header contentType: "text/x-shellscript; charset=utf-8";
  @body script: string;
}

model PowerShellScript {
  @header contentType: "text/plain; charset=utf-8";
  @body script: string;
}

/**
 * Downloads of the `wkvm` CLI, so a pipeline step or a person can install it with one `curl` before they
 * have a token. Anonymous, as in Olve.Pipelines.
 */
@route("/download")
interface CliDownloads {
  /**
   * `wkvm-linux-x64`, `wkvm-linux-arm64`, `wkvm-darwin-arm64`, `wkvm-darwin-x64` or `wkvm-win-x64.exe`; any other
   * name, or a server built without the CLI (local dev), is a 404.
   */
  @get @route("{asset}") download(@path asset: string): CliBinary | NotFound;
}

interface CliInstall {
  /** `curl -fsSL <host>/install.sh | sh` installs this server's `wkvm` on Linux or macOS, to `~/.local/bin` (`WKVM_INSTALL_DIR`). */
  @get @route("/install.sh") shell(): ShellScript;

  /** `irm <host>/install.ps1 | iex` installs this server's `wkvm` on Windows and adds it to the user PATH. */
  @get @route("/install.ps1") powerShell(): PowerShellScript;
}
