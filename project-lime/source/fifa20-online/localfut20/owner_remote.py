"""The owner's remote Admin Panel for FIFA 20 (as the FIFA 21 server's OwnerRemoteAdmin.cs, 2026-10-18).

Clubs live on whichever PC hosts them, so the owner manages a player's host from his own PC without hosting. The host's
bridge port (the one its guests already reach) answers two operations:
  owner_admin_hello  this server's random id (new at every start) and its clock;
  owner_admin        one Admin Panel request, signed with the owner's private key (P-256, only on the owner's PC).
The host holds only the public key, so nothing it ships can sign. The signature covers this server's id, the time, a
one-time nonce, the method, the path and the body's SHA-256, so a request cannot be changed, replayed or sent to another
server, and no password crosses the network. Same canonical form and owner key as FIFA 21.
"""
from __future__ import annotations

import base64
import hashlib
import secrets
import threading
import time
from typing import Any

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature, encode_dss_signature

# The owner's public key (SubjectPublicKeyInfo); the FIFA 21 server embeds the same one.
OWNER_PUBLIC_KEY = ("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+wZsVho9QBTlTW3lxh1xf3YzOTu/Y7KdTELv6j3IdEh3cXRgxgd1Wiewwylsi+n4sIx6"
                    "XBi5BfsJQF7R65POcQ==")
WINDOW_SECONDS = 120
MAX_BODY_BYTES = 12 * 1024   # the bridge handshake is at most 16 KB
REMOTE_NAME = "kevin (remote)"


def canonical(server: str, at: int, nonce: str, method: str, path: str, body: bytes) -> bytes:
    """The exact bytes signed (FIFA 21 OwnerRemoteAdmin.Canonical): every field, the body as its SHA-256 hex."""
    return "\n".join(("anti-revival-admin-v1", server, str(int(at)), nonce, method, path,
                      hashlib.sha256(body).hexdigest().upper())).encode("utf-8")


class Verifier:
    """Host side: checks signed requests for this process only (its random server id)."""

    def __init__(self, public_key_spki: str = OWNER_PUBLIC_KEY):
        self.key = serialization.load_der_public_key(base64.b64decode(public_key_spki))
        self.server_id = secrets.token_hex(16)
        self._nonces: dict[str, float] = {}
        self._lock = threading.Lock()

    def hello(self, panel: bool) -> dict[str, Any]:
        return {"ok": True, "server": self.server_id, "time": int(time.time()), "panel": bool(panel)}

    def verify(self, request: dict[str, Any], now: float | None = None) -> tuple[int, str, bytes]:
        """(status, error, body): 0 and the body when the request is the owner's; 421 when it names another server."""
        now = time.time() if now is None else now
        try:
            server, at, nonce = str(request["server"]), int(request["time"]), str(request["nonce"])
            method, path = str(request["method"]).upper(), str(request["path"])
            body = base64.b64decode(str(request.get("body", "")), validate=True)
            signature = base64.b64decode(str(request["signature"]), validate=True)
        except (KeyError, ValueError, TypeError):
            return 400, "malformed signed request", b""
        if server != self.server_id:
            return 421, "this host restarted; sign again", b""
        if abs(now - at) > WINDOW_SECONDS:
            return 401, "signed request time is outside the allowed window", b""
        if not (16 <= len(nonce) <= 64) or method not in ("GET", "POST", "PUT", "DELETE") or not path.startswith("/api/") \
                or path.startswith(("/api/login", "/api/logout")) or len(body) > MAX_BODY_BYTES or len(signature) != 64:
            return 400, "request not allowed", b""
        try:
            der = encode_dss_signature(int.from_bytes(signature[:32], "big"), int.from_bytes(signature[32:], "big"))
            self.key.verify(der, canonical(server, at, nonce, method, path, body), ec.ECDSA(hashes.SHA256()))
        except InvalidSignature:
            return 401, "bad signature", b""
        with self._lock:
            self._nonces = {n: t for n, t in self._nonces.items() if now - t <= 2 * WINDOW_SECONDS}
            if nonce in self._nonces:
                return 401, "replayed request", b""
            self._nonces[nonce] = now
        return 0, "", body


def load_private_key(pem_path: str):
    with open(pem_path, "rb") as handle:
        return serialization.load_pem_private_key(handle.read(), password=None)


def sign(private_key: Any, server: str, method: str, path: str, body: bytes, at: int | None = None) -> dict[str, Any]:
    """Owner side: one signed request for the host whose hello returned `server` (signature r||s, 64 bytes)."""
    at = int(time.time()) if at is None else int(at)
    nonce = secrets.token_hex(16)
    der = private_key.sign(canonical(server, at, nonce, method.upper(), path, body), ec.ECDSA(hashes.SHA256()))
    r, s = decode_dss_signature(der)
    return {"server": server, "time": at, "nonce": nonce, "method": method.upper(), "path": path,
            "body": base64.b64encode(body).decode("ascii"),
            "signature": base64.b64encode(r.to_bytes(32, "big") + s.to_bytes(32, "big")).decode("ascii")}
