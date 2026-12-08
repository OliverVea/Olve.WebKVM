# Device contract examples

Golden examples of the device contract (`../main.tsp`). The service's tests (C#) and the firmware's tests (Rust)
both read them, which keeps the two sides in step.

| Path | What |
| --- | --- |
| `device/<type>.json` | One `DeviceMessage` per variant, named after its `type`. |
| `service/<type>.json` | One `ServiceMessage` per variant, named after its `type`. |
| `setup-vector.json` | The setup key exchange worked through with fixed test values: the commitment, the confirmation code, the sealing key and the sealed credential. The `setup-*` and `credential` examples use the same values. |

Rules:

- Every variant of both unions has an example, and each example validates against the contract's JSON Schema
  (`artifacts/device/device-link.json`). The tests on both sides check both.
- A test reads an example as its union, writes it back and compares the JSON: the same members and values,
  whatever their order.
- The keys, nonces and credential in `setup-vector.json` are fixed test values, nothing else uses them.
- A change to the contract changes its examples in the same commit.
