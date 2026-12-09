import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api-client.js";
import { settle, testRequest, testSwitch, unknownSignal } from "../kvm/fake-api.js";
import { fakeApp, mount } from "./fake-app.js";

const desk = testSwitch("s1", "desk-kvm", {
  name: "Desk KVM",
  activeInput: 2,
  inputs: [
    { input: 1, label: "Workstation", source: "receiving", signal: unknownSignal },
    { input: 2, label: "Laptop", source: "receiving", signal: unknownSignal },
    { input: 3, label: null, source: "detected", signal: unknownSignal },
    { input: 4, label: null, source: "none", signal: unknownSignal },
  ],
});

function buttons(root: ShadowRoot) {
  return [...root.querySelectorAll<HTMLButtonElement>(".inbtn")];
}

describe("<switch-list>", () => {
  it("shows each switch with its key, its state and a button per input, the active one pressed", async () => {
    const { store } = fakeApp();
    store.putSwitch(desk);
    store.putSwitch(testSwitch("s2", "usb-switch", { name: "USB Switch", state: "unavailable" }));

    const { root } = await mount("switch-list");

    const cards = [...root.querySelectorAll(".card")];
    expect(cards.map((c) => c.querySelector(".sw-name")?.textContent?.trim())).toEqual([
      "Desk KVM desk-kvm",
      "USB Switch usb-switch",
    ]);
    expect(cards.map((c) => c.querySelector(".pill")?.textContent)).toEqual(["on", "unavailable"]);
    expect(buttons(root).filter((b) => b.getAttribute("aria-pressed") === "true")).toHaveLength(1);
    expect(buttons(root)[1]?.textContent).toBe("2Laptop");
    expect(buttons(root)[2]?.textContent).toBe("3Input 3");
  });

  it("dashes an input with no source detected, and still switches to it", async () => {
    const requestInput = vi.fn(() => new Promise<string>(() => {}));
    const { store } = fakeApp({ requestInput });
    store.putSwitch(desk);
    const { root } = await mount("switch-list");

    const empty = buttons(root)[3];
    expect(empty?.classList.contains("empty")).toBe(true);
    expect(empty?.title).toBe("No source detected — switch anyway");
    empty?.click();
    await settle();

    expect(requestInput).toHaveBeenCalledWith("s1", 4);
    expect(buttons(root)[3]?.classList.contains("switching")).toBe(true);
    expect(root.querySelector(".pill")?.textContent).toBe("switching…");
  });

  it("shows a failing output: the warning, its reason in place of the signal, and the fix", async () => {
    const { store } = fakeApp();
    store.putSwitch({
      ...desk,
      output: "failing",
      outputFailure: {
        reason: "Can't reach the monitor",
        hint: "Power-cycle the monitor or replug its HDMI.",
      },
    });

    const { root } = await mount("switch-list");

    expect(root.querySelector(".warn-ic title")?.textContent).toBe("Can't reach the monitor");
    expect(root.querySelector(".sig.out")?.textContent).toBe("Can't reach the monitor");
    expect(root.querySelector(".fix")?.textContent).toBe(
      "Power-cycle the monitor or replug its HDMI.",
    );
  });

  it("shows an active input with no video, with no warning", async () => {
    const { store } = fakeApp();
    store.putSwitch({
      ...desk,
      inputs: desk.inputs.map((i) => (i.input === 2 ? { ...i, source: "noVideo" as const } : i)),
    });

    const { root } = await mount("switch-list");

    const asleep = buttons(root)[1];
    expect(asleep?.classList.contains("novideo")).toBe(true);
    expect(asleep?.title).toBe("No video — PC asleep?");
    expect(root.querySelector(".sig")?.textContent).toBe("No video · PC asleep?");
    expect(root.querySelector(".warn-ic")).toBeNull();
  });

  it("stops pulsing when the request is done", async () => {
    const { store } = fakeApp({ requestInput: async () => "r1" });
    store.putSwitch(desk);
    const { root } = await mount("switch-list");

    buttons(root)[0]?.click();
    await settle();
    expect(root.querySelectorAll(".switching")).toHaveLength(1);

    store.handle({ type: "switch-request", ...testRequest("r1", "s1", 1, "done") });
    store.handle({ type: "switch.state", ...desk, activeInput: 1 });
    await settle();

    expect(root.querySelectorAll(".switching")).toHaveLength(0);
    expect(buttons(root)[0]?.getAttribute("aria-pressed")).toBe("true");
  });

  it("says why a request was refused under the switch's buttons", async () => {
    const problem = {
      message: "Switch 'desk-kvm' is off.",
      tags: ["kvm-off"],
      severity: 0,
      isRetryable: false,
      source: null,
      exceptionSummary: null,
    };
    const { store } = fakeApp({ requestInput: () => Promise.reject(new ApiError(503, [problem])) });
    store.putSwitch(desk);
    const { root } = await mount("switch-list");

    buttons(root)[0]?.click();
    await settle();

    expect(root.querySelector(".note")?.textContent).toBe("Desk KVM is off.");
  });

  it("points to Settings when there are no switches", async () => {
    fakeApp();
    const { root } = await mount("switch-list");

    expect(root.querySelector(".empty-note a")?.getAttribute("href")).toBe("#/settings");
  });
});
