import "@typespec/http";
import "./errors.tsp";
import "./switches.tsp";

using Http;

namespace Service;

/**
 * Where a log line comes from.
 *
 * - `serial`: the switch controller's serial debug log (an HDMI KVM's serial header): input changes, presses, and its
 *   inputs' and output's HDMI events.
 * - `xiao`: the XIAO's own lines about the switch: power, input changes, presses.
 */
enum SwitchLogSource {
  serial,
  xiao,
}

/** One line of a switch's log, as its XIAO sent it. */
model SwitchLogLine {
  /** Opaque, and increasing per switch within one run of the service: `after` takes it. */
  id: string;

  source: SwitchLogSource;
  text: string;

  /** When the service received it. */
  receivedAt: utcDateTime;
}

/** A switch's log, oldest line first. */
model SwitchLog {
  lines: SwitchLogLine[];

  /**
   * False when lines after `after` are no longer kept, or `after` is not a line of this switch from this run of the
   * service: `lines` is then every line kept, and some are missing before them. True otherwise.
   */
  complete: boolean;
}

@route("/api/switches/{id}/log")
interface SwitchLogs {
  /**
   * The switch's log: the last 500 lines the service received since it started, or those after `after`. Memory only:
   * a restart of the service, or the switch's removal, forgets it. A XIAO's repeat of a line it already sent (on a
   * reconnect, or its replay button) is not a new line. New lines go out as `switch.log`; after a `resync`, read the
   * lines after the last one you have.
   */
  @get get(@path id: KvmSwitchId, @query after?: string): SwitchLog | NotFound;
}
