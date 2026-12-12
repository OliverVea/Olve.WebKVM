# Shipped firmware

The pipeline's `firmware-build` step puts the firmware the app image ships here (`tools/firmware-build.sh`), and
the Dockerfile copies this folder to the app's `firmware/` (`Devices:FirmwareDirectory`):

| File | What |
| --- | --- |
| `firmware.bin`, `firmware.json` | The release image, and `{"version": …, "sha256": …}` |
| `next/firmware.bin`, `next/firmware.json` | The same build as version `<version>-next`, for a second update on top of the first |

Nothing here is committed.
