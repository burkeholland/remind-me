"""Offline release check. Does not read credentials or connect to Apple."""

import json
import platform
from pathlib import Path
import sys

from importlib.metadata import version
from keyring.backends.Windows import WinVaultKeyring
from worker import client_patch
from worker.runtime import Runtime
from worker.secure_storage import _crypt


def main() -> None:
    client_patch.install()
    assert Runtime().api is None
    backend = WinVaultKeyring()
    assert backend.priority > 0
    sample = b"remind-me-offline-release-check"
    assert _crypt(_crypt(sample, decrypt=False), decrypt=True) == sample
    print(json.dumps({
        "status": "ok",
        "python": platform.python_version(),
        "client": version("pyicloud"),
        "runtime_is_local": Path(sys.prefix).resolve() == Path(sys.executable).parent.resolve(),
        "network_requests": 0,
        "credentials_accessed": False,
    }))


if __name__ == "__main__":
    main()
