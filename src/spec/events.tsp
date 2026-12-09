import "@typespec/http";
import "@typespec/events";
import "@typespec/sse";
import "./switches.tsp";
import "./switch-requests.tsp";
import "./device-setups.tsp";
import "./machines.tsp";
import "./presets.tsp";
import "./switch-logs.tsp";
import "./signals.tsp";

using Http;
using SSE;

namespace Service;

/** First event of every connection; its id is where a reconnect resumes from. */
model StreamHello {
  type: "hello";

  /** This run of the service. Event ids are `<epoch>-<seq>`; a new epoch means the service restarted. */
  epoch: string;
}

/** Sent about every 15 s, so proxies keep the connection open. */
model Heartbeat {
  type: "heartbeat";
}

/**
 * A switch was added or changed, whatever changed it (its configuration, a request, the front panel, the
 * remote): the full switch.
 */
model SwitchStateEvent {
  type: "switch.state";
  ...KvmSwitch;
}

/**
 * A switch was removed. Its requests that end `failed` with it are sent before this; nothing more is sent
 * for its id.
 */
model SwitchRemovedEvent {
  type: "switch.removed";
  id: KvmSwitchId;
  key: string;
}

/**
 * A switch request changed status: the full request, as `GET /api/switch-requests/{requestId}` answers it.
 * A pressed request's `done` comes after the `switch.state` that shows its input.
 */
model SwitchRequestEvent {
  type: "switch-request";
  ...SwitchRequest;
}

/** A machine was added or changed (through its API, or a switch it sat on removed or lowered): the full machine. */
model MachineChangedEvent {
  type: "machine.changed";
  ...Machine;
}

/** A machine was removed; nothing more is sent for its id. */
model MachineRemovedEvent {
  type: "machine.removed";
  id: MachineId;
  name: string;
}

/** A preset was added or changed (through its API, or a switch it set removed or lowered): the full preset. */
model PresetChangedEvent {
  type: "preset.changed";
  ...Preset;
}

/** A preset was removed; nothing more is sent for its id. */
model PresetRemovedEvent {
  type: "preset.removed";
  id: PresetId;
  name: string;
}

/**
 * New lines of a switch's log, oldest first, each line sent once, as `GET /api/switches/{id}/log` answers them. A
 * line that changes an input's source or the output's monitor comes before the `switch.state` that shows it.
 */
model SwitchLogEvent {
  type: "switch.log";
  switchId: KvmSwitchId;
  lines: SwitchLogLine[];
}

/**
 * A switch's signal check became `degraded`, or its mismatches changed while it stayed degraded: the check. Sent
 * after the `switch.state` and `machine.changed` that show it. Its end (`ok` or `pending`) shows in those alone.
 */
model SignalDegradedEvent {
  type: "signal.degraded";
  ...SignalCheck;
}

/**
 * A switch's output started `failing`: the switch and why. Sent after the `switch.state` that shows it. Its end shows
 * in `switch.state` alone.
 */
model OutputFailingEvent {
  type: "output.failing";
  switchId: KvmSwitchId;
  ...OutputFailure;
}

/**
 * Events may have been missed (a `Last-Event-ID` that is not the latest event's: from another epoch, older,
 * or not one this run issued): re-read `GET /api/switches`, `GET /api/machines`, `GET /api/presets`, any request
 * being waited on, and each log being shown: `GET /api/switches/{id}/log` with `after` the last line you have.
 */
model StreamResync {
  type: "resync";

  /** Why: `missed-events`. */
  reason: string;
}

/**
 * The live state of the switches. Updates may be late, never stale: events go out in the order the changes
 * happened, so the stream never sends a state older than one it already sent.
 */
/**
 * A device setup changed status (`waiting`, `confirming`, `ready`, `cancelled`, `expired`): the full setup, never
 * its setup code. The Add device page follows it.
 */
model DeviceSetupEvent {
  type: "device-setup";
  ...DeviceSetup;
}

@TypeSpec.Events.events
union KvmEvent {
  @TypeSpec.Events.contentType("application/json") hello: StreamHello,
  @TypeSpec.Events.contentType("application/json") heartbeat: Heartbeat,
  @TypeSpec.Events.contentType("application/json") `switch.state`: SwitchStateEvent,
  @TypeSpec.Events.contentType("application/json") `switch.removed`: SwitchRemovedEvent,
  @TypeSpec.Events.contentType("application/json") `switch-request`: SwitchRequestEvent,
  @TypeSpec.Events.contentType("application/json") `device-setup`: DeviceSetupEvent,
  @TypeSpec.Events.contentType("application/json") `machine.changed`: MachineChangedEvent,
  @TypeSpec.Events.contentType("application/json") `machine.removed`: MachineRemovedEvent,
  @TypeSpec.Events.contentType("application/json") `preset.changed`: PresetChangedEvent,
  @TypeSpec.Events.contentType("application/json") `preset.removed`: PresetRemovedEvent,
  @TypeSpec.Events.contentType("application/json") `switch.log`: SwitchLogEvent,
  @TypeSpec.Events.contentType("application/json") `signal.degraded`: SignalDegradedEvent,
  @TypeSpec.Events.contentType("application/json") `output.failing`: OutputFailingEvent,
  @TypeSpec.Events.contentType("application/json") resync: StreamResync,
}

@route("/api/events")
interface Events {
  /**
   * The live state as server-sent events: `hello` first, then a `switch.state`, `switch.removed`,
   * `switch-request`, `device-setup`, `machine.changed`, `machine.removed`, `preset.changed`, `preset.removed` or
   * `switch.log` per change, a `signal.degraded` per signal falling short of a machine's expected one, an
   * `output.failing` per output that starts failing, and a
   * `heartbeat` while idle. Ids are `<epoch>-<seq>` and nothing is
   * replayed: a reconnect whose `Last-Event-ID` is not the latest event's id (from another epoch, older, or
   * not one this run issued) gets `resync` after `hello`. A client 256 events behind is disconnected and re-reads on reconnect. The stream
   * ends when the service stops.
   */
  @get stream(@header("Last-Event-ID") lastEventId?: string): SSEStream<KvmEvent>;
}
