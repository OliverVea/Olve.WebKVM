import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { settle, testSwitch, unknownSignal } from "../kvm/fake-api.js";
import type { Machine, MachineSettings, SignalCheck, VideoSignal } from "../kvm/types.js";
import { fakeApp, mount } from "./fake-app.js";

// The HDMI signal in the panel: the line under a switch's inputs, the warning on the switch and the machine, and
// the expected signal in Settings. The signals are fortress's on 2026-12-09, before and after its fallback.

const frl444: VideoSignal = {
  ...unknownSignal,
  vic: 118,
  resolution: { width: 3840, height: 2160 },
  refreshHz: 120,
  colorFormat: "ycbcr444",
  colorDepth: 24,
  link: "frl",
  frlRate: 2,
  dsc: true,
};

const tmds420Output: VideoSignal = {
  ...frl444,
  colorFormat: "ycbcr420",
  link: "tmds",
  frlRate: null,
  dsc: null,
};

const tmdsInput: VideoSignal = { ...unknownSignal, vic: 118, link: "tmds", dsc: false };

const degraded: SignalCheck = {
  switchId: "s1",
  input: 1,
  machineId: "m1",
  status: "degraded",
  mismatches: [
    {
      field: "colorFormat",
      expected: "4:4:4",
      actual: "4:2:0",
      reason: "4:2:0 instead of 4:4:4",
      hint: "Replug the HDMI cable at the PC.",
    },
    {
      field: "link",
      expected: "FRL",
      actual: "TMDS",
      reason: "TMDS instead of FRL",
      hint: "Replug the HDMI cable at the PC.",
    },
    {
      field: "dsc",
      expected: "DSC",
      actual: "no DSC",
      reason: "no DSC instead of DSC",
      hint: "Replug the HDMI cable at the PC.",
    },
  ],
};

function desk(input: VideoSignal, output: VideoSignal, check: SignalCheck | null = null) {
  return testSwitch("s1", "desk-kvm", {
    name: "Desk KVM",
    activeInput: 1,
    inputs: [
      { input: 1, label: null, source: "receiving", signal: input },
      { input: 2, label: null, source: "receiving", signal: unknownSignal },
    ],
    outputSignal: output,
    signalCheck: check,
  });
}

function fortress(values: Partial<Machine> = {}): Machine {
  return {
    id: "m1",
    name: "fortress",
    inputs: [{ switchId: "s1", input: 1 }],
    expectedSignals: [],
    signalChecks: [],
    ...values,
  };
}

describe("the signal on <switch-list>", () => {
  it("shows the active input's signal, compact, and no warning while it is as expected", async () => {
    const { store } = fakeApp();
    store.putSwitch(
      desk(frl444, { ...frl444, dsc: null }, { ...degraded, status: "ok", mismatches: [] }),
    );
    const { root } = await mount("switch-list");

    expect(root.querySelector(".sig")?.textContent).toBe("4K120 · 4:4:4 · 24-bit · FRL 2 · DSC");
    expect(root.querySelector(".warn-ic")).toBeNull();
    expect(root.querySelector(".mis")).toBeNull();
  });

  it("says the signal is unknown while the log has told nothing, and shows none while the switch is off", async () => {
    const { store } = fakeApp();
    store.putSwitch(desk(unknownSignal, unknownSignal));
    store.putSwitch(testSwitch("s2", "usb", { name: "USB", state: "off" }));
    const { root } = await mount("switch-list");

    expect([...root.querySelectorAll(".sig")].map((p) => p.textContent)).toEqual([
      "Signal unknown",
    ]);
  });

  it("warns when degraded: a row per mismatch, the implied DSC row left out, and the fix once", async () => {
    const { store } = fakeApp();
    store.putSwitch(desk(tmdsInput, tmds420Output, degraded));
    const { root } = await mount("switch-list");

    expect(root.querySelector(".sw-head .warn-ic")?.getAttribute("aria-label")).toBe(
      "Signal not as expected",
    );
    expect(root.querySelector(".sig")?.textContent).toBe("4K120 · 4:2:0 · 24-bit · TMDS");
    expect([...root.querySelectorAll(".mis li")].map((li) => li.textContent)).toEqual([
      "Colour",
      "4:2:0 (expected 4:4:4)",
      "Link",
      "TMDS (expected FRL)",
    ]);
    expect(root.querySelector(".fix")?.textContent).toBe("Replug the HDMI cable at the PC.");
  });
});

describe("the signal on <target-list>", () => {
  it("marks a degraded machine with the icon, the mismatches and the fix in its tooltip", async () => {
    const { store } = fakeApp();
    store.putSwitch(desk(tmdsInput, tmds420Output, degraded));
    store.putMachine(fortress({ signalChecks: [degraded] }));
    store.putMachine(
      fortress({ id: "m2", name: "Work laptop", inputs: [{ switchId: "s1", input: 2 }] }),
    );
    const { root } = await mount("target-list", { kind: "machines" });

    const icons = [...root.querySelectorAll(".pn .warn-ic")];
    expect(icons).toHaveLength(1);
    expect(icons[0]?.querySelector("title")?.textContent).toBe(
      "Desk KVM: Colour 4:2:0 (expected 4:4:4), Link TMDS (expected FRL). Replug the HDMI cable at the PC.",
    );
  });
});

describe("the expected signal in <settings-view>", () => {
  it("shows what a machine expects, and offers use current only while a switch shows its signal", async () => {
    const { store } = fakeApp();
    store.putSwitch(desk(frl444, { ...frl444, dsc: null }));
    store.putMachine(
      fortress({
        expectedSignals: [{ switchId: "s1", signal: { colorFormat: "ycbcr444", link: "frl" } }],
      }),
    );
    store.putMachine(
      fortress({ id: "m2", name: "Work laptop", inputs: [{ switchId: "s1", input: 2 }] }),
    );
    const { root } = await mount("settings-view");

    expect([...root.querySelectorAll(".pd.tnum")].map((d) => d.textContent)).toEqual([
      "Desk KVM: 4:4:4 · FRL",
    ]);
    expect(root.querySelector('[data-expect="m1"]')).not.toBeNull();
    expect(root.querySelector('[data-expect="m2"]')).toBeNull();
    const disabled = [...root.querySelectorAll<HTMLButtonElement>(".small:disabled")];
    expect(disabled.map((b) => [b.textContent, b.title])).toEqual([
      ["Use current as expected", "No switch shows this machine's signal now: switch to it first"],
    ]);
    expect(root.querySelector('[data-confirm="clear-m2"]')).toBeNull();
  });

  it("uses the current signal as expected, and says why when the service refuses", async () => {
    const expectCurrent = vi
      .fn<(id: string) => Promise<Machine>>()
      .mockResolvedValueOnce(
        fortress({ expectedSignals: [{ switchId: "s1", signal: { colorFormat: "ycbcr444" } }] }),
      )
      .mockRejectedValueOnce(
        new ApiError(409, [
          {
            message:
              "Machine 'fortress': no switch the machine sits on shows its signal now; switch to it and let its signal settle first.",
            tags: [],
            severity: 0,
            isRetryable: false,
            source: null,
            exceptionSummary: null,
          },
        ]),
      );
    const { store } = fakeApp({ expectCurrent });
    store.putSwitch(desk(frl444, { ...frl444, dsc: null }));
    store.putMachine(fortress());
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-expect="m1"]')?.click();
    await settle();
    root.querySelector<HTMLButtonElement>('[data-expect="m1"]')?.click();
    await settle();

    expect(expectCurrent).toHaveBeenCalledWith("m1");
    expect(store.machines.get("m1")?.expectedSignals).toHaveLength(1);
    expect(root.querySelector(".note")?.textContent).toContain(
      "no switch the machine sits on shows its signal",
    );
  });

  it("clears the expected signal after asking once more, keeping the name and inputs", async () => {
    const updateMachine = vi.fn(async (_id: string, body: MachineSettings) =>
      fortress({ name: body.name, expectedSignals: [] }),
    );
    const { store } = fakeApp({ updateMachine });
    store.putSwitch(desk(frl444, { ...frl444, dsc: null }));
    store.putMachine(fortress({ expectedSignals: [{ switchId: "s1", signal: { link: "frl" } }] }));
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-confirm="clear-m1"]')?.click();
    await settle();
    root.querySelector<HTMLButtonElement>('[data-clear="m1"]')?.click();
    await settle();

    expect(updateMachine).toHaveBeenCalledWith("m1", {
      name: "fortress",
      inputs: [{ switchId: "s1", input: 1 }],
      expectedSignals: [],
    });
    expect(store.machines.get("m1")?.expectedSignals).toEqual([]);
  });
});
