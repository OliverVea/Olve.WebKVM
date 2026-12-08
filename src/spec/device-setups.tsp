import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./ids.tsp";
import "./switches.tsp";

using Http;
using Olve.CSharp;

namespace Service;

@id(DeviceSetup, "Olve.WebKVM.Devices.DeviceSetup")
scalar DeviceSetupId extends Uuid;

/**
 * Where a device setup is. Setups are kept in memory: a restart of the service ends every open one.
 *
 * - `waiting`: the setup code is issued; no device has connected with it yet. It expires 30 minutes after it
 *   was issued.
 * - `confirming`: a device connected with the setup code and shows a 6-digit confirmation code on its setup page;
 *   type it in (`POST /api/device-setups/{id}/confirm`) within 5 minutes.
 * - `ready`: the code matched, the device stored its credential and `switchId` is its switch.
 * - `cancelled`: cancelled (`DELETE`), the confirmation code was typed wrong 3 times, or a second device connected
 *   with the same setup code (the code may have leaked: both are closed out).
 * - `expired`: no device connected in time, or the code wasn't confirmed in time.
 */
enum DeviceSetupStatus {
  waiting,
  confirming,
  ready,
  cancelled,
  expired,
}

/** What `POST /api/device-setups` sets up: the switch the device will control. */
model DeviceSetupSettings {
  ...SwitchBasics;

  /**
   * Set up the device of an existing switch, keeping the switch's id: a new XIAO, one that was reset, or an
   * ESPHome switch whose XIAO moves to WebKVM's firmware. Its old device credential is revoked once the new one
   * is stored. Absent: a new switch.
   */
  switchId?: KvmSwitchId;
}

/** The device that connected with the setup code. */
model SetupDevice {
  chip: string;

  /** Its firmware version. */
  firmware: string;
}

/** A device setup, as `GET /api/device-setups/{id}` answers it: never with its setup code. */
model DeviceSetup {
  id: DeviceSetupId;
  ...DeviceSetupSettings;
  status: DeviceSetupStatus;
  expiresAt: utcDateTime;

  /** The device that connected with the setup code, once one has; null while `waiting`. */
  device: SetupDevice | null;

  /** Wrong confirmation codes left before the setup is cancelled. */
  attemptsLeft: int32;
}

/**
 * The setup was created. The setup code is in this answer only: the device's setup page asks for it, with the
 * device link's host.
 */
model DeviceSetupCreated {
  ...CreatedResponse;
  @header("Location") location: string;

  @body setup: IssuedDeviceSetup;
}

/** A new setup with its setup code. */
model IssuedDeviceSetup {
  ...DeviceSetup;

  /** One-time, 8 characters (Crockford base32), shown as `XXXX-XXXX`; it expires with the setup. */
  setupCode: string;

  /** What the device's setup page asks for as WebKVM's address: the device link's host on the home LAN. */
  linkHost: string;
}

/** The 6-digit code the device's setup page shows. */
model SetupConfirmation {
  @pattern("^[0-9]{6}$")
  code: string;
}

@route("/api/device-setups")
interface DeviceSetups {
  /**
   * Starts setting up a XIAO running WebKVM's firmware: issues a one-time setup code for its setup page. The
   * switch is created only once the device is confirmed. 400 for an invalid field; 404 for an unknown
   * `switchId`; 409 when another switch has the key.
   */
  @post create(
    @body body: DeviceSetupSettings,
  ): DeviceSetupCreated | BadRequest | NotFound | Conflict;

  @route("{id}")
  @get get(@path id: DeviceSetupId): DeviceSetup | NotFound;

  /**
   * Confirms the device: the code its setup page shows. A match makes the setup `ready`: the device gets its
   * credential and the switch is created (or its device replaced). A wrong code answers 400 with the attempts
   * left; the third cancels the setup and closes the device's socket. 409 when the setup isn't `confirming`.
   */
  @route("{id}/confirm")
  @post confirm(
    @path id: DeviceSetupId,
    @body body: SetupConfirmation,
  ): DeviceSetup | BadRequest | NotFound | Conflict;

  /** Cancels the setup and closes its device's socket, if any. A repeat answers 404. */
  @route("{id}")
  @delete cancel(@path id: DeviceSetupId): NoContentResponse | NotFound;
}
