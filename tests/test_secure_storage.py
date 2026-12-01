import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from worker.secure_storage import EncryptedStore, StorageError, account_key


@unittest.skipUnless(os.name == "nt", "Windows DPAPI is required.")
class EncryptedStoreTests(unittest.TestCase):
    def test_round_trip_never_writes_plaintext(self):
        secret = "sample-session-token-not-a-real-credential"
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "session.dpapi"
            store = EncryptedStore(path)
            store.save({"token": secret})
            self.assertEqual(store.load(), {"token": secret})
            self.assertEqual(list(path.parent.iterdir()), [path])
            self.assertNotIn(secret.encode(), path.read_bytes())
            store.clear()
            self.assertIsNone(store.load())

    def test_corruption_is_an_error_not_an_empty_session(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "session.dpapi"
            store = EncryptedStore(path)
            store.save({"token": "test-token"})
            encoded = bytearray(path.read_bytes())
            encoded[-1] ^= 0xFF
            path.write_bytes(encoded)
            with self.assertRaises(StorageError):
                store.load()

    def test_failed_replace_preserves_previous_state_and_cleans_temp_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "session.dpapi"
            store = EncryptedStore(path)
            store.save({"token": "previous"})
            with patch("worker.secure_storage.os.replace", side_effect=OSError("test")):
                with self.assertRaises(OSError):
                    store.save({"token": "next"})
            self.assertEqual(store.load(), {"token": "previous"})
            self.assertEqual(list(path.parent.iterdir()), [path])

    def test_plaintext_file_is_not_accepted(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "session.dpapi"
            path.write_bytes(b'{"token":"not-encrypted"}')
            with self.assertRaises(StorageError):
                EncryptedStore(path).load()


class AccountKeyTests(unittest.TestCase):
    def test_equivalent_account_names_share_only_the_hashed_directory(self):
        self.assertEqual(
            account_key(" Person@Example.com "), account_key("person@example.com")
        )
        self.assertNotIn("person", account_key("person@example.com"))
        with self.assertRaises(ValueError):
            account_key(" ")
