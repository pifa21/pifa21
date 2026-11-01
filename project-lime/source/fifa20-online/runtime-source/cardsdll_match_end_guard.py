"""Opt-in, exact-build CardsDLL match-end parser guard for FIFA 20.

The bridge invokes this only immediately before forwarding /match/end.  It
changes two observed in-memory comparisons; the DLL on disk is never edited.
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import hashlib
import sys
from pathlib import Path

from PATCH_RUNNING_FIFA20_FOCUS_GUARD import (
    PROCESS_ACCESS, PAGE_EXECUTE_READWRITE, kernel32, psapi,
    process_image, read_exact, write_exact, sha256_file,
)

DLL_NAME = "CardsDLL_Win64_retail.dll"
DLL_SHA256 = "6a7078eb2b707fefb271c66b76ae0af03051da94170c68b832e0e99064ddc783"
# Both sites are the immediate byte in a compare against tokenizer status 10.
# The captured scalar match/end object terminates with status 8.  Both loops
# otherwise repeat at EOF.  Addresses are module-relative, never absolute.
SITES = (0x25C34E, 0x25C5EF)
ORIGINAL = b"\x0a"
GUARDED = b"\x08"
LIST_MODULES_ALL = 3

psapi.GetModuleFileNameExW.argtypes = [wt.HANDLE, wt.HMODULE, wt.LPWSTR, wt.DWORD]
psapi.GetModuleFileNameExW.restype = wt.DWORD


def cards_module(handle: int, exe_path: Path) -> tuple[Path, int]:
    modules = (wt.HMODULE * 1024)()
    needed = wt.DWORD()
    if not psapi.EnumProcessModulesEx(handle, modules, ctypes.sizeof(modules),
                                      ctypes.byref(needed), LIST_MODULES_ALL):
        raise RuntimeError(f"Cannot enumerate game modules: {ctypes.get_last_error()}")
    for module in modules[:needed.value // ctypes.sizeof(wt.HMODULE)]:
        path_buffer = ctypes.create_unicode_buffer(32768)
        if not psapi.GetModuleFileNameExW(handle, module, path_buffer, len(path_buffer)):
            continue
        path = Path(path_buffer.value)
        if path.name.lower() == DLL_NAME.lower():
            if path.parent != exe_path.parent:
                raise RuntimeError(f"CardsDLL outside the game directory: {path}")
            return path, int(module)
    raise RuntimeError("CardsDLL is not loaded into the selected FIFA20.exe")


def change(pid: int, undo: bool = False, dry_run: bool = False) -> str:
    handle = kernel32.OpenProcess(PROCESS_ACCESS, False, pid)
    if not handle:
        raise RuntimeError(f"Cannot open FIFA20.exe PID {pid}: {ctypes.get_last_error()}")
    try:
        exe_path, _ = process_image(handle)
        dll_path, base = cards_module(handle, exe_path)
        actual = sha256_file(dll_path)
        if actual != DLL_SHA256:
            raise RuntimeError(f"Unsupported CardsDLL SHA-256 {actual}; no write")
        before = [read_exact(handle, base + offset, 1) for offset in SITES]
        allowed = (ORIGINAL, GUARDED)
        if any(value not in allowed for value in before):
            raise RuntimeError(f"Unexpected parser bytes {[x.hex() for x in before]}; no write")
        desired = ORIGINAL if undo else GUARDED
        if dry_run:
            return f"Verified PID {pid}, CardsDLL SHA-256 {actual}, current {[x.hex() for x in before]}"
        changed: list[tuple[int, bytes]] = []
        try:
            for offset, previous in zip(SITES, before):
                if previous == desired:
                    continue
                address = base + offset
                old_protection = wt.DWORD()
                if not kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), 1,
                                                  PAGE_EXECUTE_READWRITE,
                                                  ctypes.byref(old_protection)):
                    raise RuntimeError(f"Cannot unprotect RVA 0x{offset:X}: {ctypes.get_last_error()}")
                try:
                    if read_exact(handle, address, 1) != previous:
                        raise RuntimeError(f"Concurrent change at RVA 0x{offset:X}")
                    write_exact(handle, address, desired)
                    changed.append((offset, previous))
                finally:
                    ignored = wt.DWORD()
                    kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), 1,
                                              old_protection.value, ctypes.byref(ignored))
        except Exception:
            for offset, previous in reversed(changed):
                address = base + offset
                old_protection = wt.DWORD()
                if kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), 1,
                                             PAGE_EXECUTE_READWRITE,
                                             ctypes.byref(old_protection)):
                    try:
                        write_exact(handle, address, previous)
                    finally:
                        ignored = wt.DWORD()
                        kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), 1,
                                                  old_protection.value, ctypes.byref(ignored))
            raise
        if any(read_exact(handle, base + offset, 1) != desired for offset in SITES):
            raise RuntimeError("Read-back verification failed")
        action = "restored" if undo else "guarded"
        return f"CardsDLL parser {action} in PID {pid}; RVAs {[hex(x) for x in SITES]}; disk unchanged"
    finally:
        kernel32.CloseHandle(handle)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--undo", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    try:
        print(change(args.pid, args.undo, args.dry_run))
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
