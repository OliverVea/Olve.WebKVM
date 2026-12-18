"""The button listener: scans BLE on the host's adapter over a raw HCI socket (no BlueZ), checks the button box's
frames (AES-128-CCM, a counter above the last one run) and asks WebKVM to switch through the API it already has.

Settings from the environment (templates/button-listener.yaml):
  HCI_DEV        the adapter's index (0 = hci0)
  BOX_ADDRESS    the box's BLE address, XX:XX:XX:XX:XX:XX
  OUTPUTS        JSON: output slot "1".."4" -> switch key or null
  MIN_COUNTER    the lowest counter that may run (a floor under the state file)
  STATE_FILE     where the last counter run is kept
  KEY_FILE       the box's AES-128 key, 32 hex digits
  TOKEN_FILE     WebKVM machine token
  WEBKVM_API     WebKVM's base URL; empty = a dry run that only logs (bench use)
Logs: one JSON object per line on stdout. The key and the token are never logged.
"""

import fcntl
import hmac
import json
import os
import signal
import socket
import struct
import sys
import time
import urllib.error
import urllib.request

SOL_HCI = 0
HCI_FILTER = 2
HCI_TIME_STAMP = 3
HCIDEVUP = 0x400448C9
COPY_WINDOW_S = 1.0


# ---- AES-128 (encryption only, as CCM needs) and AES-CCM verification --------------------------------------------


def _rotl8(x, n):
    return ((x << n) | (x >> (8 - n))) & 0xFF


def _make_sbox():
    sbox = [0] * 256
    p = q = 1
    while True:
        p = p ^ ((p << 1) & 0xFF) ^ (0x1B if p & 0x80 else 0)
        q ^= q << 1
        q ^= q << 2
        q ^= q << 4
        q &= 0xFF
        if q & 0x80:
            q ^= 0x09
        sbox[p] = q ^ _rotl8(q, 1) ^ _rotl8(q, 2) ^ _rotl8(q, 3) ^ _rotl8(q, 4) ^ 0x63
        if p == 1:
            break
    sbox[0] = 0x63
    return sbox


SBOX = _make_sbox()


def _xtime(a):
    return ((a << 1) ^ 0x1B) & 0xFF if a & 0x80 else a << 1


class Aes128:
    def __init__(self, key):
        if len(key) != 16:
            raise ValueError("AES-128 needs a 16-byte key")
        w = [list(key[i : i + 4]) for i in range(0, 16, 4)]
        rcon = 1
        for i in range(4, 44):
            t = list(w[i - 1])
            if i % 4 == 0:
                t = [SBOX[b] for b in t[1:] + t[:1]]
                t[0] ^= rcon
                rcon = _xtime(rcon)
            w.append([a ^ b for a, b in zip(w[i - 4], t)])
        self.round_keys = [sum(w[r * 4 : r * 4 + 4], []) for r in range(11)]

    def encrypt(self, block):
        s = [a ^ b for a, b in zip(block, self.round_keys[0])]
        for r in range(1, 11):
            s = [SBOX[b] for b in s]
            s = [s[(i + 4 * (i % 4)) % 16] for i in range(16)]  # ShiftRows, column-major state
            if r < 10:
                m = []
                for c in range(4):
                    a0, a1, a2, a3 = s[4 * c : 4 * c + 4]
                    t = a0 ^ a1 ^ a2 ^ a3
                    m += [a0 ^ t ^ _xtime(a0 ^ a1), a1 ^ t ^ _xtime(a1 ^ a2), a2 ^ t ^ _xtime(a2 ^ a3), a3 ^ t ^ _xtime(a3 ^ a0)]
                s = m
            s = [a ^ b for a, b in zip(s, self.round_keys[r])]
        return bytes(s)


def _self_test():
    # FIPS-197 appendix C.1.
    got = Aes128(bytes(range(16))).encrypt(bytes.fromhex("00112233445566778899aabbccddeeff"))
    if got != bytes.fromhex("69c4e0d86a7b0430d8cdb78070b4c55a"):
        raise SystemExit("AES self-test failed")


def ccm_open(aes, nonce, aad, sealed, tag_len=8):
    """RFC 3610 with a 13-byte nonce (L=2). The plaintext, or None when the MIC doesn't match."""
    ct, tag = sealed[:-tag_len], sealed[-tag_len:]
    plain = b""
    for i in range(0, len(ct), 16):
        s = aes.encrypt(b"\x01" + nonce + struct.pack(">H", i // 16 + 1))
        plain += bytes(a ^ b for a, b in zip(ct[i : i + 16], s))
    x = aes.encrypt(bytes([0x40 | ((tag_len - 2) // 2) << 3 | 1]) + nonce + struct.pack(">H", len(plain)))
    for blob in (struct.pack(">H", len(aad)) + aad, plain):
        blob += bytes((-len(blob)) % 16)
        for i in range(0, len(blob), 16):
            x = aes.encrypt(bytes(a ^ b for a, b in zip(x, blob[i : i + 16])))
    s0 = aes.encrypt(b"\x01" + nonce + b"\x00\x00")
    expected = bytes(a ^ b for a, b in zip(x[:tag_len], s0[:tag_len]))
    return plain if hmac.compare_digest(expected, tag) else None


# ---- HCI ---------------------------------------------------------------------------------------------------------


class Hci:
    def __init__(self, dev):
        self.s = socket.socket(socket.AF_BLUETOOTH, socket.SOCK_RAW, socket.BTPROTO_HCI)
        try:
            fcntl.ioctl(self.s.fileno(), HCIDEVUP, dev)
        except OSError as e:
            if e.errno != 114:  # EALREADY: up already
                raise
        self.s.bind((dev,))
        # Events only. struct hci_ufilter is 16 bytes with its padding; the kernel refuses 14.
        self.s.setsockopt(SOL_HCI, HCI_FILTER, struct.pack("<IIIH2x", 1 << 4, 0xFFFFFFFF, 0xFFFFFFFF, 0))
        self.s.setsockopt(SOL_HCI, HCI_TIME_STAMP, 1)

    def command(self, ocf, params=b""):
        op = (0x08 << 10) | ocf
        self.s.send(struct.pack("<BHB", 1, op, len(params)) + params)
        deadline = time.time() + 2
        while time.time() < deadline:
            pkt, _ = self.recv()
            if pkt and pkt[1] == 0x0E and struct.unpack_from("<H", pkt, 4)[0] == op:
                return pkt[6]
        raise TimeoutError("no answer to HCI command %04x" % op)

    def recv(self):
        self.s.settimeout(0.5)
        try:
            data, anc, _, _ = self.s.recvmsg(1024, socket.CMSG_SPACE(16))
        except TimeoutError:
            return None, None
        ts = time.time()
        for level, kind, value in anc:
            if level == SOL_HCI and kind == HCI_TIME_STAMP and len(value) >= 16:
                sec, usec = struct.unpack("<qq", value[:16])
                ts = sec + usec / 1e6
        return data, ts

    def scan(self, on):
        if on:
            self.command(0x000C, b"\x00\x00")
            # Passive, 10 ms interval and window: the radio listens all the time.
            if st := self.command(0x000B, struct.pack("<BHHBB", 0, 0x10, 0x10, 0, 0)):
                raise OSError("LE Set Scan Parameters failed: 0x%02x" % st)
        st = self.command(0x000C, bytes([1 if on else 0, 0]))
        if st and on:
            raise OSError("LE Set Scan Enable failed: 0x%02x" % st)


def adv_reports(pkt):
    """LE Advertising Reports in an HCI event: (address as shown, rssi, data)."""
    if len(pkt) < 4 or pkt[0] != 0x04 or pkt[1] != 0x3E or pkt[3] != 0x02:
        return
    i = 5
    for _ in range(pkt[4]):
        addr = pkt[i + 2 : i + 8][::-1]
        ln = pkt[i + 8]
        data = pkt[i + 9 : i + 9 + ln]
        rssi = struct.unpack_from("b", pkt, i + 9 + ln)[0]
        i += 10 + ln
        yield addr, rssi, data


def manufacturer_data(data):
    i = 0
    while i < len(data):
        ln = data[i]
        if ln == 0:
            return None
        if data[i + 1] == 0xFF:
            return data[i + 2 : i + 1 + ln]
        i += 1 + ln
    return None


# ---- WebKVM ------------------------------------------------------------------------------------------------------


class WebKvm:
    def __init__(self, url, token, outputs):
        self.url, self.token, self.outputs = url.rstrip("/"), token, outputs

    def call(self, method, path, body=None):
        req = urllib.request.Request(self.url + path, method=method)
        req.add_header("Authorization", "Bearer " + self.token)
        if body is not None:
            req.add_header("Content-Type", "application/json")
            req.data = json.dumps(body).encode()
        try:
            with urllib.request.urlopen(req, timeout=5) as r:
                text = r.read()
                return r.status, json.loads(text) if text else None
        except urllib.error.HTTPError as e:
            text = e.read()
            try:
                return e.code, json.loads(text)
            except ValueError:
                return e.code, text.decode(errors="replace")[:200]

    def switches(self):
        st, body = self.call("GET", "/api/switches")
        if st != 200:
            raise RuntimeError("GET /api/switches answered %s" % st)
        return body

    def act(self, output, inp):
        if output == 0:
            return self.all_to(inp)
        key = self.outputs.get(str(output))
        sw = next((s for s in self.switches() if key and s["key"] == key), None)
        if sw is None:
            return {"result": "no switch", "output": output, "key": key}
        st, body = self.call("POST", "/api/switches/%s/requests" % sw["id"], {"input": inp})
        return {"result": st, "switch": key, "answer": brief(body)}

    def all_to(self, inp):
        # The machine on input N everywhere it sits: its "Switch all here" asks none unless all can take it.
        st, machines = self.call("GET", "/api/machines")
        if st == 200:
            for m in machines:
                if m["inputs"] and all(t["input"] == inp for t in m["inputs"]):
                    st, body = self.call("POST", "/api/machines/%s/requests" % m["id"])
                    return {"result": st, "machine": m.get("name"), "answer": brief(body)}
        out = []
        for s in self.switches():
            if s.get("inputCount", 0) >= inp:
                st, body = self.call("POST", "/api/switches/%s/requests" % s["id"], {"input": inp})
                out.append({"switch": s["key"], "result": st, "answer": brief(body)})
        return {"result": "per switch", "switches": out}


def brief(body):
    if isinstance(body, dict):
        return {k: body[k] for k in ("status", "title", "detail", "requestId", "id") if k in body}
    return body


def emit(**kv):
    kv.setdefault("t", round(time.time(), 6))
    print(json.dumps(kv), flush=True)


def read_file(path):
    with open(path) as f:
        return f.read().strip()


def main():
    _self_test()
    env = os.environ
    aes = Aes128(bytes.fromhex(read_file(env["KEY_FILE"])))
    box_text = env["BOX_ADDRESS"].upper()
    box = bytes.fromhex(box_text.replace(":", ""))
    state_file = env["STATE_FILE"]
    floor = int(env.get("MIN_COUNTER", "0"))
    try:
        with open(state_file) as f:
            saved = json.load(f)["counter"]
    except (OSError, ValueError, KeyError):
        saved = 0
    last = max(saved, floor)
    webkvm = None
    if env.get("WEBKVM_API"):
        webkvm = WebKvm(env["WEBKVM_API"], read_file(env["TOKEN_FILE"]), json.loads(env.get("OUTPUTS", "{}")))

    hci = Hci(int(env.get("HCI_DEV", "0")))

    def stop(*_):
        try:
            hci.scan(False)
        finally:
            emit(event="stop")
            sys.exit(0)

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    hci.scan(True)
    emit(event="start", box=box_text, last_counter=last, saved_counter=saved, min_counter=floor, target=webkvm.url if webkvm else "dry run")

    copies = {}  # counter -> [first ts, count, rssis]
    while True:
        pkt, ts = hci.recv()
        now = time.time()
        for ctr in [c for c, v in copies.items() if now - v[0] > COPY_WINDOW_S]:
            _, n, rssis = copies.pop(ctr)
            emit(event="burst", counter=ctr, copies=n, rssi_min=min(rssis), rssi_max=max(rssis),
                 rssi_avg=round(sum(rssis) / n, 1))
        if pkt is None:
            continue
        for addr, rssi, data in adv_reports(pkt):
            md = manufacturer_data(data)
            if not md or len(md) != 20 or md[:4] != b"\xff\xffWK":
                continue
            if addr != box:
                emit(event="unknown box", address=addr.hex(":").upper(), rssi=rssi)
                continue
            version, ctr = md[4], struct.unpack_from("<I", md, 5)[0]
            if ctr in copies:
                copies[ctr][1] += 1
                copies[ctr][2].append(rssi)
                continue
            if version != 1:
                emit(event="bad version", version=version)
                continue
            plain = ccm_open(aes, box + struct.pack("<I", ctr) + bytes([version]) + b"WK", md[:9], md[9:])
            if plain is None:
                emit(event="bad mic", counter=ctr, rssi=rssi)
                continue
            copies[ctr] = [ts, 1, [rssi]]
            output, inp, _cell = plain
            if ctr <= last:
                emit(event="replay", counter=ctr, last=last, rssi=rssi)
                continue
            last = ctr
            tmp = state_file + ".tmp"
            with open(tmp, "w") as f:
                json.dump({"counter": last}, f)
                f.flush()
                os.fsync(f.fileno())
            os.replace(tmp, state_file)
            frame = dict(event="frame", hci_ts=round(ts, 6), counter=ctr, output=output, input=inp, rssi=rssi)
            if webkvm is None:
                emit(**frame, action="dry run")
                continue
            try:
                emit(**frame, action=webkvm.act(output, inp))
            except Exception as e:  # a failed call must not stop the listener
                emit(**frame, action={"result": "error", "error": str(e)[:200]})


if __name__ == "__main__":
    main()
