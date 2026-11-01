"""Night for FUT online matches: the in-memory redirect sends FUT Champions/Rivals/Friendlies (51, 53, 22, 66) and the
original tournament mode (64) to FIFA20.exe's fifaTourToD override path; every other mode keeps "no override"."""
import struct
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "runtime-source"))
import PATCH_RUNNING_FIFA20_MATCH_TIME as P  # noqa: E402

BASE = 0x140000000


def run(mode: int) -> int:
    """Execute the cave's compare/branch table for one mode; returns the RVA it jumps to."""
    code = P.make_cave(BASE)
    pc = 0
    while code[pc] == 0x83:                       # cmp ecx, imm8 ; je rel8
        assert code[pc + 1] == 0xF9 and code[pc + 3] == 0x74
        if mode == code[pc + 2]:
            pc = pc + 5 + code[pc + 4]
            break
        pc += 5
    assert code[pc:pc + 6] == b"\xff\x25\x00\x00\x00\x00"
    return struct.unpack_from("<Q", code, pc + 6)[0] - BASE


class MatchTimePatch(unittest.TestCase):
    def test_fut_online_modes_take_the_time_of_day_path(self):
        for mode in (51, 53, 22, 66, 64):
            self.assertEqual(P.TOUR_RVA, run(mode), mode)
        for mode in (1, 9, 10, 27, 29, 30, 52, 63, 65):    # offline, Pro Clubs, other online modes: unchanged
            self.assertEqual(P.END_RVA, run(mode), mode)

    def test_loads_without_its_folder_on_the_path(self):
        # The launcher's embedded Python never adds the script folder (._pth): live 21:55 ModuleNotFoundError.
        import subprocess
        script = Path(P.__file__)
        out = subprocess.run([sys.executable, "-I", str(script), "--pid", "4", "--dry-run"], cwd=str(Path.home()),
                             capture_output=True, text=True)
        self.assertNotIn("ModuleNotFoundError", out.stderr)
        self.assertIn("Cannot open FIFA20.exe PID 4", out.stderr)

    def test_site_jump_replaces_exactly_the_original_instructions(self):
        site, cave = BASE + P.SITE_RVA, BASE + 0x10000000
        jump = P.site_jump(site, cave)
        self.assertEqual(len(P.ORIGINAL), len(jump))
        self.assertEqual(cave, site + 5 + struct.unpack("<i", jump[1:5])[0])


if __name__ == "__main__":
    unittest.main()
