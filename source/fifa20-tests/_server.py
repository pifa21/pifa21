"""One FIFA 20 server import for every test module, on an empty temporary runtime folder (never real club data).

AR20_TEST_STORAGE=postgres runs the same tests on the AntiRevival 20 Server's PostgreSQL storage: a fresh database on a
scratch cluster (%TEMP%/ar20-test-pg)."""
import os
import secrets
import sys
import tempfile
from pathlib import Path

_TMP = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
os.environ["LOCALFUT20_RUNTIME_ROOT"] = _TMP.name
_ONLINE = Path(__file__).resolve().parents[1] / "fifa20-online"
sys.path.insert(0, str(_ONLINE / "localfut20"))
if os.environ.get("AR20_TEST_STORAGE") == "postgres":
    sys.path.insert(0, str(_ONLINE))
    from antirevival20.data import local_postgres, pg  # noqa: E402

    _LP = local_postgres.LocalPostgres(Path(tempfile.gettempdir()) / "ar20-test-pg")
    _INSTANCE = _LP.start()
    _DB = "ar20_test_" + secrets.token_hex(4)
    _admin = pg.Connection(_INSTANCE.conninfo, autocommit=True)
    _admin.execute(f"CREATE DATABASE {_DB}")
    _admin._finish()
    os.environ["LOCALFUT20_DATABASE_URL"] = (
        f"postgresql://{local_postgres.USER_NAME}:{_LP.password()}@127.0.0.1:{_INSTANCE.port}/{_DB}")
import server as S  # noqa: E402,F401
