"""Where a FIFA 20 host keeps its clubs: the AntiRevival 20 Server's PostgreSQL cluster, or (before the migration, or
after a rollback) the SQLite files. ``<runtime>/postgres/storage.json`` records the choice:

* missing      -> not migrated yet: the next host start migrates (backups first); a failed migration keeps SQLite.
* "postgres"   -> clubs live in PostgreSQL. If the cluster cannot start the host does not start: the SQLite files are
                  stale then, and serving them would show players old clubs.
* "sqlite"     -> rolled back (or migration disabled): SQLite files, no cluster.
"""
from __future__ import annotations

import json
import os
import time
from pathlib import Path
from typing import Any, Callable

from .data import local_postgres, migration

POSTGRES_PORT = 55420          # private loopback port (FIFA 21's host cluster uses 55432)


class Storage:
    def __init__(self, runtime: Path, log: Callable[[str], None] = print):
        self.runtime = Path(runtime)
        self.data_dir = self.runtime / "data"
        self.postgres_root = self.runtime / "postgres"
        self.choice_path = self.postgres_root / "storage.json"
        self.backups = self.runtime / "backups"
        self.log = log
        # AR20_POSTGRES_PORT: a test copy next to a running host needs its own port
        self.cluster = local_postgres.LocalPostgres(self.postgres_root, port=int(os.environ.get("AR20_POSTGRES_PORT") or POSTGRES_PORT))

    # -- choice
    def backend(self) -> str:
        try:
            return str(json.loads(self.choice_path.read_text(encoding="utf-8")).get("backend") or "")
        except (OSError, ValueError):
            return ""

    def _choose(self, backend: str, **extra: Any) -> None:
        self.postgres_root.mkdir(parents=True, exist_ok=True)
        temp = self.choice_path.with_suffix(".tmp")
        temp.write_text(json.dumps({"backend": backend, "at": int(time.time()), **extra}, indent=2), encoding="utf-8")
        temp.replace(self.choice_path)

    def url(self) -> str:
        # AR20_DATABASE_URL: an existing PostgreSQL server (the Linux VPS) instead of this runtime's own cluster.
        if os.environ.get("AR20_DATABASE_URL"):
            return os.environ["AR20_DATABASE_URL"]
        instance = self.cluster.start()
        return instance.url(self.cluster.password())

    # -- lifecycle
    def prepare(self) -> str:
        """The database URL the server must use ('' = SQLite). Migrates on the first start."""
        backend = self.backend()
        if backend == "sqlite":
            return ""
        if backend == "postgres":
            return self.url()               # raises: never fall back to stale SQLite files
        if os.environ.get("AR20_STORAGE") == "sqlite" or not (self.cluster.binaries_installed or os.environ.get("AR20_DATABASE_URL")):
            return ""
        try:
            return self.migrate()
        except Exception as error:          # the host keeps working on SQLite; the next start tries again
            self.log(f"[AR20-STORAGE] migration to PostgreSQL failed, staying on SQLite: {error}")
            return ""

    def migrate(self) -> str:
        if self.backend() == "postgres":
            raise migration.MigrationError("already on PostgreSQL")
        if not any(True for _ in migration._sources(self.data_dir)):
            # shortcut: a brand-new host runs its first session on SQLite (the server creates the files) and moves
            # to PostgreSQL on its next start; the migration needs those files for the rollback layout.
            raise migration.MigrationError("no FIFA 20 data yet; the host moves to PostgreSQL on its next start")
        url = self.url()
        stamp = time.strftime("%Y%m%d-%H%M%S")
        report = migration.migrate(self.data_dir, url, self.backups / f"pre-postgres-{stamp}", self.log)
        rows = sum(t["rows"] for s in report["schemas"].values() for t in s["tables"].values())
        self._choose("postgres", migratedFrom=str(self.data_dir), backup=report["backup"], rows=rows)
        self.log(f"[AR20-STORAGE] clubs moved to PostgreSQL ({len(report['schemas'])} databases, {rows} rows, verified); "
                 f"SQLite backup: {report['backup']}")
        return url

    def rollback(self) -> dict[str, Any]:
        if self.backend() != "postgres":
            raise migration.MigrationError("this host is not on PostgreSQL")
        report = migration.rollback(self.url(), self.data_dir, self.backups, self.log)
        self._choose("sqlite", rolledBackAt=int(time.time()), previousSqlite=report["previousSqlite"])
        # Kept under another name (never dropped), so a later migration starts from the SQLite files in a fresh database.
        kept = f"{local_postgres.DATABASE_NAME}_rolledback_{time.strftime('%Y%m%d%H%M%S')}"
        instance = self.cluster.start()
        admin = local_postgres.pg.Connection(self.cluster.conninfo(instance.port, self.cluster.password(), "postgres"), autocommit=True)
        try:
            local_postgres.pg.close_all_pools()
            admin.execute("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = ? AND pid <> pg_backend_pid()",
                          (local_postgres.DATABASE_NAME,))
            admin.execute(f"ALTER DATABASE {local_postgres.DATABASE_NAME} RENAME TO {kept}")
        finally:
            admin._finish()
        report["previousPostgresDatabase"] = kept
        self.log(f"[AR20-STORAGE] rolled back to SQLite; the PostgreSQL copy is kept as database {kept}")
        return report

    def stop(self) -> bool:
        return self.cluster.stop()

    def status(self) -> dict[str, Any]:
        port = self.cluster.running_port() if self.cluster.initialized else None
        return {"backend": self.backend() or "sqlite (not migrated)", "clusterInitialized": self.cluster.initialized,
                "running": port is not None, "port": port, "dataDirectory": str(self.cluster.data_dir),
                "binaries": str(self.cluster.bin_dir)}

