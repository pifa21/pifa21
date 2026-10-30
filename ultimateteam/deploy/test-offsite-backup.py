#!/usr/bin/env python3
"""Exercise offsite-backup.sh with a fake curl in temp folders; never contact Azure.

OFFSITE_TEST_SHELL picks the interpreter (default sh); the offsite service runs BusyBox sh, so also run
OFFSITE_TEST_SHELL="busybox sh" where BusyBox is installed.
"""
import base64
import hashlib
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import tempfile
import unittest

SAS = "sv=2022-11-02&sp=c&sig=synthetic-secret-signature"
BASE = "https://pifabackups.blob.core.windows.net/dumps"

TOKEN = "synthetic-identity-token"
IMDS = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F"

FAKE_CURL = r'''#!/usr/bin/env python3
import base64, hashlib, os, sys
args = sys.argv[1:]
url = args[-1]
log = open(os.environ["TEST_LOG"], "a")
if "synthetic-identity-token" in " ".join(args):
    log.write("TOKEN ON THE COMMAND LINE\n")
if url.startswith("http://169.254.169.254/"):
    log.write("TOKEN " + url + " " + " ".join(a for a in args if a.startswith("Metadata")) + "\n")
    if os.environ.get("TEST_IMDS") == "down":
        sys.exit(7)
    if os.environ.get("TEST_IMDS") == "no-role":
        sys.stdout.write('{"error":"invalid_request","error_description":"Identity not found"}')
    else:
        sys.stdout.write('{"access_token":"synthetic-identity-token","expires_in":"86399","token_type":"Bearer"}')
    sys.exit(0)
headers = args[args.index("-D") + 1]
body = args[args.index("--data-binary") + 1][1:]
auth = [open(a[1:]).read().strip() for a in args if a.startswith("@") and a != "@" + body]
log.write("PUT " + url + " " + " ".join(a for a in args if a.startswith(("x-ms-", "If-None-Match")))
          + "".join(" [" + a.replace("synthetic-identity-token", "TOKEN") + "]" for a in auth) + "\n")
status = os.environ.get("TEST_STATUS", "201")
md5 = hashlib.md5(open(body, "rb").read()).digest()
if os.environ.get("TEST_MD5") == "bad":
    md5 = hashlib.md5(b"something else").digest()
with open(headers, "w") as out:
    out.write("HTTP/1.1 %s X\r\n" % status)
    if os.environ.get("TEST_ERROR"):
        out.write("x-ms-error-code: %s\r\n" % os.environ["TEST_ERROR"])
    if status == "201" and os.environ.get("TEST_MD5") != "none":
        out.write("Content-MD5: %s\r\n" % base64.b64encode(md5).decode())
    out.write("\r\n")
sys.stdout.write(status)
'''


class OffsiteBackupTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="pifa21-offsite-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.backups = self.root / "backups with spaces"
        self.backups.mkdir()
        self.script = self.root / "offsite-backup.sh"
        shutil.copyfile(Path(__file__).resolve().parent / "offsite-backup.sh", self.script)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        curl = self.bin / "curl"
        curl.write_text(FAKE_CURL)
        curl.chmod(0o755)
        self.log = self.root / "requests"
        self.env = {**os.environ, "PATH": f"{self.bin}:{os.environ['PATH']}", "TEST_LOG": str(self.log),
                    "BACKUP_OFFSITE_DIR": str(self.backups), "BACKUP_OFFSITE_STATE": str(self.root / "state"),
                    "BACKUP_OFFSITE_URL": f"{BASE}?{SAS}"}

    def dump(self, name, content=b"PGDMP synthetic"):
        (self.backups / name).write_bytes(content)

    def run_once(self, **env):
        shell = shlex.split(os.environ.get("OFFSITE_TEST_SHELL", "sh"))
        result = subprocess.run([*shell, str(self.script), "once"], env={**self.env, **env},
                                capture_output=True, text=True, timeout=30)
        self.assertNotIn("synthetic-secret-signature", result.stdout + result.stderr)
        self.assertNotIn(TOKEN, result.stdout + result.stderr)
        return result

    def requests(self):
        return self.log.read_text().splitlines() if self.log.exists() else []

    def test_unset_url_is_off_and_sends_nothing(self):
        self.dump("daily-20261028T030000Z.dump")
        result = self.run_once(BACKUP_OFFSITE_URL="")
        self.assertEqual(result.returncode, 0)
        self.assertIn("off; set BACKUP_OFFSITE_URL", result.stdout)
        self.assertEqual(self.requests(), [])

    def test_rejects_a_url_that_is_not_an_azure_container(self):
        for url in (f"http://pifabackups.blob.core.windows.net/dumps?{SAS}", "https://example.com/dumps",
                    f"https://example.com/dumps?{SAS}", f"{BASE}/nested?{SAS}", f"{BASE}?"):
            with self.subTest(url=url):
                result = self.run_once(BACKUP_OFFSITE_URL=url)
                self.assertEqual(result.returncode, 2)
                self.assertIn("must be https://<account>.blob.core.windows.net/<container>, optionally ?<SAS token>", result.stdout)
        self.assertEqual(self.requests(), [])

    def test_copies_each_finished_dump_once_and_skips_partial_files(self):
        self.dump("daily-20261028T030000Z.dump")
        self.dump("predeploy-20261028T035627Z.dump", b"PGDMP other")
        self.dump("daily-20261029T030000Z.dump.partial")
        self.dump("notes.txt")
        result = self.run_once()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.requests(), [
            f"PUT {BASE}/daily-20261028T030000Z.dump?{SAS} x-ms-blob-type: BlockBlob x-ms-version: 2021-08-06 If-None-Match: *",
            f"PUT {BASE}/predeploy-20261028T035627Z.dump?{SAS} x-ms-blob-type: BlockBlob x-ms-version: 2021-08-06 If-None-Match: *",
        ])
        self.assertIn("copied daily-20261028T030000Z.dump", result.stdout)
        self.assertEqual(self.run_once().returncode, 0)
        self.assertEqual(len(self.requests()), 2, "a copied dump is not sent again")

    def test_a_blob_already_in_azure_counts_as_copied(self):
        self.dump("daily-20261028T030000Z.dump")
        result = self.run_once(TEST_STATUS="409")
        self.assertEqual(result.returncode, 0)
        self.assertIn("daily-20261028T030000Z.dump is already in Azure", result.stdout)
        self.run_once()
        self.assertEqual(len(self.requests()), 1)

    def test_an_overwrite_refused_to_the_vm_identity_counts_as_copied(self):
        # The identity's add-only role answers an existing blob with 403 UnauthorizedBlobOverwrite, not 409.
        self.dump("daily-20261028T030000Z.dump")
        result = self.run_once(BACKUP_OFFSITE_URL=BASE, TEST_STATUS="403", TEST_ERROR="UnauthorizedBlobOverwrite")
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("daily-20261028T030000Z.dump is already in Azure", result.stdout)
        # Any other 403 (no role yet, an expired token) is still a failure.
        self.dump("daily-20261029T030000Z.dump")
        result = self.run_once(BACKUP_OFFSITE_URL=BASE, TEST_STATUS="403", TEST_ERROR="AuthorizationPermissionMismatch")
        self.assertEqual(result.returncode, 1)
        self.assertIn("FAILED: daily-20261029T030000Z.dump was not copied (HTTP 403)", result.stdout)

    def test_a_failed_upload_is_retried_on_the_next_pass(self):
        self.dump("daily-20261028T030000Z.dump")
        result = self.run_once(TEST_STATUS="403")
        self.assertEqual(result.returncode, 1)
        self.assertIn("FAILED: daily-20261028T030000Z.dump was not copied (HTTP 403)", result.stdout)
        self.assertEqual(self.run_once().returncode, 0)
        self.assertEqual(len(self.requests()), 2)

    def test_an_md5_mismatch_or_missing_md5_is_a_failure(self):
        self.dump("daily-20261028T030000Z.dump")
        for mode in ("bad", "none"):
            with self.subTest(mode=mode):
                result = self.run_once(TEST_MD5=mode)
                self.assertEqual(result.returncode, 1)
                self.assertIn("arrived with a different MD5", result.stdout)
        result = self.run_once()
        self.assertEqual(result.returncode, 0)
        self.assertIn("copied daily-20261028T030000Z.dump", result.stdout)

    def test_forgets_dumps_that_retention_removed(self):
        self.dump("daily-20261028T030000Z.dump")
        self.run_once()
        (self.backups / "daily-20261028T030000Z.dump").unlink()
        self.run_once()
        self.assertEqual((self.root / "state").read_text(), "")

    def test_a_container_url_alone_copies_with_the_vm_identity(self):
        self.dump("daily-20261028T030000Z.dump")
        self.dump("predeploy-20261028T035627Z.dump", b"PGDMP other")
        result = self.run_once(BACKUP_OFFSITE_URL=BASE)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        # One token per pass, from the metadata service, sent from a header file rather than the command line.
        self.assertEqual(self.requests(), [
            f"TOKEN {IMDS} Metadata: true",
            f"PUT {BASE}/daily-20261028T030000Z.dump x-ms-blob-type: BlockBlob x-ms-version: 2021-08-06 If-None-Match: * "
            "[Authorization: Bearer TOKEN]",
            f"PUT {BASE}/predeploy-20261028T035627Z.dump x-ms-blob-type: BlockBlob x-ms-version: 2021-08-06 If-None-Match: * "
            "[Authorization: Bearer TOKEN]",
        ])
        self.assertIn("copied predeploy-20261028T035627Z.dump", result.stdout)
        # Nothing left to copy: no token is fetched.
        self.assertEqual(self.run_once(BACKUP_OFFSITE_URL=BASE).returncode, 0)
        self.assertEqual(len(self.requests()), 3)

    def test_no_identity_token_is_a_failure_retried_on_the_next_pass(self):
        self.dump("daily-20261028T030000Z.dump")
        for mode in ("down", "no-role"):
            with self.subTest(mode=mode):
                result = self.run_once(BACKUP_OFFSITE_URL=BASE, TEST_IMDS=mode)
                self.assertEqual(result.returncode, 1)
                self.assertIn("FAILED: no storage token from the VM's managed identity", result.stdout)
        self.assertFalse(any(line.startswith("PUT") for line in self.requests()))
        result = self.run_once(BACKUP_OFFSITE_URL=BASE)
        self.assertEqual(result.returncode, 0)
        self.assertIn("copied daily-20261028T030000Z.dump", result.stdout)

    def test_md5_comparison_handles_every_base64_character(self):
        # Azure's Content-MD5 is base64; pick content whose digest encodes with '+' and '/' (and always '=').
        n = 0
        while not {"+", "/"} <= set(base64.b64encode(hashlib.md5(b"%d" % n).digest()).decode()):
            n += 1
        self.dump("daily-20261028T030000Z.dump", b"%d" % n)
        result = self.run_once()
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("copied daily-20261028T030000Z.dump", result.stdout)


if __name__ == "__main__":
    unittest.main()
