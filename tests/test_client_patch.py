from http.cookiejar import Cookie
import inspect
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from pyicloud import PyiCloudService
from pyicloud.session import PyiCloudSession

from worker import client_patch
from worker.secure_storage import EncryptedStore, StorageError


@unittest.skipUnless(os.name == "nt", "Windows DPAPI is required.")
class ClientPatchTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        client_patch.install()

    def test_patch_covers_explicit_base_save_and_cookie_round_trip(self):
        with tempfile.TemporaryDirectory() as directory:
            client = PyiCloudService(
                "test@example.invalid", "not-a-real-password",
                cookie_directory=directory, authenticate=False,
                refresh_interval=None, with_family=False,
            )
            try:
                client.session.data["session_token"] = "sample-token"
                client.session.data["encryptedCode"] = "transient-code"
                cookie = Cookie(
                    version=0, name="same-name", value="sample-cookie",
                    port=None, port_specified=False, domain=".icloud.com",
                    domain_specified=True, domain_initial_dot=True,
                    path="/", path_specified=True, secure=True,
                    expires=None, discard=True, comment=None, comment_url=None,
                    rest={"HttpOnly": None}, rfc2109=False,
                )
                client.session.cookies.set_cookie(cookie)
                other_cookie = Cookie(**{
                    **{key: value for key, value in vars(cookie).items() if key != "_rest"},
                    "domain": ".apple.com", "value": "different-host-cookie",
                    "rest": {"HttpOnly": None},
                })
                client.session.cookies.set_cookie(other_cookie)
                # This is the exact dispatch used by CloudKit's mutation path.
                PyiCloudSession._save_session_data(client.session)
                path = Path(directory) / "session.dpapi"
                self.assertEqual(list(Path(directory).iterdir()), [path])
                for marker in (b"sample-token", b"sample-cookie", b"transient-code"):
                    self.assertNotIn(marker, path.read_bytes())
                state = EncryptedStore(path).load()
                self.assertNotIn("encryptedCode", state["data"])
                with self.assertRaises(StorageError):
                    client.session.cookies.save(filename=str(Path(directory) / "unsafe"))

                second = PyiCloudService(
                    "test@example.invalid", "not-a-real-password",
                    cookie_directory=directory, authenticate=False,
                    refresh_interval=None, with_family=False,
                )
                try:
                    self.assertEqual(second.session.data["session_token"], "sample-token")
                    cookies = list(second.session.cookies)
                    self.assertEqual(len(cookies), 2)
                    self.assertEqual({item.domain for item in cookies}, {".icloud.com", ".apple.com"})
                    self.assertTrue(all(item.secure and item.has_nonstandard_attr("HttpOnly") for item in cookies))
                    second.session.clear_persistence(remove_files=True)
                    self.assertFalse(path.exists())
                    self.assertEqual(second.session.data, {})
                    self.assertEqual(len(second.session.cookies), 0)
                finally:
                    second.session.close()
            finally:
                client.session.close()

    def test_unreviewed_version_is_rejected_even_if_patch_is_installed(self):
        with patch("worker.client_patch.version", return_value="2099.1.0"):
            with self.assertRaises(StorageError):
                client_patch.install()

    def test_partial_or_foreign_patch_is_rejected_without_overwriting_it(self):
        original_save = PyiCloudSession._save_session_data
        with patch.object(PyiCloudSession, "_load_session_data", inspect.getsource):
            with self.assertRaises(StorageError):
                client_patch.install()
            self.assertIs(PyiCloudSession._save_session_data, original_save)

    def test_constructor_and_save_have_no_network_or_plaintext_writes(self):
        root = Path(__file__).resolve().parents[1]
        script = """
import os
from pathlib import Path
import sys
import tempfile
from worker.client_patch import install
from pyicloud import PyiCloudService
from pyicloud.session import PyiCloudSession

install()
with tempfile.TemporaryDirectory() as directory:
    allowed = Path(directory).resolve()
    def audit(event, args):
        if event in ("socket.connect", "socket.getaddrinfo"):
            raise AssertionError("Unexpected network access")
        if event == "open":
            name, mode, flags = args
            writing = (isinstance(mode, str) and any(c in mode for c in "wax+")) or (
                isinstance(flags, int) and flags & 3
            )
            if writing and isinstance(name, (str, bytes)):
                path = Path(os.fsdecode(name)).resolve()
                if path.parent != allowed or not path.name.endswith(".dpapi.tmp"):
                    raise AssertionError("Unexpected persistence path")
    sys.addaudithook(audit)
    client = PyiCloudService(
        "test@example.invalid", "not-real", cookie_directory=directory,
        authenticate=False, refresh_interval=None, with_family=False,
    )
    client.session.data["session_token"] = "sample-token"
    PyiCloudSession._save_session_data(client.session)
    client.session.close()
"""
        result = subprocess.run(
            [sys.executable, "-B", "-c", script],
            cwd=root, capture_output=True, text=True, check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
