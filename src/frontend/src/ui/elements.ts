import { AddDevice } from "./add-device.js";
import { AuthBar, KvmApp } from "./kvm-app.js";
import { LogPanel } from "./log-panel.js";
import { SettingsView } from "./settings-view.js";
import { SwitchList } from "./switch-list.js";
import { TargetList } from "./target-list.js";

/** Defines the control panel's elements, once; call {@link provide} first. */
export function defineElements(): void {
  for (const element of [
    SwitchList,
    TargetList,
    LogPanel,
    SettingsView,
    AddDevice,
    AuthBar,
    KvmApp,
  ]) {
    if (!customElements.get(element.tagName)) customElements.define(element.tagName, element);
  }
}
