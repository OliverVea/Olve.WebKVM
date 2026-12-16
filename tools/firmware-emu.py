#!/usr/bin/env python3
"""The firmware's OTA and rollback, emulated: the real image on esp-emu against a WebKVM.

Sets a device up against WebKVM from the host (its half of the setup key exchange, as the API tests' FakeDevice does), writes
the credential into the emulated flash's NVS, boots the old image in the emulator, and lets WebKVM update it to the
image it ships. Resets at chosen points stand in for power cuts:

  download   while the image is being written to the other slot
  set-boot   after the boot slot is set, before the first boot of the new image
  trial      during the new image's trial, before a confirm
  confirmed  right after the new image is marked valid
  held       a held update: the app and bootloader hashes the device reports on trial, then a reject
  downloads  --downloads held updates in a row (25), each to its trial and rejected back, with each transfer's
             time: the TLS link's reads and writes overlap all through a transfer, so a race in them shows
             up here (about one transfer in five on 0.1.0+6cc5015cf1ec with WebKVM's 64 KiB window)

Each case reads otadata back (read-region) to show which slot boots and in which state, checks the device came back
on the image it should (the old one before a confirm, the new one after), and that it takes the next update. A panic
on the console (Guru Meditation) fails the run at once, with the register dump: the device would come back on its old
image, and a case would otherwise see only that. The downloads case counts its panics instead and goes on, so it
gives a rate, then fails if there was any.

Usage: firmware-emu.py --emu <esp-emu> --api <http(s)://webkvm> [--link-host <host[:port]>] --old <dir> --new-version <v>
       [--token-env NAME] [--cases download,set-boot,trial,held,downloads,confirmed] [--downloads N] [--work <dir>]

<dir> holds an image build: firmware.bin plus bootloader.bin and partition-table.bin. The WebKVM must ship
--new-version and reach the emulator's network: --link-host is what the device dials (the emulator's gateway,
10.0.2.1, is the host's 127.0.0.1). Without it, the link host WebKVM answers POST /api/device-setups with, which must
be its Devices:LinkHost: empty or the --api host (what it answers while that is unset) fails the run. A token, if any, comes from the environment, never the command line.
"""

import argparse
import hashlib
import json
import os
import re
import socket
import subprocess
import sys
import threading
import time
import uuid
from pathlib import Path
from urllib.parse import urlparse

# The WebKVM side of an emulated XIAO, shared with the virtual XIAO on beta (src/deploy/helm/files/virtual-xiao).
sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "src/deploy/helm/files/virtual-xiao"))
from webkvm_device import (  # noqa: E402
    EMU_NET,
    OTADATA,
    WIFI_PASS,
    WIFI_SSID,
    Api,
    flash_image,
    log,
    nvs_image,
    otadata,
    set_up,
)


# --- The emulator ----------------------------------------------------------------------------------------------------


PANIC = "Guru Meditation"


class Panic(Exception):
    def __init__(self, at, dump):
        super().__init__(dump)
        self.at = at


class Emulator:
    def __init__(self, emu, flash, work, control_port):
        self.work = work
        self.control_port = control_port
        self.lines = []
        self.panics = []
        self.counted = set()  # panics the downloads case counted and went on from
        self.cond = threading.Condition()
        self.out = open(work / "console.log", "a")
        self.proc = subprocess.Popen(
            [emu, "--chip", "esp32c3", "--firmware", str(flash), "--net", EMU_NET,
             "--wifi-ssid", WIFI_SSID, "--wifi-password", WIFI_PASS,
             "--control-tcp", f"127.0.0.1:{control_port}", "--log-file", str(work / "emu.log"), "--log-color", "never"],
            stdout=subprocess.PIPE, stdin=subprocess.DEVNULL, text=True, errors="replace",
        )
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.proc.stdout:
            self.out.write(line)
            self.out.flush()
            with self.cond:
                if PANIC in line:
                    self.panics.append(len(self.lines))
                self.lines.append(line.rstrip("\n"))
                self.cond.notify_all()

    def mark(self):
        with self.cond:
            return len(self.lines)

    def wait_for(self, pattern, since, timeout):
        rx = re.compile(pattern)
        end = time.time() + timeout
        with self.cond:
            while True:
                self._raise_on_panic(since)
                for i in range(since, len(self.lines)):
                    if rx.search(self.lines[i]):
                        return i + 1, self.lines[i]
                left = end - time.time()
                if left <= 0 or self.proc.poll() is not None:
                    raise TimeoutError(f"no console line matching {pattern!r}")
                self.cond.wait(left)

    def _raise_on_panic(self, since):
        at = next((i for i in self.panics if i >= since and i not in self.counted), None)
        if at is not None:
            # The dump: the panic line up to the reset that follows it, given a few seconds to come.
            end_by = time.time() + 5
            while (not any("rst:" in line for line in self.lines[at + 1:]) and time.time() < end_by
                   and self.proc.poll() is None):
                self.cond.wait(0.2)
            end = next((i for i in range(at + 1, len(self.lines)) if "rst:" in self.lines[i]), len(self.lines))
            raise Panic(at, "\n".join(self.lines[at:min(end, at + 40)]))

    def check_no_panic(self, since=0):
        with self.cond:
            self._raise_on_panic(since)

    def control(self, command):
        for _ in range(50):
            try:
                with socket.create_connection(("127.0.0.1", self.control_port), timeout=10) as s:
                    s.sendall((command + "\n").encode())
                    s.shutdown(socket.SHUT_WR)
                    reply = b""
                    while chunk := s.recv(4096):
                        reply += chunk
                    return reply.decode().strip()
            except ConnectionRefusedError:
                time.sleep(0.2)
        raise ConnectionError("no control channel")

    def otadata(self):
        path = self.work / "otadata.bin"
        reply = self.control(f"read-region {OTADATA:#x} 0x2000 {path}")
        return otadata(path.read_bytes()) | {"reply": reply}

    def stop(self):
        self.proc.terminate()
        try:
            self.proc.wait(10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        self.out.close()


# --- The cases -------------------------------------------------------------------------------------------------------

BOOTED = r"WebKVM firmware (\S+) on (ota_\d)"
CONNECTED = r"adopted"
TAKING = r"taking firmware"
ACTIVATING = r"restarting into the new firmware, on trial"
VALID = r"this image is marked valid"


def booted(emu, since, timeout=120):
    since, line = emu.wait_for(BOOTED, since, timeout)
    m = re.search(BOOTED, line)
    return since, m.group(1), m.group(2)


class Run:
    def __init__(self, args, api, switch_id, emu, old_version, new_version):
        self.args, self.api, self.switch_id, self.emu = args, api, switch_id, emu
        self.old, self.new = old_version, new_version
        self.results = []

    def update(self, hold=True):
        self.api.call("POST", f"/api/switches/{self.switch_id}/device/update{'?hold=true' if hold else ''}")

    def check(self, case, ok, detail):
        self.results.append({"case": case, "ok": bool(ok), **detail})
        log(("PASS" if ok else "FAIL"), case, json.dumps(detail))

    def on(self, since, version, slot=None, timeout=180):
        """Waits until the device boots on `version` and WebKVM sees it."""
        since_start = since
        since, running, running_slot = booted(self.emu, since, timeout)
        status = self.api.wait_device(self.switch_id, lambda s: s["connected"] and s["firmware"] == running, 120, f"WebKVM sees {running}")
        self.emu.check_no_panic(since_start)
        return since, running, running_slot, status

    def back_to_old(self, since):
        """From the new image on trial, back to the old one (reject), so the next case starts from the old image."""
        self.api.call("POST", f"/api/switches/{self.switch_id}/device/reject")
        return self.on(since, self.old)[0]

    def full_update(self, case, since, hold):
        """An update from start to its trial: the device back on the new image, on trial."""
        self.update(hold)
        since, running, slot, status = self.on(since, self.new)
        return since, running, slot, status

    def case_download(self, since):
        self.update()
        since, _ = self.emu.wait_for(TAKING, since, 60)
        time.sleep(1.5)  # into the image, before its end (the case checks no restart into it came first)
        self.emu.control("reset")
        since, running, slot, status = self.on(since, self.old)
        ota = self.emu.otadata()
        st = self.api.wait_device(self.switch_id, lambda s: s["update"] and s["update"]["phase"] == "failed", 60, "phase failed")
        self.check("download", running == self.old and ota["slot"] == slot, {"running": running, "slot": slot, "otadata": ota, "phase": st["update"]["phase"]})
        return self.next_update("download", since)

    def case_set_boot(self, since):
        self.update()
        since, _ = self.emu.wait_for(ACTIVATING, since, 300)
        self.emu.control("reset")
        since, running, slot, status = self.on(since, self.new)
        ota = self.emu.otadata()
        self.check("set-boot", running == self.new and status["boot"]["onTrial"] and ota["state"] == "pendingVerify",
                   {"running": running, "slot": slot, "otadata": ota, "onTrial": status["boot"]["onTrial"]})
        since = self.back_to_old(since)
        return self.next_update("set-boot", since)

    def case_trial(self, since):
        since, running, slot, status = self.full_update("trial", since, hold=True)
        before = self.emu.otadata()
        self.emu.control("reset")
        since, running, slot, status = self.on(since, self.old)
        ota = self.emu.otadata()
        st = self.api.wait_device(self.switch_id, lambda s: s["update"]["phase"] == "rolledBack", 60, "phase rolledBack")
        self.check("trial", running == self.old and before["state"] == "pendingVerify",
                   {"running": running, "slot": slot, "otadataBefore": before, "otadataAfter": ota, "phase": st["update"]["phase"]})
        return self.next_update("trial", since)

    def case_confirmed(self, since):
        since, running, slot, status = self.full_update("confirmed", since, hold=True)
        self.api.call("POST", f"/api/switches/{self.switch_id}/device/confirm")
        since, _ = self.emu.wait_for(VALID, since, 60)
        self.emu.control("reset")
        since, running, slot, status = self.on(since, self.new)
        ota = self.emu.otadata()
        self.check("confirmed", running == self.new and not status["boot"]["onTrial"] and ota["state"] == "valid",
                   {"running": running, "slot": slot, "otadata": ota, "onTrial": status["boot"]["onTrial"]})
        return since

    def case_held(self, since):
        """The pipeline's flow: held update, what the device reports on trial, then a reject back to the old image."""
        since, running, slot, status = self.full_update("held", since, hold=True)
        boot = self.api.wait_device(self.switch_id, lambda s: s["boot"]["appSha256"] is not None, 60, "firmware-status")["boot"]
        ota = self.emu.otadata()
        expected = hashlib.sha256((self.args.new_dir / "firmware.bin").read_bytes()).hexdigest() if self.args.new_dir else None
        bootloader = hashlib.sha256((self.args.old / "bootloader.bin").read_bytes()).hexdigest()
        self.check("held", bool(boot["onTrial"] and boot["trialEndsAt"] and ota["state"] == "pendingVerify"
                   and (expected is None or boot["appSha256"] == expected) and boot["bootloaderSha256"] == bootloader),
                   {"appSha256": boot["appSha256"], "expected": expected, "bootloaderSha256": boot["bootloaderSha256"],
                    "bootloaderFile": bootloader, "trialEndsAt": boot["trialEndsAt"], "otadata": ota})
        since = self.back_to_old(since)
        st = self.api.wait_device(self.switch_id, lambda s: s["update"]["phase"] == "rejected", 60, "rejected")
        ota = self.emu.otadata()
        self.check("held: reject", ota["slot"] != slot, {"otadata": ota, "phase": st["update"]["phase"]})
        return since

    def case_downloads(self, since):
        """Many whole transfers: each held update to its trial, then rejected back to the old image. A panic here is
        counted, and the next transfer starts once the device is back on the old image; the case fails if any came."""
        n_all, panics, seconds = self.args.downloads, [], []
        for n in range(1, n_all + 1):
            start = time.time()
            try:
                self.update(hold=True)
                since, _ = self.emu.wait_for(TAKING, since, 60)
                taking = time.time()
                since, _ = self.emu.wait_for(ACTIVATING, since, 300)
                seconds.append(round(time.time() - taking, 1))
                since, running, slot, status = self.on(since, self.new)
            except Panic as panic:
                self.emu.counted.add(panic.at)
                panics.append(n)
                log(f"PANIC downloads: {n}/{n_all}", panic.args[0].splitlines()[0])
                since = self.on(panic.at + 1, self.old)[0]
                self.api.wait_device(self.switch_id, lambda s: s["update"] and s["update"]["phase"] == "failed", 60, "phase failed")
                continue
            log(f"PASS downloads: {n}/{n_all}", json.dumps({"running": running, "slot": slot, "transferSeconds": seconds[-1],
                                                            "updateSeconds": round(time.time() - start, 1)}))
            since = self.back_to_old(since)
        mean = round(sum(seconds) / len(seconds), 1) if seconds else None
        self.check("downloads", not panics and len(seconds) == n_all,
                   {"transfers": n_all, "panics": len(panics), "panicked": panics, "meanTransferSeconds": mean,
                    "maxTransferSeconds": max(seconds, default=None)})
        return since

    def next_update(self, case, since):
        """The device, back on the old image, takes the next update to its trial, and goes back again."""
        since, running, slot, status = self.full_update(case, since, hold=True)
        self.check(f"{case}: next update", running == self.new and status["boot"]["onTrial"], {"running": running, "slot": slot})
        return self.back_to_old(since)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--emu", required=True)
    p.add_argument("--api", required=True)
    p.add_argument("--link-host", help="what the device dials; default the link host WebKVM answers the setup with")
    p.add_argument("--link-url", help="where the host reaches the link for setup; default ws(s)://<api host>/device/link")
    p.add_argument("--old", required=True, type=Path)
    p.add_argument("--new-dir", type=Path, help="the build WebKVM ships, to check the app hash against")
    p.add_argument("--new-version", required=True)
    p.add_argument("--token-env")
    p.add_argument("--cases", default="download,set-boot,trial,held,downloads,confirmed")
    p.add_argument("--downloads", type=int, default=25, help="transfers in the downloads case")
    p.add_argument("--work", type=Path, default=Path("emu-work"))
    p.add_argument("--control-port", type=int, default=5577)
    args = p.parse_args()

    args.work.mkdir(parents=True, exist_ok=True)
    token = os.environ.get(args.token_env) if args.token_env else None
    api = Api(args.api, token)
    old_version = json.loads((args.old / "firmware.json").read_text())["version"]
    link_url = args.link_url or re.sub(r"^http", "ws", args.api.rstrip("/")) + "/device/link"
    key = f"emu-{uuid.uuid4().hex[:6]}"
    switch_id, device_id, credential, answered = set_up(api, link_url, key, old_version)
    log("set up", key, switch_id)
    link_host = args.link_host or answered
    if not args.link_host and urlparse("//" + answered).hostname in (None, urlparse(args.api).hostname):
        api.call("DELETE", f"/api/switches/{switch_id}", ok=(200, 204, 404))
        sys.exit(f"WebKVM answered the link host {answered!r}, which a device can't dial: set its Devices:LinkHost")
    idf_python = os.environ.get("IDF_PYTHON", sys.executable)
    nvs = nvs_image(args.work, idf_python, link_host, device_id, credential)
    flash = flash_image(args.work, args.old, nvs)
    nvs.unlink()
    emu = Emulator(args.emu, flash, args.work, args.control_port)
    run = Run(args, api, switch_id, emu, old_version, args.new_version)
    try:
        since, running, slot, _ = run.on(0, old_version)
        log("booted", running, slot, json.dumps(emu.otadata()))
        for case in args.cases.split(","):
            log("case", case)
            since = getattr(run, "case_" + case.replace("-", "_"))(since)
        emu.check_no_panic()
    except Panic as panic:
        run.check("no panic", False, {"console": str(panic)})
        log(str(panic))
    finally:
        emu.stop()
        flash.unlink(missing_ok=True)
        api.call("DELETE", f"/api/switches/{switch_id}", ok=(200, 204, 404))
    (args.work / "results.json").write_text(json.dumps(run.results, indent=2))
    failed = [r for r in run.results if not r["ok"]]
    log(f"{len(run.results) - len(failed)} passed, {len(failed)} failed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
