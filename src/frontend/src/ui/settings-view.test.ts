import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { settle, testSwitch } from "../kvm/fake-api.js";
import type { KvmSwitch, MachineSettings, NewSwitch, SwitchSettings } from "../kvm/types.js";
import { fakeApp, fill, mount } from "./fake-app.js";

function input(root: ShadowRoot, selector: string) {
  return root.querySelector<HTMLInputElement>(selector)!;
}

describe("<settings-view>", () => {
  it("adds an ESPHome switch with its labels, once per key", async () => {
    const createSwitch = vi.fn(
      async (body: NewSwitch, _key: string): Promise<KvmSwitch> =>
        testSwitch("s9", body.key, { name: body.name }),
    );
    const { store } = fakeApp({ createSwitch });
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-add="switches"]')?.click();
    fill(input(root, '[name="name"]'), "Desk KVM");
    fill(input(root, '[name="key"]'), "desk-kvm");
    fill(input(root, '[name="address"]'), "http://192.0.2.10");
    fill(input(root, '[data-label="0"]'), "Workstation");
    root.querySelector<HTMLFormElement>('form[data-form="switches"]')?.requestSubmit();
    await settle();

    expect(createSwitch).toHaveBeenCalledWith(
      {
        key: "desk-kvm",
        name: "Desk KVM",
        inputCount: 4,
        readsState: true,
        labels: [{ input: 1, label: "Workstation" }],
        connection: { address: "http://192.0.2.10" },
      },
      expect.any(String),
    );
    expect(store.switches.get("s9")?.name).toBe("Desk KVM");
    expect(root.querySelector("form")).toBeNull();
  });

  it("changes a switch, keeping its address when none is typed", async () => {
    const updateSwitch = vi.fn(async (_id: string, body: SwitchSettings) =>
      testSwitch("s1", body.key, { name: body.name }),
    );
    const { store } = fakeApp({ updateSwitch });
    store.putSwitch(testSwitch("s1", "desk-kvm", { name: "Desk KVM", inputCount: 2 }));
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-edit="switches"]')?.click();
    fill(input(root, '[name="name"]'), "Office KVM");
    fill(input(root, '[name="address"]'), "");
    root.querySelector<HTMLFormElement>("form")?.requestSubmit();
    await settle();

    expect(updateSwitch).toHaveBeenCalledWith("s1", {
      key: "desk-kvm",
      name: "Office KVM",
      inputCount: 2,
      readsState: true,
      labels: [],
      connection: undefined,
    });
  });

  it("removes a machine only once asked again", async () => {
    const deleteMachine = vi.fn(async () => {});
    const { store } = fakeApp({ deleteMachine });
    store.putMachine({
      id: "m1",
      name: "Laptop",
      expectedSignals: [],
      signalChecks: [],
      inputs: [],
    });
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-confirm="remove-m1"]')?.click();
    expect(deleteMachine).not.toHaveBeenCalled();
    root.querySelector<HTMLButtonElement>('[data-remove="machines"]')?.click();
    await settle();

    expect(deleteMachine).toHaveBeenCalledWith("m1");
  });

  it("adds a machine on the inputs picked per switch, and says why one was refused", async () => {
    const taken = {
      message: "Another machine has the name 'Laptop'.",
      tags: [],
      severity: 0,
      isRetryable: false,
      source: null,
      exceptionSummary: null,
    };
    const createMachine = vi.fn((_body: MachineSettings, _key: string) =>
      Promise.reject(new ApiError(409, [taken])),
    );
    const { store } = fakeApp({ createMachine });
    store.putSwitch(testSwitch("s1", "desk-kvm", { name: "Desk KVM" }));
    store.putSwitch(testSwitch("s2", "usb-switch", { name: "USB Switch" }));
    const { root } = await mount("settings-view");

    root.querySelector<HTMLButtonElement>('[data-add="machines"]')?.click();
    fill(input(root, 'form [name="name"]'), "Laptop");
    fill(root.querySelector<HTMLSelectElement>('[data-target="s2"]')!, "2");
    root.querySelector<HTMLFormElement>('form[data-form="machines"]')?.requestSubmit();
    await settle();

    expect(createMachine).toHaveBeenCalledWith(
      { name: "Laptop", inputs: [{ switchId: "s2", input: 2 }] },
      expect.any(String),
    );
    expect(root.querySelector(".note")?.textContent).toBe("Another machine has the name 'Laptop'.");
    expect(root.querySelector('form[data-form="machines"]')).not.toBeNull();
  });

  it("offers a device switch's reset, and its update only when one is available", async () => {
    const resetDevice = vi.fn(async () => {});
    const { store } = fakeApp({ resetDevice });
    store.putSwitch(
      testSwitch("s1", "desk-kvm", {
        connection: {
          kind: "device",
          deviceId: "d1",
          firmware: "0.1.0",
          updateAvailable: null,
          needsSetup: false,
        },
      }),
    );
    const { root } = await mount("settings-view");

    expect(root.querySelector("[data-update]")).toBeNull();
    root.querySelector<HTMLButtonElement>('[data-confirm="reset-s1"]')?.click();
    root.querySelector<HTMLButtonElement>("[data-reset]")?.click();
    await settle();

    expect(resetDevice).toHaveBeenCalledWith("s1");
    expect(root.querySelector(".note")?.textContent).toBe("The device was told to reset to setup.");
  });
});
