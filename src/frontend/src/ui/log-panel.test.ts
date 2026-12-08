import { describe, expect, it, vi } from "vitest";
import { settle, testLines, testSwitch } from "../kvm/fake-api.js";
import { fakeApp, fill, mount } from "./fake-app.js";

describe("<log-panel>", () => {
  it("shows the switch's log and appends what arrives without redrawing the rest", async () => {
    const { store } = fakeApp({
      getLog: async () => ({ lines: testLines("a", 1, 2), complete: true }),
    });
    store.putSwitch(testSwitch("s1", "desk-kvm"));
    const { root } = await mount("log-panel");
    await settle();

    const first = root.querySelector(".stream div");
    expect(root.querySelector(".lh h3")?.textContent).toBe("desk-kvm");
    expect(root.querySelectorAll(".stream div")).toHaveLength(2);

    store.handle({ type: "switch.log", switchId: "s1", lines: testLines("a", 3, 3) });
    await settle();

    const lines = [...root.querySelectorAll(".stream div")];
    expect(lines).toHaveLength(3);
    expect(lines[0]).toBe(first);
    expect(lines[2]?.textContent).toMatch(/desk-kvm line 3$/);
  });

  it("escapes what the switch sent", async () => {
    const { store } = fakeApp({
      getLog: async () => ({
        lines: [
          { id: "a-1", source: "serial", text: "<b>Port3</b>", receivedAt: "2026-12-08T12:00:00Z" },
        ],
        complete: true,
      }),
    });
    store.putSwitch(testSwitch("s1", "desk-kvm"));
    const { root } = await mount("log-panel");
    await settle();

    expect(root.querySelector(".stream div")?.textContent).toMatch(/<b>Port3<\/b>$/);
  });

  it("picks the switch in its header and remembers it", async () => {
    const getLog = vi.fn(async (id: string) => ({
      lines: testLines(id === "s2" ? "b" : "a", 1, 1),
      complete: true,
    }));
    const { store } = fakeApp({ getLog });
    store.putSwitch(testSwitch("s1", "desk-kvm"));
    store.putSwitch(testSwitch("s2", "usb-switch"));
    const { root } = await mount("log-panel");
    await settle();

    fill(root.querySelector<HTMLSelectElement>(".lh select")!, "s2");
    await settle();

    expect(getLog).toHaveBeenCalledWith("s2", undefined);
    expect(root.querySelector(".stream div")?.textContent).toMatch(/usb-switch line 1$/);
    expect(localStorage.getItem("webkvm.log-switch")).toBe("s2");
  });

  it("shows whether the live events are streaming", async () => {
    const { store } = fakeApp();
    store.putSwitch(testSwitch("s1", "desk-kvm"));
    const { root } = await mount("log-panel");

    store.setStatus("reconnecting");
    await settle();
    expect(root.querySelector(".lh .pill")?.textContent).toBe("reconnecting…");
    store.setStatus("streaming");
    await settle();
    expect(root.querySelector(".lh .pill")?.textContent).toBe("streaming");
  });
});
