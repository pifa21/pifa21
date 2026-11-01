"""Exact-build, reversible FIFA20 native SHOW_PING_VALUE guard.

Changes only the running process. CardsDLL on disk is never modified.
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import hashlib
import sys
import time
from pathlib import Path

DLL_NAME = "CardsDLL_Win64_retail.dll"
DLL_SHA256 = "6a7078eb2b707fefb271c66b76ae0af03051da94170c68b832e0e99064ddc783"
SITE = 0x170193
ORIGINAL = bytes.fromhex("0f b6 e8")       # movzx ebp, al
ENABLED = bytes.fromhex("40 b5 01")        # mov bpl, 1

PROCESS_ACCESS = 0x0400 | 0x0010 | 0x0020 | 0x0008
PAGE_EXECUTE_READWRITE = 0x40
LIST_MODULES_ALL = 3
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
psapi = ctypes.WinDLL("psapi", use_last_error=True)

kernel32.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
kernel32.OpenProcess.restype = wt.HANDLE
kernel32.CloseHandle.argtypes = [wt.HANDLE]
kernel32.ReadProcessMemory.argtypes = [wt.HANDLE, wt.LPCVOID, wt.LPVOID, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
kernel32.WriteProcessMemory.argtypes = [wt.HANDLE, wt.LPVOID, wt.LPCVOID, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
kernel32.VirtualProtectEx.argtypes = [wt.HANDLE, wt.LPVOID, ctypes.c_size_t, wt.DWORD, ctypes.POINTER(wt.DWORD)]
psapi.EnumProcessModulesEx.argtypes = [wt.HANDLE, ctypes.POINTER(wt.HMODULE), wt.DWORD, ctypes.POINTER(wt.DWORD), wt.DWORD]
psapi.GetModuleFileNameExW.argtypes = [wt.HANDLE, wt.HMODULE, wt.LPWSTR, wt.DWORD]
psapi.EnumProcesses.argtypes = [ctypes.POINTER(wt.DWORD), wt.DWORD, ctypes.POINTER(wt.DWORD)]
kernel32.QueryFullProcessImageNameW.argtypes = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ctypes.POINTER(wt.DWORD)]


def process_image(handle):
    buffer = ctypes.create_unicode_buffer(32768)
    size = wt.DWORD(len(buffer))
    if not kernel32.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(size)):
        raise RuntimeError(f"Cannot identify process image: {ctypes.get_last_error()}")
    path = Path(buffer.value)
    if path.name.lower() != "fifa20.exe":
        raise RuntimeError(f"Selected PID is not FIFA20.exe: {path}")
    return path


def fifa_pids():
    values = (wt.DWORD * 4096)()
    needed = wt.DWORD()
    if not psapi.EnumProcesses(values, ctypes.sizeof(values), ctypes.byref(needed)):
        return []
    found = []
    for pid in values[:needed.value // ctypes.sizeof(wt.DWORD)]:
        if not pid:
            continue
        handle = kernel32.OpenProcess(0x1000 | 0x0010, False, pid)
        if not handle:
            continue
        try:
            buffer = ctypes.create_unicode_buffer(32768)
            size = wt.DWORD(len(buffer))
            if kernel32.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(size)) and Path(buffer.value).name.lower() == "fifa20.exe":
                found.append(int(pid))
        finally:
            kernel32.CloseHandle(handle)
    return found


def read_exact(handle, address, size):
    buffer = ctypes.create_string_buffer(size)
    done = ctypes.c_size_t()
    if not kernel32.ReadProcessMemory(handle, ctypes.c_void_p(address), buffer, size, ctypes.byref(done)) or done.value != size:
        raise RuntimeError(f"ReadProcessMemory failed: {ctypes.get_last_error()}")
    return buffer.raw


def sha256_file(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def module(handle):
    modules = (wt.HMODULE * 1024)()
    needed = wt.DWORD()
    if not psapi.EnumProcessModulesEx(handle, modules, ctypes.sizeof(modules), ctypes.byref(needed), LIST_MODULES_ALL):
        raise RuntimeError(f"Cannot enumerate modules: {ctypes.get_last_error()}")
    for item in modules[:needed.value // ctypes.sizeof(wt.HMODULE)]:
        buffer = ctypes.create_unicode_buffer(32768)
        if psapi.GetModuleFileNameExW(handle, item, buffer, len(buffer)):
            path = Path(buffer.value)
            if path.name.lower() == DLL_NAME.lower():
                return path, int(item)
    raise RuntimeError("CardsDLL is not loaded")


def change(pid, undo=False, dry_run=False):
    handle = kernel32.OpenProcess(PROCESS_ACCESS, False, pid)
    if not handle:
        raise RuntimeError(f"Cannot open FIFA20 PID {pid}: {ctypes.get_last_error()}")
    try:
        image_path = process_image(handle)
        path, base = module(handle)
        if path.parent != image_path.parent:
            raise RuntimeError(f"CardsDLL outside FIFA folder: {path}")
        actual_hash = sha256_file(path)
        if actual_hash != DLL_SHA256:
            raise RuntimeError(f"Unsupported CardsDLL SHA-256 {actual_hash}; no write")
        address = base + SITE
        before = read_exact(handle, address, len(ORIGINAL))
        if before not in (ORIGINAL, ENABLED):
            raise RuntimeError(f"Unexpected bytes at RVA 0x{SITE:X}: {before.hex()}; no write")
        desired = ORIGINAL if undo else ENABLED
        if dry_run:
            return f"Verified PID {pid}; RVA 0x{SITE:X}; current={before.hex()}; disk unchanged"
        old = wt.DWORD()
        if not kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), len(desired), PAGE_EXECUTE_READWRITE, ctypes.byref(old)):
            raise RuntimeError(f"VirtualProtectEx failed: {ctypes.get_last_error()}")
        try:
            done = ctypes.c_size_t()
            source = ctypes.create_string_buffer(desired)
            if not kernel32.WriteProcessMemory(handle, ctypes.c_void_p(address), source, len(desired), ctypes.byref(done)) or done.value != len(desired):
                raise RuntimeError(f"WriteProcessMemory failed: {ctypes.get_last_error()}")
        finally:
            ignored = wt.DWORD()
            kernel32.VirtualProtectEx(handle, ctypes.c_void_p(address), len(desired), old.value, ctypes.byref(ignored))
        if read_exact(handle, address, len(desired)) != desired:
            raise RuntimeError("Read-back verification failed")
        action = "restored" if undo else "enabled"
        return f"Native SHOW_PING_VALUE {action}; PID {pid}; RVA 0x{SITE:X}; disk unchanged"
    finally:
        kernel32.CloseHandle(handle)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int)
    parser.add_argument("--wait-seconds", type=int, default=0)
    parser.add_argument("--undo", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    try:
        deadline = time.monotonic() + max(0, args.wait_seconds)
        while True:
            candidates = [args.pid] if args.pid else fifa_pids()
            if candidates:
                try:
                    print(change(candidates[0], args.undo, args.dry_run))
                    break
                except RuntimeError as exc:
                    if args.wait_seconds and ("not loaded" in str(exc) or "Cannot open" in str(exc)) and time.monotonic() < deadline:
                        time.sleep(0.25)
                        continue
                    raise
            if time.monotonic() >= deadline:
                raise RuntimeError("FIFA20.exe was not found before timeout")
            time.sleep(0.25)
    except Exception as exc:
        # The PowerShell launcher treats native stderr as terminating when its
        # ErrorActionPreference is Stop. A not-yet-loaded DLL is retryable.
        print(f"ERROR: {exc}")
        raise SystemExit(1)
