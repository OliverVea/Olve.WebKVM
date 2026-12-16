"""The KVM twin: a KCEVE HDMI KVM as the virtual XIAO's firmware sees it, on esp-emu's co-simulation socket.

The pins are the carrier's (firmware/xiao/src/hw.rs), the behaviour the KVM's as kvm-carrier measured it:
- K1-K4 (GPIO3-6) are the front buttons: the firmware pulls one low for 150 ms per press. A low pulse of 50 ms to 1 s
  is a press; the line it was on selects input 4, 3, 2 or 1 (LineMap::KVM in firmware/protocol/src/press.rs).
- JP1 (GPIO7 = GPIO1, GPIO10 = GPIO2, GPIO20 = SW) shows the active input as two bits, input = 2*GPIO1 + GPIO2 + 1
  (firmware/protocol/src/jp1.rs). On a change the bits take the new code as SW falls, and SW stays low for 1.0 s.
- The serial log (UART1, which the firmware reads on GPIO8) says `Routing Change PortN=>TxA` for input 4 - N
  (firmware/protocol/src/serial.rs).
A press for the input already shown changes nothing, as on the KVM. The KVM is always on.
"""

import socket
import threading

import cosim_wire as wire

BUTTONS = {3: 1, 4: 2, 5: 3, 6: 4}  # GPIO: line K1-K4
LINE_INPUT = {1: 4, 2: 3, 3: 2, 4: 1}  # LineMap::KVM
JP1_GPIO1, JP1_GPIO2, JP1_SW = 7, 10, 20
STROBE_NS = 1_000_000_000
PRESS_MIN_NS, PRESS_MAX_NS = 50_000_000, 1_000_000_000


def bits(n):
    """JP1's two lines for input n: (GPIO1, GPIO2)."""
    code = n - 1
    return bool(code & 2), bool(code & 1)


class Uart1:
    """The KVM's serial TX, into esp-emu's UART1 bridge (--uart1-tcp). One client at a time; reconnects on use."""

    def __init__(self, port, log):
        self.port, self.log, self.sock = port, log, None

    def write(self, line):
        for _ in range(2):
            try:
                if self.sock is None:
                    self.sock = socket.create_connection(("127.0.0.1", self.port), timeout=5)
                self.sock.sendall(line.encode() + b"\r\n")
                return
            except OSError as e:
                self.log("uart1:", e)
                self.close()

    def close(self):
        if self.sock is not None:
            self.sock.close()
            self.sock = None


class KvmTwin:
    def __init__(self, cosim_port, uart1_port, input_, on_input, log):
        self.cosim_port = cosim_port
        self.uart = Uart1(uart1_port, log)
        self.input = input_
        self.on_input = on_input  # called with the new input after each change
        self.log = log
        self.now = 0
        self.fell = {}  # button GPIO: when it went low
        self.lock = threading.Lock()

    def run(self):
        """Serves the emulator until it exits. Returns when its socket closes."""
        sock = wire.connect(self.cosim_port)
        drive = (1 << JP1_GPIO1) | (1 << JP1_GPIO2) | (1 << JP1_SW)
        watch = sum(1 << pin for pin in BUTTONS)
        wire.send(sock, wire.register("kvm-twin", wire.gpio_claim(drive, watch)))
        topic, ack = wire.recv(sock)
        ok, reason = wire.accepted(ack)
        if not ok:
            raise RuntimeError(f"the emulator refused the KVM twin on {topic}: {reason}")
        self.sock = sock
        started = False
        try:
            while True:
                topic, payload = wire.recv(sock)
                if topic is None:
                    return
                msg = wire.decode(payload)
                if wire.SIM_TIME in msg:
                    self.now = msg[wire.SIM_TIME]
                if not started and topic == "SIM/CLOCK":
                    started = True
                    self.show(self.input, self.now, strobe=False)
                    self.log(f"KVM twin attached, showing input {self.input}")
                level = wire.gpio_level(msg)
                if level is not None and started:
                    self.button(*level)
        except (ConnectionError, OSError):
            return
        finally:
            sock.close()
            self.uart.close()

    def button(self, pin, high):
        line = BUTTONS.get(pin)
        if line is None:
            return
        if not high:
            self.fell[pin] = self.now
            return
        fell = self.fell.pop(pin, None)
        if fell is None:
            return
        width = self.now - fell
        if not PRESS_MIN_NS <= width <= PRESS_MAX_NS:
            self.log(f"K{line} low for {width / 1e6:.0f} ms: not a press")
            return
        target = LINE_INPUT[line]
        self.log(f"K{line} pressed ({width / 1e6:.0f} ms): input {target}")
        if target == self.input:
            return
        self.uart.write(f"Routing Change Port{4 - target}=>TxA")
        self.show(target, self.now, strobe=True)
        self.input = target
        self.on_input(target)

    def show(self, n, at, strobe):
        g1, g2 = bits(n)
        if strobe:
            wire.send(self.sock, wire.gpio_drive(at, JP1_SW, False))
        wire.send(self.sock, wire.gpio_drive(at, JP1_GPIO1, g1))
        wire.send(self.sock, wire.gpio_drive(at, JP1_GPIO2, g2))
        wire.send(self.sock, wire.gpio_drive(at + STROBE_NS if strobe else at, JP1_SW, True))
