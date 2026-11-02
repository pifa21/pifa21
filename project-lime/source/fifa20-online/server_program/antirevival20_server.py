"""AntiRevival20-Server.exe: the FIFA 20 server as one program, like FIFA 21's AntiRevival21-UltimateTeam-Server.exe.

PyInstaller packs the whole fifa20-online tree (server, data tables, client scripts) inside the program; this entry runs
anti_revival_fifa20.py from that copy with the same commands and arguments the launcher always used (host-prepare,
host-serve, admin-serve, db, accounts-add, client-join, ...). Paths inside the code stay exactly as in the source tree.
"""
import runpy
import sys
from pathlib import Path

# The launcher waits for printed lines (LOCAL SERVICES READY); a packed program ignores PYTHONUNBUFFERED and -u.
sys.stdout.reconfigure(line_buffering=True)
sys.stderr.reconfigure(line_buffering=True)

tree = Path(getattr(sys, "_MEIPASS", Path(__file__).resolve().parents[1].parent)) / "fifa20-online"
sys.path[:0] = [str(tree), str(tree / "localfut20"), str(tree / "runtime-source")]
sys.argv[0] = str(tree / "anti_revival_fifa20.py")
runpy.run_path(sys.argv[0], run_name="__main__")
