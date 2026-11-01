"""Every endpoint in the given lists through route_fut on this process's storage (set AR20_TEST_STORAGE=postgres for
PostgreSQL); prints one JSON line per request with status and whether a database error was logged. Compare two runs.
Usage: python storage_parity_sweep.py <endpoints file>..."""
import json
import logging
import sys

sys.path.insert(0, __import__("os").path.dirname(__file__))
from _server import S  # noqa: E402

errors: list[str] = []


class Catch(logging.Handler):
    def emit(self, record):
        text = record.getMessage() + (self.format(record) if record.exc_info else "")
        if "pg.Error" in text or "antirevival20.data.pg" in text or "sqlite3." in text:
            errors.append(text[-300:])


logging.getLogger().addHandler(Catch())
S.STATE.add_credits(5_000_000)
for name in sys.argv[1:]:
    for line in open(name, encoding="utf-8"):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        method, path = line.split(" ", 1)
        errors.clear()
        try:
            status, _h, body = S.route_fut(method, path, {}, b"{}" if method != "GET" else b"")
        except Exception as exc:  # noqa: BLE001
            status, body = 0, repr(exc).encode()
        print(json.dumps({"req": line, "status": status, "dbError": errors[:1]}))
