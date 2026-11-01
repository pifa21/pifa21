"""AntiRevival match time of day for FUT online matches (FIFA 20), in the game's memory only.

FIFA20.exe's match setup (RVA 0x38023A0..0x3802780) takes the time of day from the online game's own setting
(GAME.ATTR fifaTourToD, read at RVA 0xB61AD0) only for mode 64 (ONLINE_ORGANIZED_TOURNAMENT; mode names table at file
offset 0x5527900, index - 1). FUT Champions (51), Rivals (53), online Friendlies (22) and Friendly competitive (66)
skip it, so every FUT match kept the game's default time: daylight. This redirects the single `cmp ecx,0x40; jne`
to a small table that also sends those FUT modes down FIFA's own tournament path. Without the attribute (offline
matches, or Admin Panel time = Default) that path finds -1 and changes nothing, exactly as before.
Exact-build only (same SHA-256 and bytes as the focus guard); nothing on disk is modified.
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import struct
import sys
from pathlib import Path

# The launcher's embedded Python (._pth) does not put the script's folder on sys.path: the import failed live 21:55.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from PATCH_RUNNING_FIFA20_FOCUS_GUARD import (  # noqa: E402
    EXPECTED_EXE_SHA256, PROCESS_ACCESS, PAGE_EXECUTE_READ, PAGE_EXECUTE_READWRITE, kernel32,
    allocate_near, process_image, read_exact, sha256_file, write_exact,
)

SITE_RVA = 0x38025DA                       # cmp ecx,0x40 ; jne +0x17f
ORIGINAL = bytes.fromhex("83f9400f857f010000")
TOUR_RVA = 0x38025E3                       # FIFA's fifaTourToD / fifaTourWeather override path
END_RVA = 0x3802762                        # no override
FUT_ONLINE_MODES = (0x40, 51, 53, 22, 66)  # tournament (original), Champions, Rivals, Friendlies, Friendly competitive


def make_cave(base: int) -> bytes:
    pairs = len(FUT_ONLINE_MODES) * 5
    code = b""
    for index, mode in enumerate(FUT_ONLINE_MODES):        # cmp ecx,imm8 ; je tour
        code += bytes([0x83, 0xF9, mode, 0x74, pairs + 14 - (index + 1) * 5])
    code += b"\xff\x25\x00\x00\x00\x00" + struct.pack("<Q", base + END_RVA)    # jmp [rip] -> no override
    code += b"\xff\x25\x00\x00\x00\x00" + struct.pack("<Q", base + TOUR_RVA)   # tour: jmp [rip] -> override path
    return code


def site_jump(site: int, cave: int) -> bytes:
    return b"\xE9" + struct.pack("<i", cave - (site + 5)) + b"\x90" * 4


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    handle = kernel32.OpenProcess(PROCESS_ACCESS, False, args.pid)
    if not handle:
        raise RuntimeError(f"Cannot open FIFA20.exe PID {args.pid}: {ctypes.get_last_error()}")
    try:
        path, base = process_image(handle)
        actual = sha256_file(path)
        if actual != EXPECTED_EXE_SHA256:
            raise RuntimeError(f"Unsupported FIFA20.exe SHA-256: {actual}")
        site = base + SITE_RVA
        current = read_exact(handle, site, len(ORIGINAL))
        if current != ORIGINAL:
            if current[0] == 0xE9:
                cave = site + 5 + struct.unpack("<i", current[1:5])[0]
                if read_exact(handle, cave, len(make_cave(base))) == make_cave(base):
                    print(f"[SUCCESS] Match time of day already active in PID {args.pid}.")
                    return 0
            raise RuntimeError(f"Unexpected bytes at RVA 0x{SITE_RVA:X}: {current.hex()}")
        if args.dry_run:
            print(f"[SUCCESS] Match time of day signature verified for PID {args.pid}; no write performed.")
            return 0
        cave = allocate_near(handle, site)
        write_exact(handle, cave, make_cave(base))
        previous = wt.DWORD()
        kernel32.VirtualProtectEx(handle, ctypes.c_void_p(cave), 0x1000, PAGE_EXECUTE_READ, ctypes.byref(previous))
        old = wt.DWORD()
        if not kernel32.VirtualProtectEx(handle, ctypes.c_void_p(site), len(ORIGINAL), PAGE_EXECUTE_READWRITE,
                                         ctypes.byref(old)):
            kernel32.VirtualFreeEx(handle, ctypes.c_void_p(cave), 0, 0x8000)
            raise RuntimeError(f"Cannot make the match setup writable: {ctypes.get_last_error()}")
        try:
            write_exact(handle, site, site_jump(site, cave))
        finally:
            ignored = wt.DWORD()
            kernel32.VirtualProtectEx(handle, ctypes.c_void_p(site), len(ORIGINAL), old.value, ctypes.byref(ignored))
        print(f"[SUCCESS] Match time of day active in PID {args.pid}: FIFA20.exe+0x{SITE_RVA:X} -> 0x{cave:X} "
              f"(FUT online modes use the online game's time of day). No file on disk modified.")
        return 0
    finally:
        kernel32.CloseHandle(handle)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        print(f"[ERROR] Match time of day not installed: {error}", file=sys.stderr)
        sys.exit(1)
