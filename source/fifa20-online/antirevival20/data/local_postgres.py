"""The AntiRevival 20 Server's private PostgreSQL cluster (port of FIFA 21 Core/Data/LocalPostgres.cs).

Run from the portable binaries shipped in fifa21-online/postgres. Listens on 127.0.0.1 only, SCRAM password auth, random
password kept next to the data. A cluster left running by a killed process is reused rather than started twice.
"""
from __future__ import annotations

import os
import secrets
import socket
import subprocess
import time
import uuid
from dataclasses import dataclass
from pathlib import Path

from . import pg

DATABASE_NAME = "antirevival20"
USER_NAME = "antirevival20"
TOOL_TIMEOUT = 120


class SetupError(RuntimeError):
    pass


@dataclass
class Instance:
    conninfo: str
    port: int
    started_here: bool

    def url(self, password: str) -> str:
        return f"postgresql://{USER_NAME}:{password}@127.0.0.1:{self.port}/{DATABASE_NAME}"


class LocalPostgres:
    def __init__(self, root: Path, port: int = 0, bin_dir: Path | None = None):
        """root = <runtime>/postgres: data/, password, logs in root/logs."""
        self.root = Path(root)
        try:
            self.bin_dir = Path(bin_dir) if bin_dir else pg.bin_directory()
        except pg.OperationalError:   # no bundled PostgreSQL (the Linux VPS uses AR20_DATABASE_URL): binaries_installed is False
            self.bin_dir = Path(root) / "no-bundled-postgres"
        self.data_dir = self.root / "data"
        self.password_path = self.root / "password"
        self.log_path = self.root / "logs" / "postgres.log"
        self.port = int(port or 0)

    # -- state
    @property
    def binaries_installed(self) -> bool:
        return all((self.bin_dir / f"{n}.exe").exists() for n in ("pg_ctl", "initdb", "postgres"))

    @property
    def initialized(self) -> bool:
        return (self.data_dir / "PG_VERSION").exists()

    def password(self) -> str:
        return self.password_path.read_text(encoding="utf-8").strip()

    def running_port(self) -> int | None:
        pid_file = self.data_dir / "postmaster.pid"
        if not self.initialized or not pid_file.exists():
            return None
        if self._tool("pg_ctl", "status", "-D", str(self.data_dir))[0] != 0:
            return None
        try:
            lines = pid_file.read_text(encoding="utf-8", errors="replace").splitlines()
            return int(lines[3].strip())          # line 4 = port
        except (OSError, IndexError, ValueError):
            return None

    # -- lifecycle
    def start(self) -> Instance:
        if not self.binaries_installed:
            raise SetupError(f"PostgreSQL binaries were not found in {self.bin_dir}")
        with self._lock():
            if not self.initialized:
                self._initialize()
            password = self.password()
            existing = self.running_port()
            if existing is not None:
                if self.port and existing != self.port:
                    raise SetupError(f"The cluster runs on port {existing}, but the configured port is {self.port}; stop it first.")
                return self._ready(existing, password, started_here=False)
            failure = ""
            for _ in range(1 if self.port else 3):     # a free port can be taken between choosing and binding it
                port = self.port or _free_loopback_port()
                self.log_path.parent.mkdir(parents=True, exist_ok=True)
                code, output = self._tool("pg_ctl", "start", "-D", str(self.data_dir), "-l", str(self.log_path),
                                          "-w", "-t", "60", "-s", "-o", f"-p {port}", detach=True)
                if code == 0:
                    return self._ready(port, password, started_here=True)
                raced = self.running_port()
                if raced is not None:
                    return self._ready(raced, password, started_here=False)
                failure = f"pg_ctl start exited with {code}: {output.strip()} (see {self.log_path})"
            raise SetupError(failure)

    def stop(self) -> bool:
        if not self.binaries_installed or self.running_port() is None:
            return False
        code, output = self._tool("pg_ctl", "stop", "-D", str(self.data_dir), "-m", "fast", "-w", "-t", "60", "-s")
        if code != 0 and self.running_port() is not None:
            raise SetupError(f"pg_ctl stop exited with {code}: {output.strip()}")
        return True

    def conninfo(self, port: int, password: str, database: str = DATABASE_NAME) -> str:
        return f"host=127.0.0.1 port={port} dbname={database} user={USER_NAME} password={password} connect_timeout=15"

    def _ready(self, port: int, password: str, started_here: bool) -> Instance:
        admin = pg.Connection(self.conninfo(port, password, "postgres"), autocommit=True)
        try:
            if not admin.execute("SELECT 1 FROM pg_database WHERE datname = ?", (DATABASE_NAME,)).fetchone():
                admin.execute(f"CREATE DATABASE {DATABASE_NAME} OWNER {USER_NAME} ENCODING 'UTF8' TEMPLATE template0")
        finally:
            admin._finish()
        return Instance(self.conninfo(port, password), port, started_here)

    def _initialize(self) -> None:
        staging = Path(str(self.data_dir) + ".initializing")
        if staging.exists():
            _remove_tree(staging)                  # our own half-made cluster from an interrupted initdb
        if self.data_dir.exists() and any(self.data_dir.iterdir()):
            raise SetupError(f"{self.data_dir} exists but is not a PostgreSQL cluster; refusing to overwrite it.")
        self.root.mkdir(parents=True, exist_ok=True)
        password = secrets.token_hex(24)
        pwfile = self.root / f"initdb-{uuid.uuid4().hex}.tmp"
        try:
            pwfile.write_text(password, encoding="utf-8")
            code, output = self._tool("initdb", "-D", str(staging), "-U", USER_NAME, "--pwfile", str(pwfile),
                                      "--auth", "scram-sha-256", "-E", "UTF8", "--locale", "C", "--no-instructions")
            if code != 0:
                raise SetupError(f"initdb exited with {code}: {output.strip()}")
        finally:
            pwfile.unlink(missing_ok=True)
        with open(staging / "postgresql.conf", "a", encoding="utf-8") as conf:
            conf.write("\n# AntiRevival 20 Server: private loopback-only cluster.\n"
                       "listen_addresses = '127.0.0.1'\n"
                       "password_encryption = 'scram-sha-256'\n"
                       # each loaded club keeps one connection, as it kept its SQLite file open
                       "max_connections = 300\n")
        self.password_path.write_text(password, encoding="utf-8")
        if self.data_dir.exists():
            self.data_dir.rmdir()
        staging.rename(self.data_dir)

    def _lock(self):
        return _FileLock(self.root / "cluster.lock")

    def _tool(self, name: str, *args: str, detach: bool = False) -> tuple[int, str]:
        env = dict(os.environ, LC_ALL="C")
        env.pop("PGDATA", None)
        env.pop("PGPORT", None)
        exe = str(self.bin_dir / f"{name}.exe")
        flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
        if detach:
            # The postmaster outlives us: it must not inherit our pipes, or callers reading our output never see EOF.
            out = self.root / "logs" / "pg_ctl.log"
            out.parent.mkdir(parents=True, exist_ok=True)
            with open(out, "ab") as sink:
                proc = subprocess.run([exe, *args], stdin=subprocess.DEVNULL, stdout=sink, stderr=sink, env=env,
                                      cwd=str(self.bin_dir), close_fds=True, timeout=TOOL_TIMEOUT,
                                      creationflags=flags | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0))
            tail = out.read_text(encoding="utf-8", errors="replace")[-2000:]
            return proc.returncode, tail
        proc = subprocess.run([exe, *args], stdin=subprocess.DEVNULL, capture_output=True, env=env,
                              cwd=str(self.bin_dir), timeout=TOOL_TIMEOUT, creationflags=flags)
        return proc.returncode, (proc.stdout + proc.stderr).decode("utf-8", "replace")


class _FileLock:
    """Serializes initdb/start across processes sharing one runtime (exclusive create, stale after 5 minutes)."""

    def __init__(self, path: Path):
        self.path = path

    def __enter__(self):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        deadline = time.time() + TOOL_TIMEOUT
        while True:
            try:
                self.fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
                return self
            except FileExistsError:
                try:
                    if time.time() - self.path.stat().st_mtime > 300:
                        self.path.unlink(missing_ok=True)
                        continue
                except OSError:
                    pass
                if time.time() > deadline:
                    raise SetupError(f"timed out waiting for {self.path}")
                time.sleep(0.2)

    def __exit__(self, *exc):
        os.close(self.fd)
        self.path.unlink(missing_ok=True)


def _free_loopback_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def _remove_tree(path: Path) -> None:
    import shutil
    shutil.rmtree(path)
