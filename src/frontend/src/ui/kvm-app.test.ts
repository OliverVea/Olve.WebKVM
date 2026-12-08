import { describe, expect, it } from "vitest";
import { settle } from "../kvm/fake-api.js";
import { fakeApp, fakeAuth, mount } from "./fake-app.js";
import { routeOf } from "./kvm-app.js";

describe("routeOf", () => {
  it("maps the hash to a page, the panel by default", () => {
    expect(["", "#/", "#/settings", "#/add-device", "#/elsewhere"].map(routeOf)).toEqual([
      "panel",
      "panel",
      "settings",
      "add-device",
      "panel",
    ]);
  });
});

describe("<kvm-app>", () => {
  it("shows the panel's sections, then Settings by the hash", async () => {
    fakeApp();
    location.hash = "";
    const { root } = await mount("kvm-app");

    expect([...root.querySelectorAll("section > h2")].map((h) => h.textContent)).toEqual([
      "Switches",
      "Machines",
      "Profiles",
      "Serial log",
    ]);

    location.hash = "#/settings";
    window.dispatchEvent(new HashChangeEvent("hashchange"));
    await settle();
    expect(root.querySelector("settings-view")).not.toBeNull();
    expect(root.querySelector("nav a")?.getAttribute("href")).toBe("#/");
  });
});

describe("<auth-bar>", () => {
  it("offers Log in only once the API said the page isn't signed in", async () => {
    const { store } = fakeApp();
    const { root } = await mount("auth-bar");
    expect(root.querySelector("[data-login]")).toBeNull();

    store.signedOut();
    await settle();
    expect(root.querySelector("[data-login]")).not.toBeNull();
  });

  it("names who is signed in", async () => {
    fakeApp({}, fakeAuth("Ada"));
    const { root } = await mount("auth-bar");

    expect(root.querySelector(".who")?.textContent).toBe("Ada");
    expect(root.querySelector("[data-logout]")).not.toBeNull();
  });
});
