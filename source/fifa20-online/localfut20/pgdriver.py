"""The AntiRevival 20 Server's PostgreSQL driver (antirevival20/data/pg.py) for localfut20's flat modules."""
import sys
from pathlib import Path

_ROOT = str(Path(__file__).resolve().parents[1])
if _ROOT not in sys.path:
    sys.path.append(_ROOT)

from antirevival20.data import pg as driver  # noqa: E402
