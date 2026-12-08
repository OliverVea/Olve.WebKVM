import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { settle } from "../kvm/fake-api.js";
import type { DeviceSetup, DeviceSetupSettings, IssuedDeviceSetup } from "../kvm/types.js";
import { formatSetupCode } from "./add-device.js";
import { fakeApp, fill, mount } from "./fake-app.js";

function issued(body: DeviceSetupSettings): IssuedDeviceSetup {
  return {
    id: "d1",
    ...body,
    status: "waiting",
    expiresAt: "2026-12-08T12:30:00Z",
    device: null,
    attemptsLeft: 3,
    setupCode: "7K3QM9TX",
    linkHost: "192.0.2.10",
  };
}

async function started(overrides: Parameters<typeof fakeApp>[0] = {}) {
  const createSetup = vi.fn(async (body: DeviceSetupSettings) => issued(body));
  const app = fakeApp({ createSetup, ...overrides });
  const { root } = await mount("add-device");
  fill(root.querySelector<HTMLInputElement>('[name="name"]')!, "Desk KVM");
  fill(root.querySelector<HTMLInputElement>('[name="key"]')!, "desk-kvm");
  root.querySelector<HTMLFormElement>("form")?.requestSubmit();
  await settle();
  return { ...app, root, createSetup };
}

function confirming(setup: IssuedDeviceSetup, attemptsLeft = 3): DeviceSetup {
  return {
    ...setup,
    status: "confirming",
    device: { chip: "ESP32-C3", firmware: "0.1.0" },
    attemptsLeft,
  };
}

describe("formatSetupCode", () => {
  it("splits the code in two halves", () => {
    expect(formatSetupCode("7K3QM9TX")).toBe("7K3Q-M9TX");
  });
});

describe("<add-device>", () => {
  it("gets a setup code and shows it with the link host and the steps", async () => {
    const { root, createSetup } = await started();

    expect(createSetup).toHaveBeenCalledWith({
      key: "desk-kvm",
      name: "Desk KVM",
      inputCount: 4,
      readsState: true,
      switchId: undefined,
    });
    expect(root.querySelector(".code")?.textContent).toBe("7K3Q-M9TX");
    expect(root.querySelector("ol")?.textContent).toContain("192.0.2.10");
    expect(root.querySelector(".pill")?.textContent).toBe("waiting for the device");
  });

  it("asks for the device's code once it connects, and says a wrong one", async () => {
    const wrong = {
      message: "The code doesn't match; 2 attempts left.",
      tags: [],
      severity: 0,
      isRetryable: false,
      source: null,
      exceptionSummary: null,
    };
    const confirmSetup = vi.fn((_id: string, _code: string) =>
      Promise.reject(new ApiError(400, [wrong])),
    );
    const { root, store } = await started({ confirmSetup });

    store.handle({
      type: "device-setup",
      ...confirming(issued({ key: "desk-kvm", name: "Desk KVM", inputCount: 4, readsState: true })),
    });
    await settle();
    expect(root.querySelector(".status")?.textContent).toContain("ESP32-C3, firmware 0.1.0");

    fill(root.querySelector<HTMLInputElement>('[name="code"]')!, "123456");
    root.querySelector<HTMLFormElement>("form[data-confirm]")?.requestSubmit();
    await settle();

    expect(confirmSetup).toHaveBeenCalledWith("d1", "123456");
    expect(root.querySelector(".note")?.textContent).toBe(
      "The code doesn't match; 2 attempts left.",
    );
  });

  it("shows the switch is ready once confirmed", async () => {
    const { root, store } = await started({
      confirmSetup: async (id) => ({
        ...confirming(
          issued({ key: "desk-kvm", name: "Desk KVM", inputCount: 4, readsState: true }),
        ),
        id,
        status: "ready",
      }),
    });
    store.handle({
      type: "device-setup",
      ...confirming(issued({ key: "desk-kvm", name: "Desk KVM", inputCount: 4, readsState: true })),
    });
    await settle();

    fill(root.querySelector<HTMLInputElement>('[name="code"]')!, "654321");
    root.querySelector<HTMLFormElement>("form[data-confirm]")?.requestSubmit();
    await settle();

    expect(root.querySelector(".pill")?.textContent).toBe("ready");
  });

  it("cancels the setup", async () => {
    const cancelSetup = vi.fn(async () => {});
    const { root } = await started({ cancelSetup });

    root.querySelector<HTMLButtonElement>("[data-cancel]")?.click();
    await settle();

    expect(cancelSetup).toHaveBeenCalledWith("d1");
    expect(root.querySelector(".pill")?.textContent).toBe("cancelled");
  });
});
