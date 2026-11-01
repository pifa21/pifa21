"""AntiRevival 20 Server PostgreSQL layer against a real scratch cluster (shipped binaries)."""
import os
import sys
import tempfile
import threading
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "fifa20-online"))

from antirevival20.data import pg, local_postgres  # noqa: E402

CLUSTER = Path(os.environ.get("AR20_TEST_PG", Path(tempfile.gettempdir()) / "ar20-test-pg"))


def setUpModule():
    global LP, INSTANCE
    LP = local_postgres.LocalPostgres(CLUSTER)
    INSTANCE = LP.start()


def tearDownModule():
    pg.close_all_pools()
    if INSTANCE.started_here and os.environ.get("AR20_TEST_PG_KEEP") != "1" and os.environ.get("AR20_TEST_STORAGE") != "postgres":
        LP.stop()


class DriverTests(unittest.TestCase):
    def connect(self, schema="drv_test"):
        return pg.Connection(INSTANCE.conninfo, schema=schema)

    def test_sqlite_style_roundtrip(self):
        c = self.connect()
        c.executescript("""
            DROP TABLE IF EXISTS kv; DROP TABLE IF EXISTS packs;
            CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE packs (id INTEGER PRIMARY KEY AUTOINCREMENT, pack_id INTEGER NOT NULL, untradeable INTEGER, w REAL, b BLOB);
            PRAGMA journal_mode=WAL;
        """)
        c.execute("INSERT INTO kv(key, value) VALUES(?, ?)", ("a", '{"x": "it\'s ?"}'))
        c.execute("INSERT OR IGNORE INTO kv(key, value) VALUES(?, ?)", ("a", "dup"))
        c.commit()
        row = c.execute("SELECT value FROM kv WHERE key=?", ("a",)).fetchone()
        self.assertEqual(row["value"], '{"x": "it\'s ?"}')
        self.assertEqual(row[0], row["VALUE"])
        cur = c.execute("INSERT INTO packs(pack_id, untradeable, w, b) VALUES(?, ?, ?, ?) RETURNING id",
                        (1001, True, 1.5, b"\x00\xff"))
        new_id = cur.fetchone()[0]
        self.assertIsInstance(new_id, int)
        c.rollback()
        self.assertIsNone(c.execute("SELECT id FROM packs WHERE id=?", (new_id,)).fetchone())
        c.execute("INSERT INTO packs(pack_id, untradeable, w, b) VALUES(?, ?, ?, ?)", (2 ** 40, False, 2.25, b"\x01"))
        c.commit()
        r = c.execute("SELECT pack_id, untradeable, w, b FROM packs").fetchall()[0]
        self.assertEqual(tuple(r), (2 ** 40, 0, 2.25, b"\x01"))
        self.assertEqual(c.execute("UPDATE packs SET untradeable=1").rowcount, 1)
        c.commit()
        with self.assertRaises(pg.IntegrityError):
            c.execute("INSERT INTO kv(key, value) VALUES(?, ?)", ("a", "x"))
        c.rollback()
        c.execute("BEGIN IMMEDIATE")
        c.execute("DELETE FROM kv")
        c.execute("ROLLBACK")
        self.assertEqual(c.execute("SELECT COUNT(*) FROM kv").fetchone()[0], 1)
        c._finish()

    def test_psycopg_style_and_pool(self):
        url = INSTANCE.url(LP.password()) + "?schema=drv_pool"
        with pg.connect(url) as c:
            c.execute("CREATE TABLE IF NOT EXISTS t (id BIGINT PRIMARY KEY, tags TEXT)")
        c.close()
        c = pg.connect(url, autocommit=False)
        with c.transaction():
            with c.cursor() as cur:
                cur.execute("DELETE FROM t")
                cur.execute("INSERT INTO t VALUES (%s, %s), (%s, %s)", (1, "x", 2, "y"))
                cur.execute("SELECT id FROM t WHERE id = ANY(%s) ORDER BY id", ([1, 2, 3],))
                self.assertEqual([r[0] for r in cur.fetchall()], [1, 2])
                cur.execute("SELECT '100%%'")
                self.assertEqual(cur.fetchone()[0], "100%")
        c.close()
        again = pg.connect(url)
        self.assertIs(again, c)          # reused from the pool
        again.close()

    def test_threads_with_separate_connections(self):
        errors = []

        def work(n):
            try:
                c = self.connect(f"drv_t{n}")
                c.executescript("CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT)")
                for i in range(20):
                    c.execute("INSERT INTO kv VALUES(?, ?) ON CONFLICT (key) DO UPDATE SET value=excluded.value", (str(i), str(n)))
                c.commit()
                assert c.execute("SELECT COUNT(*) FROM kv").fetchone()[0] == 20
                c._finish()
            except Exception as error:   # noqa: BLE001
                errors.append(error)

        threads = [threading.Thread(target=work, args=(n,)) for n in range(6)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertEqual(errors, [])

    def test_restart_reuses_running_cluster(self):
        again = local_postgres.LocalPostgres(CLUSTER).start()
        self.assertFalse(again.started_here)
        self.assertEqual(again.port, INSTANCE.port)


if __name__ == "__main__":
    unittest.main()
