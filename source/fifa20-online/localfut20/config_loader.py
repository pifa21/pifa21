from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any

LOCAL_ROOT = Path(__file__).resolve().parent
PROJECT_ROOT = LOCAL_ROOT.parent

DEFAULT_STARTERS = [24630, 210665, 200677, 198176, 172316, 205257, 184703, 184271, 234913, 235410, 223816]
DEFAULT_RESERVES: list[int] = []

DEFAULT_CONFIG: dict[str, Any] = {
    "fifa_exe": "",
    "gameReadyDelaySeconds": 5,
    "display_name": "AntiRevival Player",
    "test_account_id": "local-test-account-001",
    "date_of_birth": "2001-08-20",
    "minimum_age": 18,
    "nucleus_id": 1000000001,
    "persona_id": 1000000002,
    "club_id": 1,
    "club_name": "AntiRevival FC",
    "club_abbr": "ARV",
    "squad_id": 1,
    "squad_name": "AntiRevival XI",
    "credits": 70000000,
    "fut_game": "fifa20",
    "game_sku": "FFA20PCC",
    "fut_sku": "FUT20PCC",
    "bind_host": "127.0.0.1",
    "local_host": "127.0.0.1",
    "server_mode": "local",
    "public_host": "127.0.0.1",
    "public_ip": "127.0.0.1",
    "public_domain": "",
    "control_bind_host": "127.0.0.1",
    "redirector_bind_host": "0.0.0.0",
    "redirector_host": "spring18.gosredirector.ea.com",
    "redirector_port": 42230,
    "tls_redirector_port": 42230,
    "redirect_port": 42231,
    "redirect_debug_port": 42231,
    "blaze_port": 44321,
    "bridge_port": 44322,
    "qos_port": 17502,
    "easw_port": 42232,
    "fut_port": 8080,
    # Hosts-pinned accounts.ea.com and utas.* requests always use HTTPS.
    # Keep this explicit so launch-time checks cannot silently omit port 443.
    "fut_tls_port": 443,
    "legacy_fut_port": 8081,
    "lsx_port": 3216,
    "control_port": 47220,
    "session_lifetime_seconds": 900,
    "database_url": "",
    "allow_registration": False,
    "http_max_request_bytes": 2097152,
    "blaze_max_payload_bytes": 1048576,
    "socket_timeout_seconds": 120,
    "bridge_session_lifetime_seconds": 7200,
    "game_manager_capture_hold_seconds": 12,
    # Controlled live-development gate. The only emitted GameManager field is
    # the evidence-mapped scenario identifier response; later notifications
    # remain blocked until a FIFA 20 wire capture exists.
    "game_manager_cmd16_probe": False,
    # Controlled post-pair protocol probe. When enabled, two live matched
    # players receive one GameManager NotifyGameSetup frame each. The Windows
    # bridge/client is not involved and remains byte-for-byte unchanged.
    "game_manager_postpair_gamesetup_probe": False,
    # Narrow live probe for the next captured boundary. If FIFA supplied no
    # external DirtySDK endpoint, reuse only the authenticated bridge's
    # observed public IPv4 together with the client-declared gameplay port.
    # Disabled by default because NAT may remap the UDP port.
    "game_manager_postpair_exip_bridge_probe": False,
    # Controlled server-side port of the user-supplied FIFA 21 Rivals flow:
    # peer UserSessions projection -> matchmaking success -> recipient-specific
    # c4/k20 GameSetup -> observed mesh/session/pregame lifecycle.
    "game_manager_f21_reference_flow_probe": False,
    # FIFA 20 peer-hosted lifecycle. Completes FinalizeGameCreation with
    # PlatformHostInitialized, validates both scenario sessions, activates the
    # roster at full directed mesh, and only then commits PRE_GAME.
    "game_manager_f20_lifecycle_enabled": False,
    # Advance PRE_GAME -> IN_GAME after both matched peers report the live
    # ConnectionTelemetry heartbeat.
    "game_manager_f20_auto_ingame_on_telemetry": False,
    # Bound how long the host c4/k3 GSTA=130 reply may wait for the
    # reverse directed mesh edge. Zero preserves legacy timing.
    "game_manager_pregame_mesh_gate_seconds": 0,
    # Retained only for reproducing the disproved K30-only experiment.
    "game_manager_f20_join_completed_probe": False,
    # FIFA 20 online gameplay relay.  The relay is payload-transparent: it only
    # provides public UDP endpoints for the two matched clients and never
    # invents mesh/game-state success. Disabled by default for local builds.
    "gameplay_relay_enabled": False,
    "gameplay_relay_bind_host": "0.0.0.0",
    "gameplay_relay_public_ip": "",
    "gameplay_relay_port_start": 31000,
    "gameplay_relay_port_end": 31199,
    "gameplay_relay_idle_timeout_seconds": 180,
    "gameplay_relay_maximum_lifetime_seconds": 10800,
    "gameplay_relay_enforce_source_ip": True,
    "matchmaking_reconnect_grace_seconds": 30,
    # Controlled evidence mode: save exact server-to-client Fire2 frames and
    # metadata beside RX captures. Disabled for ordinary local play and
    # enabled by the VPS capture configuration.
    "capture_fire2_tx": False,
    "game_manager_match_trace_enabled": False,
    "game_manager_experiment_id": "BASELINE",
    "auth_rate_limit": 10,
    "auth_rate_window_seconds": 60,
    "metrics_log_interval_seconds": 60,
    "default_region": "global",
    "default_skill_rating": 1000,
    "matchmaking_rating_windows": [100, 250, 10000],
    "matchmaking_widen_seconds": [10, 20],
    "runtime_root": "",
    "database_path": "",
    "players_path": "localfut20/players.json",
    "certificate_path": "runtime-source/certs/spring18-cert.pem",
    "certificate_key_path": "runtime-source/certs/spring18-key.pem",
    "bridge_certificate_path": "runtime-source/certs/bridge-server-cert.pem",
    "bridge_certificate_key_path": "runtime-source/certs/bridge-server-key.pem",
    "logging_level": "INFO",
    "pack_size": 12,
    "pack_cost": 7500,
    "special_pack_chance": 0.10,
    "rare_flag": 1,
    "debug_unknown_http": True,
    "starter_xi_only": True,
    "prefetch_pack_player_images": False,
    "prefer_catalog_player_images": True,
    "starter_players": DEFAULT_STARTERS,
    "reserve_players": DEFAULT_RESERVES,
}


def default_runtime_root() -> Path:
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        return Path(local_app_data) / "FIFA20LocalFUT"
    return Path.home() / "AppData" / "Local" / "FIFA20LocalFUT"


def resolve_path(value: str | os.PathLike[str] | None, base: Path | None = None) -> Path | None:
    if value is None or str(value).strip() == "":
        return None
    path = Path(value)
    if not path.is_absolute():
        path = (base or PROJECT_ROOT) / path
    return path


def _read_json(path: Path) -> dict[str, Any] | None:
    try:
        raw = json.loads(path.read_text(encoding="utf-8-sig"))
    except Exception:
        return None
    return raw if isinstance(raw, dict) else None


def _flatten(raw: dict[str, Any]) -> dict[str, Any]:
    flat: dict[str, Any] = {}
    for key, value in raw.items():
        if not isinstance(value, dict):
            flat[key] = value
    for section in (
        "game", "launcher", "identity", "services", "paths", "certificates",
        "logging", "online", "database", "matchmaking", "security",
    ):
        value = raw.get(section)
        if isinstance(value, dict):
            flat.update(value)
    return flat


def _int_list(value: Any, fallback: list[int]) -> list[int]:
    if not isinstance(value, list):
        return list(fallback)
    out: list[int] = []
    for item in value:
        try:
            out.append(int(item))
        except Exception:
            continue
    # An explicit empty list is meaningful: it requests an empty FUT club.
    # Only a missing/non-list setting should fall back to the demo roster.
    return out


def _coerce_ints(cfg: dict[str, Any]) -> None:
    for key in (
        "gameReadyDelaySeconds", "minimum_age", "nucleus_id", "persona_id",
        "club_id", "squad_id", "credits", "redirector_port",
        "tls_redirector_port", "redirect_debug_port", "redirect_port",
        "blaze_port", "bridge_port", "qos_port", "easw_port", "fut_port",
        "legacy_fut_port", "fut_tls_port", "lsx_port", "control_port", "session_lifetime_seconds", "pack_size", "pack_cost",
        "rare_flag", "http_max_request_bytes", "blaze_max_payload_bytes",
        "socket_timeout_seconds", "bridge_session_lifetime_seconds",
        "game_manager_capture_hold_seconds", "matchmaking_reconnect_grace_seconds",
        "gameplay_relay_port_start", "gameplay_relay_port_end",
        "gameplay_relay_idle_timeout_seconds", "gameplay_relay_maximum_lifetime_seconds",
        "auth_rate_limit", "auth_rate_window_seconds",
        "metrics_log_interval_seconds", "default_skill_rating",
    ):
        try:
            cfg[key] = int(cfg[key])
        except Exception:
            cfg[key] = int(DEFAULT_CONFIG[key])


def _candidate_paths(project_root: Path) -> list[Path]:
    candidates: list[Path] = []
    env_config = os.environ.get("LOCALFUT20_CONFIG")
    if env_config:
        candidates.append(Path(env_config))
    candidates.extend([
        project_root / "launcher-settings.json",
        PROJECT_ROOT / "launcher-settings.json",
        LOCAL_ROOT / "config.json",
    ])
    seen: set[Path] = set()
    out: list[Path] = []
    for path in candidates:
        key = path.resolve() if path.exists() else path.absolute()
        if key not in seen:
            seen.add(key)
            out.append(path)
    return out


def load_config(project_root: str | os.PathLike[str] | None = None) -> dict[str, Any]:
    base = Path(project_root).resolve() if project_root else PROJECT_ROOT
    cfg = dict(DEFAULT_CONFIG)
    config_path: Path | None = None
    for path in _candidate_paths(base):
        if not path.exists():
            continue
        raw = _read_json(path)
        if raw is None:
            continue
        cfg.update(_flatten(raw))
        config_path = path
        break

    if "gamePath" in cfg and not cfg.get("fifa_exe"):
        cfg["fifa_exe"] = cfg["gamePath"]
    if "game_path" in cfg and not cfg.get("fifa_exe"):
        cfg["fifa_exe"] = cfg["game_path"]

    if "redirector_port" in cfg:
        cfg["tls_redirector_port"] = cfg["redirector_port"]
    if "redirect_port" in cfg and "redirect_debug_port" not in cfg:
        cfg["redirect_debug_port"] = cfg["redirect_port"]

    # Deployment values may contain credentials or host-specific routing and
    # therefore belong in the environment rather than a client-distributed
    # settings file.
    env_overrides = {
        "LOCALFUT20_DATABASE_URL": "database_url",
        "LOCALFUT20_PUBLIC_HOST": "public_host",
        "LOCALFUT20_PUBLIC_IP": "public_ip",
        "LOCALFUT20_PUBLIC_DOMAIN": "public_domain",
        "LOCALFUT20_BIND_HOST": "bind_host",
        "LOCALFUT20_SERVER_MODE": "server_mode",
        "LOCALFUT20_RUNTIME_ROOT": "runtime_root",
    }
    for env_name, key in env_overrides.items():
        if os.environ.get(env_name):
            cfg[key] = os.environ[env_name]

    _coerce_ints(cfg)
    cfg["redirector_port"] = int(cfg["tls_redirector_port"])
    cfg["redirect_port"] = int(cfg["redirect_debug_port"])

    cfg["starter_players"] = _int_list(cfg.get("starter_players"), DEFAULT_STARTERS)
    cfg["reserve_players"] = _int_list(cfg.get("reserve_players"), DEFAULT_RESERVES)

    runtime_root = resolve_path(str(cfg.get("runtime_root", "")), base) or default_runtime_root()
    cfg["runtime_root"] = str(runtime_root)
    cfg["database_path"] = str(
        resolve_path(str(cfg.get("database_path", "")), base)
        or (runtime_root / "data" / "localfut20.sqlite3")
    )
    cfg["players_path"] = str(resolve_path(str(cfg.get("players_path", "")), base) or (LOCAL_ROOT / "players.json"))
    cfg["certificate_path"] = str(resolve_path(str(cfg.get("certificate_path", "")), base) or (base / "runtime-source" / "certs" / "spring18-cert.pem"))
    cfg["certificate_key_path"] = str(resolve_path(str(cfg.get("certificate_key_path", "")), base) or (base / "runtime-source" / "certs" / "spring18-key.pem"))
    cfg["bridge_certificate_path"] = str(resolve_path(
        str(cfg.get("bridge_certificate_path", "")), base
    ) or (base / "runtime-source" / "certs" / "bridge-server-cert.pem"))
    cfg["bridge_certificate_key_path"] = str(resolve_path(
        str(cfg.get("bridge_certificate_key_path", "")), base
    ) or (base / "runtime-source" / "certs" / "bridge-server-key.pem"))
    cfg["_config_path"] = str(config_path) if config_path else ""
    cfg["_project_root"] = str(base)
    return cfg
