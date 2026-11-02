"""The owner's signed remote Admin Panel requests (owner_remote.py) with a throwaway key: only an exact, fresh, once-used
request for this server is accepted. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import base64
import sys
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "localfut20"))
import owner_remote as R  # noqa: E402
from cryptography.hazmat.primitives import serialization  # noqa: E402
from cryptography.hazmat.primitives.asymmetric import ec  # noqa: E402


def keypair():
    private = ec.generate_private_key(ec.SECP256R1())
    spki = private.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
    return private, base64.b64encode(spki).decode()


class Signed(unittest.TestCase):
    def setUp(self):
        self.key, spki = keypair()
        self.host = R.Verifier(spki)

    def test_owner_request_runs_once(self):
        req = R.sign(self.key, self.host.server_id, "POST", "/api/users/7/coins", b'{"delta":5}')
        self.assertEqual((0, "", b'{"delta":5}'), self.host.verify(req))
        self.assertEqual(401, self.host.verify(req)[0])   # replay

    def test_changed_wrong_server_stale_or_foreign_requests_are_refused(self):
        req = R.sign(self.key, self.host.server_id, "POST", "/api/users/7/coins", b'{"delta":5}')
        tampered = dict(req, body=base64.b64encode(b'{"delta":5000000}').decode())
        self.assertEqual(401, self.host.verify(tampered)[0])
        self.assertEqual(421, self.host.verify(R.sign(self.key, "another-server", "GET", "/api/users", b""))[0])
        old = R.sign(self.key, self.host.server_id, "GET", "/api/users", b"", at=int(time.time()) - 600)
        self.assertEqual(401, self.host.verify(old)[0])
        stranger, _ = keypair()
        self.assertEqual(401, self.host.verify(R.sign(stranger, self.host.server_id, "GET", "/api/users", b""))[0])
        self.assertEqual(400, self.host.verify(R.sign(self.key, self.host.server_id, "POST", "/api/login", b"{}"))[0])

    def test_shipped_key_is_the_fifa21_owner_key(self):
        source = (Path(__file__).resolve().parents[1] / "fifa21-server-src" / "src" / "AntiRevival21.UltimateTeam.Server"
                  / "Panel" / "OwnerRemoteAdmin.cs").read_text(encoding="utf-8")
        self.assertIn(R.OWNER_PUBLIC_KEY[:60], source.replace('"\n        + "', "").replace("\n", ""))


if __name__ == "__main__":
    unittest.main()
