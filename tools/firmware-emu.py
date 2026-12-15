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

Usage: firmware-emu.py --emu <esp-emu> --api <http(s)://webkvm> --link-host <host[:port]> --old <dir> --new-version <v>
       [--token-env NAME] [--cases download,set-boot,trial,held,downloads,confirmed] [--downloads N] [--work <dir>]

<dir> holds an image build: firmware.bin plus bootloader.bin and partition-table.bin. The WebKVM must ship
--new-version and reach the emulator's network: --link-host is what the device dials (the emulator's gateway,
10.0.2.1, is the host's 127.0.0.1). A token, if any, comes from the environment, never the command line.
"""

import argparse
import base64
import hashlib
import json
import os
import re
import socket
import ssl
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

OTADATA = 0x9000
NVS = 0x390000
NVS_SIZE = 0x70000
APP0 = 0x10000
EMU_NET = "user,net=10.0.2.0/24"
WIFI_SSID = "myssid"
WIFI_PASS = "mypassword"
OTA_STATES = {0: "new", 1: "pendingVerify", 2: "valid", 3: "invalid", 4: "aborted", 0xFFFFFFFF: "undefined"}


def log(*args):
    print(time.strftime("%H:%M:%S"), *args, flush=True)


# --- WebKVM's API ----------------------------------------------------------------------------------------------------


class Api:
    def __init__(self, base, token):
        self.base = base.rstrip("/")
        self.token = token

    def call(self, method, path, body=None, ok=(200, 201, 202, 204)):
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(self.base + path, data=data, method=method)
        req.add_header("Accept", "application/json")
        if data is not None:
            req.add_header("Content-Type", "application/json")
        if self.token:
            req.add_header("Authorization", f"Bearer {self.token}")
        try:
            with urllib.request.urlopen(req, timeout=30) as r:
                status, text = r.status, r.read().decode()
        except urllib.error.HTTPError as e:
            status, text = e.code, e.read().decode()
        if status not in ok:
            raise RuntimeError(f"{method} {path}: HTTP {status} {text[:300]}")
        return status, (json.loads(text) if text else None)

    def device(self, switch_id):
        return self.call("GET", f"/api/switches/{switch_id}/device")[1]

    def wait_device(self, switch_id, done, timeout, what):
        end = time.time() + timeout
        last = None
        while time.time() < end:
            last = self.device(switch_id)
            if done(last):
                return last
            time.sleep(1)
        raise TimeoutError(f"{what}: still {json.dumps(last)[:400]}")


# --- A minimal WebSocket client (RFC 6455): enough for the device half of setup ---------------------------------------


class WebSocket:
    def __init__(self, url, headers, subprotocol):
        m = re.match(r"(wss?)://([^/:]+)(?::(\d+))?(/.*)", url)
        scheme, host, port, path = m.group(1), m.group(2), m.group(3), m.group(4)
        port = int(port or (443 if scheme == "wss" else 80))
        sock = socket.create_connection((host, port), timeout=30)
        if scheme == "wss":
            sock = ssl.create_default_context().wrap_socket(sock, server_hostname=host)
        self.sock = sock
        key = base64.b64encode(os.urandom(16)).decode()
        lines = [
            f"GET {path} HTTP/1.1",
            f"Host: {host}:{port}",
            "Upgrade: websocket",
            "Connection: Upgrade",
            f"Sec-WebSocket-Key: {key}",
            "Sec-WebSocket-Version: 13",
            f"Sec-WebSocket-Protocol: {subprotocol}",
        ] + [f"{k}: {v}" for k, v in headers.items()]
        sock.sendall(("\r\n".join(lines) + "\r\n\r\n").encode())
        head = b""
        while b"\r\n\r\n" not in head:
            chunk = sock.recv(1)
            if not chunk:
                raise ConnectionError("closed during the upgrade")
            head += chunk
        status = head.split(b"\r\n", 1)[0].decode()
        if " 101 " not in status:
            raise ConnectionError(f"upgrade refused: {status}")

    def _recv_exact(self, n):
        out = b""
        while len(out) < n:
            chunk = self.sock.recv(n - len(out))
            if not chunk:
                raise ConnectionError("closed")
            out += chunk
        return out

    def send_text(self, obj):
        payload = json.dumps(obj).encode()
        header = bytearray([0x81])
        n = len(payload)
        if n < 126:
            header.append(0x80 | n)
        elif n < 65536:
            header.append(0x80 | 126)
            header += struct.pack(">H", n)
        else:
            header.append(0x80 | 127)
            header += struct.pack(">Q", n)
        mask = os.urandom(4)
        self.sock.sendall(bytes(header) + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(payload)))

    def recv(self):
        """The next text message as JSON; None once the socket closes."""
        while True:
            b0, b1 = self._recv_exact(2)
            n = b1 & 0x7F
            if n == 126:
                n = struct.unpack(">H", self._recv_exact(2))[0]
            elif n == 127:
                n = struct.unpack(">Q", self._recv_exact(8))[0]
            payload = self._recv_exact(n)
            op = b0 & 0x0F
            if op == 0x8:
                return None
            if op == 0x1:
                return json.loads(payload)

    def close(self):
        try:
            self.sock.sendall(bytes([0x88, 0x80]) + os.urandom(4))
        except OSError:
            pass
        self.sock.close()


# --- The device half of setup ----------------------------------------------------------------------------------------


def b64u(b):
    return base64.urlsafe_b64encode(b).rstrip(b"=").decode()


def unb64u(s):
    return base64.urlsafe_b64decode(s + "=" * (-len(s) % 4))


def point(key):
    return key.public_key().public_bytes(serialization.Encoding.X962, serialization.PublicFormat.UncompressedPoint)


def set_up(api, link_url, key, old_version):
    """A device switch set up from the host: (switch id, device id, credential)."""
    _, issued = api.call("POST", "/api/device-setups", {"key": key, "name": f"emulated {key}", "inputCount": 4, "readsState": False})
    ws = WebSocket(link_url, {"Authorization": f"Setup {issued['setupCode']}"}, "webkvm-device.1")
    next_id = [0]

    def send(msg):
        next_id[0] += 1
        msg["id"] = next_id[0]
        ws.send_text(msg)

    send({
        "type": "hello", "protocol": 1, "firmware": old_version, "chip": "esp32c3", "bootId": "e0e0",
        "resetReason": "powerOn", "uptimeSeconds": 1, "ota": {"slot": "ota_0", "pendingVerify": False}, "safeMode": False,
    })
    device_key = ec.generate_private_key(ec.SECP256R1())
    nonce = os.urandom(16)
    commitment = code = sealing = None
    while code is None:
        msg = ws.recv()
        if msg is None:
            raise ConnectionError("the service closed the setup socket")
        if msg["type"] == "setup-commit":
            commitment = unb64u(msg["commitment"])
            send({"type": "setup-key", "replyTo": msg["id"], "publicKey": b64u(point(device_key)), "nonce": b64u(nonce)})
        elif msg["type"] == "setup-reveal":
            ps, ns = unb64u(msg["publicKey"]), unb64u(msg["nonce"])
            if hashlib.sha256(ps + ns).digest() != commitment:
                raise ValueError("setup-reveal doesn't match setup-commit")
            service = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), ps)
            shared = device_key.exchange(ec.ECDH(), service)
            pd = point(device_key)
            digest = hashlib.sha256(b"webkvm-setup-v1" + pd + ps + nonce + ns).digest()
            code = f"{struct.unpack('>I', digest[:4])[0] % 1_000_000:06d}"
            sealing = HKDF(hashes.SHA256(), 32, nonce + ns, b"webkvm-credential-v1").derive(shared)
    confirmer = threading.Thread(target=lambda: api.call("POST", f"/api/device-setups/{issued['id']}/confirm", {"code": code}))
    confirmer.start()
    while True:
        msg = ws.recv()
        if msg is None:
            raise ConnectionError("the service closed the setup socket before the credential")
        if msg["type"] == "credential":
            sealed = unb64u(msg["sealed"])
            credential = AESGCM(sealing).decrypt(sealed[:12], sealed[12:], msg["deviceId"].encode())
            send({"type": "ack", "replyTo": msg["id"], "ok": True})
            break
    confirmer.join()
    ws.close()
    _, setup = api.call("GET", f"/api/device-setups/{issued['id']}")
    return setup["switchId"], msg["deviceId"], credential


# --- Flash -----------------------------------------------------------------------------------------------------------


def nvs_image(work, idf_python, link_host, device_id, credential):
    csv = work / "nvs.csv"
    cred = work / "credential.bin"
    cred.write_bytes(credential)
    csv.write_text(
        "key,type,encoding,value\n"
        "webkvm,namespace,,\n"
        f"wifi_ssid,data,string,{WIFI_SSID}\n"
        f"wifi_pass,data,string,{WIFI_PASS}\n"
        f"link_host,data,string,{link_host}\n"
        f"device_id,data,string,{device_id}\n"
        f"credential,file,binary,{cred}\n"
    )
    out = work / "nvs.bin"
    gen = Path(os.environ["IDF_PATH"]) / "components/nvs_flash/nvs_partition_generator/nvs_partition_gen.py"
    subprocess.run([idf_python, str(gen), "generate", str(csv), str(out), hex(NVS_SIZE)], check=True, capture_output=True)
    cred.unlink()
    return out


def flash_image(work, old_dir, nvs):
    flash = bytearray(b"\xff" * 0x400000)
    for offset, part in ((0x0, old_dir / "bootloader.bin"), (0x8000, old_dir / "partition-table.bin"), (APP0, old_dir / "firmware.bin"), (NVS, nvs)):
        data = part.read_bytes()
        flash[offset : offset + len(data)] = data
    out = work / "flash.bin"
    out.write_bytes(flash)
    return out


def otadata(raw):
    """The boot slot and the state of its image, as the bootloader reads otadata."""
    entries = []
    for sector in (0, 0x1000):
        seq, state, crc = struct.unpack_from("<I20xII", raw, sector)
        entries.append((seq, state))
    written = {seq: OTA_STATES.get(state, hex(state)) for seq, state in entries if seq not in (0, 0xFFFFFFFF)}
    # The bootloader boots the highest sequence number whose image isn't invalid or aborted; none: ota_0.
    usable = [seq for seq, state in written.items() if state not in ("invalid", "aborted")]
    if not usable:
        return {"slot": "ota_0", "state": "blank" if not written else "fallback", "written": written}
    seq = max(usable)
    return {"slot": f"ota_{(seq - 1) % 2}", "seq": seq, "state": written[seq], "written": written}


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
    p.add_argument("--link-host", required=True)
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
    switch_id, device_id, credential = set_up(api, link_url, key, old_version)
    log("set up", key, switch_id)
    idf_python = os.environ.get("IDF_PYTHON", sys.executable)
    nvs = nvs_image(args.work, idf_python, args.link_host, device_id, credential)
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
