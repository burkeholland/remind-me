import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import unittest

from worker.preflight import inspect_storage


SESSION_SOURCE = """
class PyiCloudSession:
    def _save_session_data(self):
        with open(self.session_path, "w") as stream:
            dump(self._data, stream)
"""


class StorageInspectionTests(unittest.TestCase):
    def test_detects_base_class_save_bypass(self):
        report = inspect_storage(
            SESSION_SOURCE,
            "PyiCloudSession._save_session_data(self._session)",
        )
        self.assertTrue(report["default_plaintext_session_write"])
        self.assertTrue(report["cloudkit_bypasses_session_override"])
        self.assertEqual(report["status"], "blocked")

    def test_instance_dispatch_does_not_count_as_base_class_bypass(self):
        report = inspect_storage(
            SESSION_SOURCE, "self._session._save_session_data()"
        )
        self.assertFalse(report["cloudkit_bypasses_session_override"])
        self.assertEqual(report["status"], "blocked")

    def test_changed_source_shape_does_not_pass_review(self):
        with self.assertRaises(ValueError):
            inspect_storage("class PyiCloudSession: pass", "")

    @unittest.skipUnless(
        importlib.util.find_spec("pyicloud"), "Pinned client is not installed."
    )
    def test_installed_client_preflight_never_authenticates(self):
        root = Path(__file__).resolve().parents[1]
        # Audit in a separate process to avoid affecting the test runner.
        script = """
import runpy
import sys

def audit(event, args):
    if event in ("socket.connect", "socket.getaddrinfo"):
        raise AssertionError("Preflight attempted network access")
    if event == "open":
        mode, flags = args[1], args[2]
        if (isinstance(mode, str) and any(c in mode for c in "wax+")) or (
            isinstance(flags, int) and flags & 3
        ):
            raise AssertionError("Preflight attempted a file write")

sys.dont_write_bytecode = True
sys.addaudithook(audit)
runpy.run_module("worker.preflight", run_name="__main__")
"""
        result = subprocess.run(
            [sys.executable, "-B", "-c", script],
            cwd=root,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 2, result.stderr)
        report = json.loads(result.stdout)
        self.assertEqual(report["status"], "blocked")
        self.assertTrue(report["cloudkit_bypasses_session_override"])
        self.assertTrue(report["default_plaintext_session_write"])
        self.assertEqual(report["network_requests"], 0)


if __name__ == "__main__":
    unittest.main()
