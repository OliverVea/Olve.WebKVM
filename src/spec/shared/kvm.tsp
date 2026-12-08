// The only types the public API and the device contract share: they mean the same on both sides. Everything
// else each contract defines for itself, and the service maps between the two.

namespace Shared;

/** An input of a switch, numbered from 1 as on its front panel. No switch has more than 4. */
@minValue(1)
@maxValue(4)
scalar KvmInput extends int32;

/**
 * A switch's power as its status lines show it.
 *
 * - `starting`: just powered on, its controller booting (about 3 s); it takes no presses yet.
 * - `on`: running, on an input.
 * - `off`: no power.
 */
enum KvmPower {
  starting,
  on,
  off,
}
