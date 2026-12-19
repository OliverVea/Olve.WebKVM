"""The listener's tests: python3 -B -m unittest discover -s src/deploy/helm/files/button-listener (tools/check.sh)."""

import json
import os
import struct
import tempfile
import unittest

import listener as L

KEY = bytes(range(16))
OTHER_KEY = bytes(range(16, 32))
BOX = bytes.fromhex("44B1765FBB62")
KID = "c6a13b37"  # AES-128-ECB of 16 zero bytes under KEY, from pyca/cryptography


def seal(aes, nonce, aad, plain, tag_len=8):
    """CCM encryption, the box's half: ccm_open's counterpart, checked against RFC 3610 below."""
    ct = b""
    for i in range(0, len(plain), 16):
        s = aes.encrypt(b"\x01" + nonce + struct.pack(">H", i // 16 + 1))
        ct += bytes(a ^ b for a, b in zip(plain[i : i + 16], s))
    x = aes.encrypt(bytes([0x40 | ((tag_len - 2) // 2) << 3 | 1]) + nonce + struct.pack(">H", len(plain)))
    for blob in (struct.pack(">H", len(aad)) + aad, plain):
        blob += bytes((-len(blob)) % 16)
        for i in range(0, len(blob), 16):
            x = aes.encrypt(bytes(a ^ b for a, b in zip(x, blob[i : i + 16])))
    s0 = aes.encrypt(b"\x01" + nonce + b"\x00\x00")
    return ct + bytes(a ^ b for a, b in zip(x[:tag_len], s0[:tag_len]))


def frame_ad(counter, output=1, inp=2, key=KEY, box=BOX):
    """The box's advert data: one manufacturer-specific AD structure holding a sealed frame."""
    header = b"\xff\xffWK" + bytes([1]) + struct.pack("<I", counter)
    md = header + seal(L.Aes128(key), box + struct.pack("<I", counter) + b"\x01WK", header, bytes([output, inp, 0]))
    return bytes([len(md) + 1, 0xFF]) + md


def report(ad, addr=BOX, rssi=-60):
    return bytes([0x00, 0x00]) + addr[::-1] + bytes([len(ad)]) + ad + struct.pack("b", rssi)


def event(*reports):
    body = bytes([0x02, len(reports)]) + b"".join(reports)
    return bytes([0x04, 0x3E, len(body)]) + body


class Ccm(unittest.TestCase):
    def test_rfc3610_packet_vector_1(self):
        aes = L.Aes128(bytes.fromhex("c0c1c2c3c4c5c6c7c8c9cacbcccdcecf"))
        nonce = bytes.fromhex("00000003020100a0a1a2a3a4a5")
        aad = bytes(range(8))
        sealed = bytes.fromhex("588c979a61c663d2f066d0c2c0f989806d5f6b61dac38417e8d12cfdf926e0")
        self.assertEqual(L.ccm_open(aes, nonce, aad, sealed), bytes(range(8, 31)))
        self.assertEqual(seal(aes, nonce, aad, bytes(range(8, 31))), sealed)


class Packets(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.state = os.path.join(self.dir.name, "state.json")
        self.listener, self.lines = self.make(self.state)

    def make(self, state):
        lines = []
        return L.Listener(L.Aes128(KEY), BOX, 10, state, None, log=lambda **kv: lines.append(kv)), lines

    def test_each_advert_is_run_or_skipped_on_its_own(self):
        addr = "44:B1:76:5F:BB:62"
        valid = event(report(frame_ad(11)))
        frame = {"event": "frame", "hci_ts": 5.0, "counter": 11, "output": 1, "input": 2, "rssi": -60,
                 "action": "dry run"}
        rows = [
            ("a valid frame", valid, [frame]),
            ("a length byte with nothing after it", event(report(b"\x05")),
             [{"event": "bad advert", "count": 1, "address": addr, "reason": "AD structure runs past the advert"}]),
            ("a last AD structure that runs past the end", event(report(b"\x02\x01\x06\x03")),
             [{"event": "bad advert", "count": 1, "address": addr, "reason": "AD structure runs past the advert"}]),
            ("a truncated report", valid[:-5],
             [{"event": "bad advert", "count": 1, "reason": "report runs past the event"}]),
            ("an event with fewer bytes than its report count", bytes([0x04, 0x3E, 0x02, 0x02, 0x01]),
             [{"event": "bad advert", "count": 1, "reason": "report runs past the event"}]),
            ("a junk advert, then a valid frame in the same event", event(report(b"\x05"), report(frame_ad(11))),
             [{"event": "bad advert", "count": 1, "address": addr, "reason": "AD structure runs past the advert"},
              frame]),
            ("another device's advert", event(report(b"\x02\x01\x06", addr=bytes(6))), []),
        ]
        for n, (name, pkt, want) in enumerate(rows):
            with self.subTest(name):
                listener, lines = self.make(os.path.join(self.dir.name, "%d.json" % n))
                listener.packet(pkt, 5.0, 5.0)
                self.assertEqual(lines, want)

    def test_bad_adverts_are_logged_once_then_counted_per_minute(self):
        junk = event(report(b"\x05"))
        for now in (100.0, 110.0, 120.0):
            self.listener.packet(junk, now, now)
        self.listener.packet(None, None, 159.0)
        self.assertEqual(len(self.lines), 1)
        self.listener.packet(None, None, 160.0)
        self.listener.packet(None, None, 221.0)
        self.listener.packet(junk, 222.0, 222.0)
        self.assertEqual([(l["count"], l.get("window_s")) for l in self.lines], [(1, None), (2, 60.0), (1, None)])

    def test_a_frame_saves_its_counter_with_the_key_id(self):
        self.listener.packet(event(report(frame_ad(11))), 5.0, 5.0)
        with open(self.state) as f:
            self.assertEqual(json.load(f), {"counter": 11, "key_id": L.key_id(L.Aes128(KEY))})

    def test_a_counter_at_or_below_the_last_is_a_replay(self):
        self.listener.packet(event(report(frame_ad(10))), 5.0, 5.0)
        self.assertEqual(self.lines, [{"event": "replay", "counter": 10, "last": 10, "rssi": -60}])


class State(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.path = os.path.join(self.dir.name, "state.json")
        self.kid = L.key_id(L.Aes128(KEY))

    def write(self, state):
        with open(self.path, "w") as f:
            json.dump(state, f)

    def saved(self):
        with open(self.path) as f:
            return json.load(f)

    def test_the_key_id_is_aes_of_zero_under_the_key(self):
        self.assertEqual(self.kid, KID)
        self.assertNotEqual(self.kid, L.key_id(L.Aes128(OTHER_KEY)))

    def test_the_same_key_keeps_its_counter(self):
        self.write({"counter": 244, "key_id": self.kid})
        last, info = L.load_state(self.path, self.kid, 242)
        self.assertEqual((last, info["state"]), (244, "same key"))
        self.assertEqual(self.saved(), {"counter": 244, "key_id": self.kid})

    def test_a_new_key_starts_again_from_the_floor(self):
        old = L.key_id(L.Aes128(OTHER_KEY))
        self.write({"counter": 244, "key_id": old})
        last, info = L.load_state(self.path, self.kid, 5)
        self.assertEqual((last, info), (5, {"state": "new key", "saved_counter": 244, "saved_key_id": old}))
        # The old key's counter stays until the new key's first frame, so going back to it keeps it.
        self.assertEqual(self.saved(), {"counter": 244, "key_id": old})

    def test_a_file_from_before_key_ids_keeps_its_counter_and_gains_the_id(self):
        self.write({"counter": 244})
        last, info = L.load_state(self.path, self.kid, 242)
        self.assertEqual((last, info["state"]), (244, "migrated"))
        self.assertEqual(self.saved(), {"counter": 244, "key_id": self.kid})

    def test_the_floor_raises_a_saved_counter(self):
        self.write({"counter": 3, "key_id": self.kid})
        self.assertEqual(L.load_state(self.path, self.kid, 242)[0], 242)

    def test_no_state_file_starts_from_the_floor(self):
        self.assertEqual(L.load_state(self.path, self.kid, 7), (7, {"state": "missing", "saved_counter": None}))


if __name__ == "__main__":
    unittest.main()
