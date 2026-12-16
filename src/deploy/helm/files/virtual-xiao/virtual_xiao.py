#!/usr/bin/env python3
"""The virtual XIAO: one emulated XIAO on beta for good, a device switch like the real ones.

esp-emu (the emulator tools/firmware-emu.py runs once per pipeline run) runs the firmware here as a long-lived
service, with its flash on the pod's volume: each update WebKVM gives it is written there, so every push's
beta-device updates it from what the push before left, A/B slots, trial, confirm and rollback as on a real unit.
Its pins are on the KVM twin (kvm_twin.py), so presses and JP1 work as on a KVM.

On a volume with no flash yet, it sets the switch up (KEY) on WebKVM as a device switch that reads its state, from
the host as firmware-emu does, and writes the credential into the NVS of an image of SEED_FIRMWARE from the firmware
registry. Then it runs the emulator, and:
- copies the whole flash to the volume every SNAPSHOT_SECONDS and when the pod is stopped (SIGTERM): a copy taken
  mid-write is what a power cut leaves, which the firmware must survive anyway;
- restarts the emulator when it exits;
- sets the switch up again, keeping the image it runs, when the switch is gone from WebKVM.
A panic on the console is logged with its dump; WebKVM sees it as the next boot's reset reason.

Settings, from the environment (the chart's virtualXiao values):
  WEBKVM_API       WebKVM's base URL, e.g. http://olve-webkvm (the setup's WebSocket is ws://<that>/device/link)
  WEBKVM_TOKEN     a machine token of that WebKVM (the pipeline's)
  LINK_HOST        the host the firmware dials for the device link (wss), e.g. kvm-link-beta.ovea.pro
  KEY              the switch's key, e.g. virtual-xiao
  SEED_FIRMWARE    the registry tag the first image comes from, e.g. 0.1.0-6cc5015cf1ec
  FIRMWARE_REGISTRY  e.g. https://registry.ovea.pro/v2/olve-webkvm-firmware
  EMULATOR_URL, EMULATOR_SHA256, EMULATOR_BINARY  esp-emu's release tarball, pinned, and the binary in it
  DATA             the volume (default /data); SNAPSHOT_SECONDS (default 60)
"""

import hashlib
import io
import json
import os
import re
import shutil
import signal
import socket
import subprocess
import sys
import tarfile
import threading
import time
import urllib.request
from pathlib import Path

from kvm_twin import KvmTwin
from webkvm_device import EMU_NET, NVS, WIFI_PASS, WIFI_SSID, Api, log, nvs_image, set_up

DATA = Path(os.environ.get("DATA", "/data"))
FLASH = DATA / "flash.bin"
STATE = DATA / "state.json"
FLASH_SIZE = 0x400000
CONTROL_PORT, COSIM_PORT, UART1_PORT = 5701, 5702, 5703
PANIC = "Guru Meditation"
CHECK_SECONDS = 300

stopping = threading.Event()


def env(name):
    value = os.environ.get(name)
    if not value:
        sys.exit(f"{name} is unset")
    return value


def load_state():
    return json.loads(STATE.read_text()) if STATE.exists() else {}


def save_state(state):
    tmp = STATE.with_suffix(".tmp")
    tmp.write_text(json.dumps(state, indent=2))
    os.replace(tmp, STATE)


def fetch(url, accept=None):
    req = urllib.request.Request(url)
    if accept:
        req.add_header("Accept", accept)
    with urllib.request.urlopen(req, timeout=120) as r:
        return r.read()


def emulator():
    """esp-emu, downloaded once to the volume and checked against its SHA-256."""
    sha = env("EMULATOR_SHA256")
    binary = DATA / "emu" / sha / env("EMULATOR_BINARY")
    if not binary.exists():
        log("downloading esp-emu", env("EMULATOR_URL"))
        data = fetch(env("EMULATOR_URL"))
        if hashlib.sha256(data).hexdigest() != sha:
            sys.exit("esp-emu's tarball doesn't match EMULATOR_SHA256")
        with tarfile.open(fileobj=io.BytesIO(data)) as tar:
            tar.extractall(DATA / "emu" / sha, filter="data")
        binary.chmod(0o755)
    return binary


def seed_image(work):
    """SEED_FIRMWARE's build from the firmware registry: its dist directory (firmware.bin, bootloader.bin, ...)."""
    registry, tag = env("FIRMWARE_REGISTRY"), env("SEED_FIRMWARE")
    manifest = json.loads(fetch(f"{registry}/manifests/{tag}", "application/vnd.oci.image.manifest.v1+json"))
    layer = manifest["layers"][0]["digest"]
    blob = fetch(f"{registry}/blobs/{layer}")
    if "sha256:" + hashlib.sha256(blob).hexdigest() != layer:
        sys.exit(f"the registry's layer of {tag} doesn't match its digest")
    out = work / "seed"
    with tarfile.open(fileobj=io.BytesIO(blob)) as tar:
        tar.extractall(out, filter="data")
    return out  # firmware.bin, firmware.json, bootloader.bin, partition-table.bin (and next/, the -next twin)


def setup(api, key, version):
    """A new device switch on WebKVM, after removing one with the same key: (switch id, NVS image)."""
    for sw in api.call("GET", "/api/switches")[1]:
        if sw["key"] == key:
            log("removing the old switch", key, sw["id"])
            api.call("DELETE", f"/api/switches/{sw['id']}", ok=(200, 204, 404))
    link_url = re.sub(r"^http", "ws", api.base) + "/device/link"
    switch_id, device_id, credential, _ = set_up(api, link_url, key, version, name="virtual XIAO", reads_state=True)
    log("set up", key, switch_id)
    work = DATA / "work"
    work.mkdir(exist_ok=True)
    nvs = nvs_image(work, sys.executable, env("LINK_HOST"), device_id, credential)
    data = nvs.read_bytes()
    nvs.unlink()
    return switch_id, data


def first_flash(api, key):
    work = DATA / "work"
    work.mkdir(parents=True, exist_ok=True)
    dist = seed_image(work)
    version = json.loads((dist / "firmware.json").read_text())["version"]
    switch_id, nvs = setup(api, key, version)
    flash = bytearray(b"\xff" * FLASH_SIZE)
    for offset, part in ((0x0, "bootloader.bin"), (0x8000, "partition-table.bin"), (0x10000, "firmware.bin")):
        data = (dist / part).read_bytes()
        flash[offset:offset + len(data)] = data
    flash[NVS:NVS + len(nvs)] = nvs
    write_flash(bytes(flash))
    shutil.rmtree(work / "seed")
    save_state({"key": key, "switchId": switch_id, "seed": version, "input": 1})
    log("first image written", version)


def write_flash(data):
    tmp = FLASH.with_suffix(".tmp")
    tmp.write_bytes(data)
    os.replace(tmp, FLASH)


def control(command):
    with socket.create_connection(("127.0.0.1", CONTROL_PORT), timeout=30) as s:
        s.sendall((command + "\n").encode())
        s.shutdown(socket.SHUT_WR)
        reply = b""
        while chunk := s.recv(4096):
            reply += chunk
        return reply.decode().strip()


def snapshot():
    """The emulator's whole flash, onto the volume."""
    tmp = DATA / "snapshot.bin"
    control(f"read-region 0x0 {FLASH_SIZE:#x} {tmp}")
    if tmp.stat().st_size != FLASH_SIZE:
        raise RuntimeError(f"a snapshot of {tmp.stat().st_size} bytes")
    os.replace(tmp, FLASH)


class Emulator:
    def __init__(self, binary, state):
        self.state = state
        self.proc = subprocess.Popen(
            [str(binary), "--chip", "esp32c3", "--firmware", str(FLASH), "--net", EMU_NET,
             "--wifi-ssid", WIFI_SSID, "--wifi-password", WIFI_PASS,
             "--control-tcp", f"127.0.0.1:{CONTROL_PORT}", "--cosim-tcp", f"127.0.0.1:{COSIM_PORT}",
             "--uart1-tcp", f"127.0.0.1:{UART1_PORT}", "--log-color", "never"],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, text=True, errors="replace",
        )
        threading.Thread(target=self.console, daemon=True).start()
        threading.Thread(target=self.twin, daemon=True).start()

    def console(self):
        dump = None
        for line in self.proc.stdout:
            line = line.rstrip("\n")
            print(line, flush=True)
            if PANIC in line:
                dump = [line]
                self.state["panics"] = self.state.get("panics", 0) + 1
                save_state(self.state)
            elif dump is not None:
                dump.append(line)
                if "rst:" in line or len(dump) > 40:
                    log("PANIC", f"(#{self.state['panics']} on this unit):\n" + "\n".join(dump))
                    dump = None

    def on_input(self, n):
        self.state["input"] = n
        save_state(self.state)

    def twin(self):
        try:
            KvmTwin(COSIM_PORT, UART1_PORT, self.state.get("input", 1), self.on_input, log).run()
        except Exception as e:  # noqa: BLE001  (the emulator going away mid-registration, say)
            log("KVM twin:", e)
        if self.proc.poll() is None and not stopping.is_set():
            log("the KVM twin left a running emulator: restarting it")
            self.stop()

    def stop(self):
        self.proc.terminate()
        try:
            self.proc.wait(20)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait()


def switch_gone(api, state):
    """Whether the switch this unit was set up as is gone from WebKVM (removed, or the store reset)."""
    try:
        ids = {sw["id"] for sw in api.call("GET", "/api/switches")[1]}
    except Exception as e:  # noqa: BLE001  (WebKVM restarting: try again later)
        log("WebKVM unreachable:", e)
        return False
    return state.get("switchId") not in ids


def main():
    key = env("KEY")
    api = Api(env("WEBKVM_API"), env("WEBKVM_TOKEN"))
    snapshot_seconds = int(os.environ.get("SNAPSHOT_SECONDS", "60"))
    signal.signal(signal.SIGTERM, lambda *_: stopping.set())
    DATA.mkdir(parents=True, exist_ok=True)
    binary = emulator()
    while not FLASH.exists() or load_state().get("key") != key:
        try:
            first_flash(api, key)
        except Exception as e:  # noqa: BLE001  (WebKVM restarting in the same deploy, the registry away)
            log("the first setup failed, trying again in 30 s:", e)
            if stopping.wait(30):
                return
    state = load_state()

    while not stopping.is_set():
        log("starting the emulator", json.dumps(state))
        emu = Emulator(binary, state)
        last_snapshot = last_check = time.time()
        while emu.proc.poll() is None and not stopping.wait(1):
            now = time.time()
            if now - last_snapshot >= snapshot_seconds:
                last_snapshot = now
                try:
                    snapshot()
                except Exception as e:  # noqa: BLE001
                    log("snapshot failed:", e)
            if now - last_check >= CHECK_SECONDS:
                last_check = now
                if switch_gone(api, state):
                    log("the switch is gone from WebKVM: setting it up again, on the image it runs")
                    snapshot()
                    emu.stop()
                    switch_id, nvs = setup(api, key, state["seed"])
                    flash = bytearray(FLASH.read_bytes())
                    flash[NVS:NVS + len(nvs)] = nvs
                    write_flash(bytes(flash))
                    state["switchId"] = switch_id
                    save_state(state)
                    break
        if stopping.is_set():
            try:
                snapshot()
                log("flash saved")
            except Exception as e:  # noqa: BLE001
                log("the last snapshot failed:", e)
            emu.stop()
            return
        if emu.proc.poll() is not None:
            log("the emulator exited", emu.proc.returncode, "- restarting it in 5 s")
            time.sleep(5)


if __name__ == "__main__":
    main()
