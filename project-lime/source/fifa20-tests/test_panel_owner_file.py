"""The owner changes the FIFA 20 Admin Panel sign-in from Anti Revival Tools (a file shared with the FIFA 21 panel)."""
import base64
import hashlib
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "fifa20-online"))
from localfut20.admin_panel import OwnerSignIn  # noqa: E402


def owner_file(name, password):
    salt = os.urandom(16)
    digest = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 210_000)
    handle, path = tempfile.mkstemp(suffix=".json")
    with os.fdopen(handle, "w") as f:
        json.dump({"name": name, "salt": base64.b64encode(salt).decode(), "hash": base64.b64encode(digest).decode()}, f)
    return path


class PanelOwnerFileTest(unittest.TestCase):
    def test_new_name_and_password_sign_in_and_old_sessions_end(self):
        path = owner_file("owner2", "a new password 9")
        try:
            owner = OwnerSignIn(path)
            token, error, status = owner.sign_in("owner2", "a new password 9", 1000.0)
            self.assertEqual(status, 200, error)
            self.assertTrue(owner.valid(token, 1001.0))
            self.assertEqual(owner.sign_in("kevin", "a new password 9", 1002.0)[2], 401)
            with open(owner_file("owner3", "another 7")) as src, open(path, "w") as dst:
                dst.write(src.read())
            self.assertFalse(owner.valid(token, 1003.0))   # the password changed: the old session ends
        finally:
            os.remove(path)

    def test_broken_file_keeps_the_built_in_owner(self):
        handle, path = tempfile.mkstemp(suffix=".json")
        os.write(handle, b'{"name": "x y"}')
        os.close(handle)
        try:
            self.assertEqual(OwnerSignIn(path).sign_in("nobody", "x", 1.0)[2], 401)
        finally:
            os.remove(path)


if __name__ == "__main__":
    unittest.main()
