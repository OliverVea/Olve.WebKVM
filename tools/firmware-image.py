"""Makes a firmware image from the xiao ELF with a given version in its ESP-IDF app header.

The firmware reports the app header's version (sys::firmware_version), so one ELF gives any number of images
that differ only in that field: the release image and its `-next` twin, which a test installs on top of it.

    python tools/firmware-image.py <elf> <version> <out.bin>

Run it with the ESP-IDF Python environment, which has esptool. Writes <out.bin> and prints its SHA-256.
"""

import hashlib
import os
import shutil
import struct
import subprocess
import sys
import tempfile

APP_DESC_SECTION = b".flash.appdesc"
APP_DESC_MAGIC = 0xABCD5432
VERSION_OFFSET = 16  # magic_word, secure_version, reserv1[2]
VERSION_SIZE = 32  # char version[32], NUL-terminated

# The ESPHome builds' flash settings and chip revisions (firmware/README.md, "Build and test").
ELF2IMAGE = [
    "--chip", "esp32c3", "elf2image",
    "--flash_mode", "dio", "--flash_freq", "80m", "--flash_size", "4MB", "--elf-sha256-offset", "0xb0",
    "--min-rev", "3", "--min-rev-full", "3", "--max-rev-full", "199",
]


def app_desc_offset(elf: bytes) -> int:
    if elf[:4] != b"\x7fELF" or elf[4] != 1 or elf[5] != 1:
        sys.exit("not a little-endian ELF32 file")
    shoff, = struct.unpack_from("<I", elf, 0x20)
    shentsize, shnum, shstrndx = struct.unpack_from("<HHH", elf, 0x2E)
    strtab_off = struct.unpack_from("<I", elf, shoff + shstrndx * shentsize + 0x10)[0]
    for i in range(shnum):
        name, _, _, _, offset, size = struct.unpack_from("<IIIIII", elf, shoff + i * shentsize)
        end = elf.index(b"\0", strtab_off + name)
        if elf[strtab_off + name:end] == APP_DESC_SECTION:
            if struct.unpack_from("<I", elf, offset)[0] != APP_DESC_MAGIC or size < VERSION_OFFSET + VERSION_SIZE:
                sys.exit(f"{APP_DESC_SECTION.decode()} holds no app description")
            return offset
    sys.exit(f"no {APP_DESC_SECTION.decode()} section")


def main() -> None:
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    elf_path, version, out = sys.argv[1:]
    encoded = version.encode("ascii")
    if not encoded or len(encoded) >= VERSION_SIZE:
        sys.exit(f"the version must be 1 to {VERSION_SIZE - 1} ASCII characters: {version!r}")
    elf = bytearray(open(elf_path, "rb").read())
    at = app_desc_offset(elf) + VERSION_OFFSET
    elf[at:at + VERSION_SIZE] = encoded.ljust(VERSION_SIZE, b"\0")
    with tempfile.TemporaryDirectory() as tmp:
        patched = os.path.join(tmp, "webkvm-xiao")
        open(patched, "wb").write(elf)
        image = os.path.join(tmp, "firmware.bin")
        subprocess.run([sys.executable, "-m", "esptool", *ELF2IMAGE, "-o", image, patched],
                       check=True, stdout=subprocess.DEVNULL)
        os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
        shutil.copyfile(image, out)
    print(hashlib.sha256(open(out, "rb").read()).hexdigest())


if __name__ == "__main__":
    main()
