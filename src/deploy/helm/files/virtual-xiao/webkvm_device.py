"""An emulated XIAO's WebKVM side, shared by tools/firmware-emu.py (one device per run) and the virtual XIAO (one
device on beta for good, virtual_xiao.py beside this): WebKVM's API, the device half of setup over a minimal WebSocket
client, and the emulated flash (the credential in NVS, the image around it, otadata read back).

It lives in the Helm chart's files because the virtual XIAO's pod gets it from there (a ConfigMap);
tools/firmware-emu.py imports it from here.
"""

import base64
import hashlib
import json
import os
import re
import socket
import ssl
import struct
import subprocess
import threading
import time
import urllib.error
import urllib.request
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


def set_up(api, link_url, key, old_version, name=None, reads_state=False):
    """A device switch set up from the host: (switch id, device id, credential, the link host the service answered)."""
    _, issued = api.call("POST", "/api/device-setups",
                         {"key": key, "name": name or f"emulated {key}", "inputCount": 4, "readsState": reads_state})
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
    return setup["switchId"], msg["deviceId"], credential, issued.get("linkHost") or ""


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
