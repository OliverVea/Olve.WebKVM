import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { settle, testSwitch } from "../kvm/fake-api.js";
import type { PresetSettings } from "../kvm/types.js";
import { fakeApp, fill, mount } from "./fake-app.js";

const desk = testSwitch("s1", "desk-kvm", { name: "Desk KVM", activeInput: 1 });
const usb = testSwitch("s2", "usb-switch", { name: "USB Switch", activeInput: 2 });

describe('<target-list kind="machines">', () => {
  it("shows where each machine sits, marks the active one and switches all to another", async () => {
    const requestMachine = vi.fn(async () => ({ requests: [] }));
    const { store } = fakeApp({ requestMachine });
    store.putSwitch(desk);
    store.putSwitch(usb);
    store.putMachine({
      id: "m1",
      name: "Laptop",
      expectedSignals: [],
      signalChecks: [],
      inputs: [
        { switchId: "s1", input: 2 },
        { switchId: "s2", input: 2 },
      ],
    });
    store.putMachine({
      id: "m2",
      name: "Workstation",
      expectedSignals: [],
      signalChecks: [],
      inputs: [{ switchId: "s1", input: 1 }],
    });

    const { root } = await mount("target-list", { kind: "machines" });

    const rows = [...root.querySelectorAll(".prow")];
    expect(rows.map((r) => r.querySelector(".pd")?.textContent)).toEqual([
      "Desk → 2  ·  USB → 2",
      "Desk → 1",
    ]);
    expect(rows[1]?.querySelector(".hp")?.textContent).toBe("active");
    expect(rows[1]?.querySelector<HTMLButtonElement>(".apply")?.disabled).toBe(true);

    rows[0]?.querySelector<HTMLButtonElement>(".apply")?.click();
    await settle();
    expect(requestMachine).toHaveBeenCalledWith("m1");
  });
});

describe('<target-list kind="presets">', () => {
  it("applies a preset", async () => {
    const requestPreset = vi.fn(async () => ({ requests: [] }));
    const { store } = fakeApp({ requestPreset });
    store.putSwitch(desk);
    store.putPreset({ id: "p1", name: "Work", inputs: [{ switchId: "s1", input: 1 }] });
    const { root } = await mount("target-list", { kind: "presets" });

    root.querySelector<HTMLButtonElement>(".apply[data-id]")?.click();
    await settle();

    expect(requestPreset).toHaveBeenCalledWith("p1");
  });

  it("saves the current inputs as a new preset under the name typed", async () => {
    const createPreset = vi.fn(async (body: PresetSettings) => ({ id: "p9", ...body }));
    const { store } = fakeApp({ createPreset });
    store.putSwitch(desk);
    store.putSwitch(usb);
    const { root } = await mount("target-list", { kind: "presets" });

    root.querySelector<HTMLButtonElement>("[data-new]")?.click();
    fill(root.querySelector<HTMLInputElement>("[data-name] input")!, "Evening");
    root.querySelector<HTMLFormElement>("[data-name]")?.requestSubmit();
    await settle();

    expect(createPreset).toHaveBeenCalledWith(
      {
        name: "Evening",
        inputs: [
          { switchId: "s1", input: 1 },
          { switchId: "s2", input: 2 },
        ],
      },
      expect.any(String),
    );
    expect(root.querySelector(".pn")?.textContent).toBe("Evening");
    expect(root.querySelector("[data-name]")).toBeNull();
  });

  it("says a name is taken, and sends the retry as a new request", async () => {
    const taken = {
      message: "Another preset has the name 'Work'.",
      tags: [],
      severity: 0,
      isRetryable: false,
      source: null,
      exceptionSummary: null,
    };
    const createPreset = vi.fn((_body: PresetSettings, _key: string) =>
      Promise.reject(new ApiError(409, [taken])),
    );
    fakeApp({ createPreset });
    const { root } = await mount("target-list", { kind: "presets" });

    root.querySelector<HTMLButtonElement>("[data-new]")?.click();
    fill(root.querySelector<HTMLInputElement>("[data-name] input")!, "Work");
    root.querySelector<HTMLFormElement>("[data-name]")?.requestSubmit();
    await settle();
    root.querySelector<HTMLFormElement>("[data-name]")?.requestSubmit();
    await settle();

    expect(root.querySelector("[data-name] ~ .note")?.textContent).toBe(
      "Another preset has the name 'Work'.",
    );
    const [first, second] = createPreset.mock.calls.map(([, key]) => key);
    expect(first).not.toBe(second);
  });
});
