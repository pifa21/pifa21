"""FIFA 20 FUT match time of day from the host (Admin Panel), set per match in CardsDLL's memory only.

FIFA 20's FUT Rivals/Friendlies match setup copies the player's LOCAL game setting 7 (time of day) into the match
(CardsDLL 0x1801aa4c0: setting 8 -> +0x18c4, setting 7 -> +0x18c8 at RVA 0x1AA5A8); only the FUT Champions flow
writes setting 7 from the server's championsWeekendLeagueTimeOfDay first. So the server's value never reached Rivals.
This sends that one store through a small cave that uses a value slot when it is set (1 day, 3 night; -1 keeps the
player's own setting). The bridge fills the slot from each FUT match reply, so Random is the same for both players.
Exact-build only; the DLL on disk is never edited.
"""
from __future__ import annotations

import ctypes
import ctypes.wintypes as wt
import struct

from PATCH_RUNNING_FIFA20_FOCUS_GUARD import PAGE_EXECUTE_READWRITE, PROCESS_ACCESS, allocate_near, kernel32, write_exact
from cardsdll_native_ping_guard import DLL_SHA256, module, process_image, read_exact, sha256_file

SITE_RVA = 0x1AA5A8
ORIGINAL = bytes.fromhex("899ec8180000" "488b5c2458")   # mov [rsi+0x18c8],ebx ; mov rbx,[rsp+0x58]
SLOT_OFFSET = 0x30                                      # value slot inside the cave


def make_cave(cave: int, back: int) -> bytes:
    slot = cave + SLOT_OFFSET
    code = b"\x8b\x05" + struct.pack("<i", slot - (cave + 6))   # mov eax,[rip+slot]
    code += b"\x83\xf8\xff\x74\x02\x89\xc3"                     # cmp eax,-1 ; je +2 ; mov ebx,eax
    code += ORIGINAL                                             # the two replaced instructions
    code += b"\xff\x25\x00\x00\x00\x00" + struct.pack("<Q", back)   # jmp [rip] -> after the site
    return code.ljust(SLOT_OFFSET, b"\xcc")


def set_time(pid: int, time_of_day: int) -> str:
    """Make FIFA 20 (PID) play its next FUT match at time_of_day (1 day, 3 night, -1 the player's own setting)."""
    handle = kernel32.OpenProcess(PROCESS_ACCESS, False, pid)
    if not handle:
        raise RuntimeError(f"Cannot open FIFA20 PID {pid}: {ctypes.get_last_error()}")
    try:
        image = process_image(handle)
        path, base = module(handle)
        if path.parent != image.parent or sha256_file(path) != DLL_SHA256:
            raise RuntimeError(f"Unsupported CardsDLL {path}; no write")
        site = base + SITE_RVA
        current = read_exact(handle, site, len(ORIGINAL))
        if current == ORIGINAL:
            cave = allocate_near(handle, site)
            write_exact(handle, cave, make_cave(cave, site + len(ORIGINAL)) + struct.pack("<i", time_of_day))   # RWX page
            old = wt.DWORD()
            if not kernel32.VirtualProtectEx(handle, ctypes.c_void_p(site), len(ORIGINAL), PAGE_EXECUTE_READWRITE, ctypes.byref(old)):
                raise RuntimeError(f"VirtualProtectEx failed: {ctypes.get_last_error()}")
            try:
                write_exact(handle, site, b"\xe9" + struct.pack("<i", cave - (site + 5)) + b"\x90" * (len(ORIGINAL) - 5))
            finally:
                kernel32.VirtualProtectEx(handle, ctypes.c_void_p(site), len(ORIGINAL), old.value, ctypes.byref(wt.DWORD()))
            return f"time of day {time_of_day} installed in PID {pid} (cave 0x{cave:X})"
        if current[0] != 0xE9:
            raise RuntimeError(f"Unexpected bytes at RVA 0x{SITE_RVA:X}: {current.hex()}; no write")
        cave = site + 5 + struct.unpack("<i", current[1:5])[0]
        if read_exact(handle, cave, SLOT_OFFSET) != make_cave(cave, site + len(ORIGINAL)):
            raise RuntimeError("RVA 0x1AA5A8 jumps to an unknown patch; no write")
        write_exact(handle, cave + SLOT_OFFSET, struct.pack("<i", time_of_day))   # cave page is RWX
        return f"time of day {time_of_day} set in PID {pid}"
    finally:
        kernel32.CloseHandle(handle)
