"""Guard one observed FIFA 20 null result without modifying the game on disk.

Only the SHA-256-identified FIFA20.exe and the exact observed instruction bytes
are accepted. The original call remains intact inside a small trampoline.
"""

from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import hashlib
import struct
import sys
from pathlib import Path


EXPECTED_EXE_SHA256 = "885d86bc01354587dcb3e3db410b6a2717fb987ca675112dffe7ab594af85630"
CALL_RVA = 0x00E0C7BB
RETURN_RVA = 0x00E0C7C0
NULL_PATH_RVA = 0x00E0C7C7
CALLEE_RVA = 0x00D88210
ORIGINAL = bytes.fromhex("e850baf7ff8b404889442444")

PROCESS_QUERY_INFORMATION = 0x0400
PROCESS_VM_OPERATION = 0x0008
PROCESS_VM_READ = 0x0010
PROCESS_VM_WRITE = 0x0020
PROCESS_ACCESS = (
    PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE
)
MEM_COMMIT = 0x1000
MEM_RESERVE = 0x2000
MEM_FREE = 0x10000
PAGE_EXECUTE_READ = 0x20
PAGE_EXECUTE_READWRITE = 0x40
LIST_MODULES_ALL = 3


class MEMORY_BASIC_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BaseAddress", ctypes.c_void_p),
        ("AllocationBase", ctypes.c_void_p),
        ("AllocationProtect", wt.DWORD),
        ("PartitionId", wt.WORD),
        ("RegionSize", ctypes.c_size_t),
        ("State", wt.DWORD),
        ("Protect", wt.DWORD),
        ("Type", wt.DWORD),
    ]


kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
psapi = ctypes.WinDLL("psapi", use_last_error=True)
kernel32.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
kernel32.OpenProcess.restype = wt.HANDLE
kernel32.CloseHandle.argtypes = [wt.HANDLE]
kernel32.CloseHandle.restype = wt.BOOL
kernel32.QueryFullProcessImageNameW.argtypes = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ctypes.POINTER(wt.DWORD)]
kernel32.QueryFullProcessImageNameW.restype = wt.BOOL
psapi.EnumProcessModulesEx.argtypes = [
    wt.HANDLE, ctypes.POINTER(wt.HMODULE), wt.DWORD, ctypes.POINTER(wt.DWORD), wt.DWORD
]
psapi.EnumProcessModulesEx.restype = wt.BOOL
kernel32.ReadProcessMemory.argtypes = [
    wt.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)
]
kernel32.ReadProcessMemory.restype = wt.BOOL
kernel32.WriteProcessMemory.argtypes = [
    wt.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)
]
kernel32.WriteProcessMemory.restype = wt.BOOL
kernel32.VirtualQueryEx.argtypes = [
    wt.HANDLE, ctypes.c_void_p, ctypes.POINTER(MEMORY_BASIC_INFORMATION), ctypes.c_size_t
]
kernel32.VirtualQueryEx.restype = ctypes.c_size_t
kernel32.VirtualAllocEx.argtypes = [
    wt.HANDLE, ctypes.c_void_p, ctypes.c_size_t, wt.DWORD, wt.DWORD
]
kernel32.VirtualAllocEx.restype = ctypes.c_void_p
kernel32.VirtualFreeEx.argtypes = [wt.HANDLE, ctypes.c_void_p, ctypes.c_size_t, wt.DWORD]
kernel32.VirtualFreeEx.restype = wt.BOOL
kernel32.VirtualProtectEx.argtypes = [
    wt.HANDLE, ctypes.c_void_p, ctypes.c_size_t, wt.DWORD, ctypes.POINTER(wt.DWORD)
]
kernel32.VirtualProtectEx.restype = wt.BOOL
kernel32.FlushInstructionCache.argtypes = [wt.HANDLE, ctypes.c_void_p, ctypes.c_size_t]
kernel32.FlushInstructionCache.restype = wt.BOOL


def fail(message: str) -> None:
    raise RuntimeError(message)


def read_exact(handle: int, address: int, size: int) -> bytes:
    buffer = ctypes.create_string_buffer(size)
    received = ctypes.c_size_t()
    if not kernel32.ReadProcessMemory(
        handle, ctypes.c_void_p(address), buffer, size, ctypes.byref(received)
    ) or received.value != size:
        fail(f"ReadProcessMemory failed at 0x{address:X}: {ctypes.get_last_error()}")
    return buffer.raw


def write_exact(handle: int, address: int, value: bytes) -> None:
    buffer = ctypes.create_string_buffer(value)
    written = ctypes.c_size_t()
    if not kernel32.WriteProcessMemory(
        handle, ctypes.c_void_p(address), buffer, len(value), ctypes.byref(written)
    ) or written.value != len(value):
        fail(f"WriteProcessMemory failed at 0x{address:X}: {ctypes.get_last_error()}")
    if not kernel32.FlushInstructionCache(handle, ctypes.c_void_p(address), len(value)):
        fail(f"FlushInstructionCache failed: {ctypes.get_last_error()}")
    if read_exact(handle, address, len(value)) != value:
        fail(f"Verification failed at 0x{address:X}")


def process_image(handle: int) -> tuple[Path, int]:
    buffer = ctypes.create_unicode_buffer(32768)
    length = wt.DWORD(len(buffer))
    if not kernel32.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(length)):
        fail(f"Cannot identify process image: {ctypes.get_last_error()}")
    path = Path(buffer.value)
    if path.name.lower() != "fifa20.exe":
        fail(f"PID belongs to {path.name}, not FIFA20.exe")
    modules = (wt.HMODULE * 1024)()
    needed = wt.DWORD()
    if not psapi.EnumProcessModulesEx(
        handle, modules, ctypes.sizeof(modules), ctypes.byref(needed), LIST_MODULES_ALL
    ) or needed.value < ctypes.sizeof(wt.HMODULE):
        fail(f"Cannot identify image base: {ctypes.get_last_error()}")
    base = int(modules[0])
    return path, base


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(4 * 1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def make_trampoline(base: int) -> bytes:
    # call [RIP+17]; test RAX; je null; jmp [RIP+14]; jmp [RIP+16]
    # The three absolute targets are data after the instructions. No register
    # is altered before the original call, and the non-null path is unchanged.
    code = bytes.fromhex("ff15110000004885c07406ff250e000000ff2510000000")
    targets = struct.pack(
        "<QQQ", base + CALLEE_RVA, base + RETURN_RVA, base + NULL_PATH_RVA
    )
    assert len(code) == 23 and len(targets) == 24
    return code + targets


def allocate_near(handle: int, call_address: int) -> int:
    lower = max(0x10000, call_address - 0x70000000)
    upper = call_address + 0x70000000
    cursor = lower
    info = MEMORY_BASIC_INFORMATION()
    while cursor < upper:
        size = kernel32.VirtualQueryEx(
            handle, ctypes.c_void_p(cursor), ctypes.byref(info), ctypes.sizeof(info)
        )
        if not size:
            break
        region_start = int(info.BaseAddress or 0)
        region_end = region_start + int(info.RegionSize)
        if info.State == MEM_FREE:
            first = (max(region_start, lower) + 0xFFFF) & ~0xFFFF
            for candidate in (first, first + 0x10000, first + 0x20000):
                if candidate + 0x1000 > min(region_end, upper):
                    break
                delta = candidate - (call_address + 5)
                if -(1 << 31) <= delta < (1 << 31):
                    allocated = kernel32.VirtualAllocEx(
                        handle, ctypes.c_void_p(candidate), 0x1000,
                        MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE
                    )
                    if allocated:
                        return int(allocated)
        cursor = region_end if region_end > cursor else cursor + 0x1000
    fail("No executable trampoline page available within near-jump range")


def patch_call(handle: int, address: int, cave: int) -> None:
    jump = b"\xE9" + struct.pack("<i", cave - (address + 5))
    old_protection = wt.DWORD()
    if not kernel32.VirtualProtectEx(
        handle, ctypes.c_void_p(address), len(jump), PAGE_EXECUTE_READWRITE,
        ctypes.byref(old_protection)
    ):
        fail(f"Cannot make call site writable: {ctypes.get_last_error()}")
    try:
        if read_exact(handle, address, len(ORIGINAL)) != ORIGINAL:
            fail("Call site changed during patch; refusing to overwrite")
        write_exact(handle, address, jump)
    finally:
        ignored = wt.DWORD()
        kernel32.VirtualProtectEx(
            handle, ctypes.c_void_p(address), len(jump), old_protection.value,
            ctypes.byref(ignored)
        )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    handle = kernel32.OpenProcess(PROCESS_ACCESS, False, args.pid)
    if not handle:
        fail(f"Cannot open FIFA20.exe PID {args.pid}: {ctypes.get_last_error()}")
    try:
        path, base = process_image(handle)
        actual_hash = sha256_file(path)
        if actual_hash != EXPECTED_EXE_SHA256:
            fail(f"Unsupported FIFA20.exe SHA-256: {actual_hash}")
        site = base + CALL_RVA
        current = read_exact(handle, site, len(ORIGINAL))
        if current[:5] != ORIGINAL[:5]:
            if current[0] == 0xE9:
                cave = site + 5 + struct.unpack("<i", current[1:5])[0]
                if read_exact(handle, cave, 47) == make_trampoline(base):
                    print(f"[SUCCESS] Focus guard already active in PID {args.pid}; image unchanged on disk.")
                    return 0
            fail(f"Unexpected instruction bytes at RVA 0x{CALL_RVA:X}: {current.hex()}")
        if current != ORIGINAL:
            fail(f"Surrounding signature mismatch at RVA 0x{CALL_RVA:X}: {current.hex()}")
        if args.dry_run:
            print(f"[SUCCESS] Focus guard signature verified for PID {args.pid}; no write performed.")
            return 0
        cave = allocate_near(handle, site)
        try:
            write_exact(handle, cave, make_trampoline(base))
            previous = wt.DWORD()
            if not kernel32.VirtualProtectEx(
                handle, ctypes.c_void_p(cave), 0x1000, PAGE_EXECUTE_READ,
                ctypes.byref(previous)
            ):
                fail(f"Cannot protect trampoline: {ctypes.get_last_error()}")
            patch_call(handle, site, cave)
        except Exception:
            jump = b"\xE9" + struct.pack("<i", cave - (site + 5))
            if read_exact(handle, site, 5) == jump:
                old_protection = wt.DWORD()
                if kernel32.VirtualProtectEx(
                    handle, ctypes.c_void_p(site), 5, PAGE_EXECUTE_READWRITE,
                    ctypes.byref(old_protection)
                ):
                    try:
                        write_exact(handle, site, ORIGINAL[:5])
                    finally:
                        ignored = wt.DWORD()
                        kernel32.VirtualProtectEx(
                            handle, ctypes.c_void_p(site), 5, old_protection.value,
                            ctypes.byref(ignored)
                        )
            if read_exact(handle, site, 5) == jump:
                fail("Patch rollback failed; trampoline retained to avoid a dangling jump")
            kernel32.VirtualFreeEx(handle, ctypes.c_void_p(cave), 0, 0x8000)
            raise
        print(
            f"[SUCCESS] Focus null guard active in PID {args.pid}: "
            f"FIFA20.exe+0x{CALL_RVA:X} -> 0x{cave:X}. No file on disk modified."
        )
        return 0
    finally:
        kernel32.CloseHandle(handle)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        print(f"[ERROR] Focus guard not installed: {error}", file=sys.stderr)
        sys.exit(1)
