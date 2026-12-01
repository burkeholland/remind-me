"""Inspect the pinned client without signing in or making network requests."""

import ast
from importlib.metadata import PackageNotFoundError, distribution
import json
from pathlib import Path
import os
import platform
import sys
import sysconfig

CLIENT_VERSION = "2026.11.2"


def calls(source: str) -> set[str]:
    return {
        ast.unparse(node.func)
        for node in ast.walk(ast.parse(source))
        if isinstance(node, ast.Call)
    }


def inspect_storage(session_source: str, cloudkit_source: str) -> dict[str, object]:
    tree = ast.parse(session_source)
    session_class = next(
        (
            node
            for node in tree.body
            if isinstance(node, ast.ClassDef) and node.name == "PyiCloudSession"
        ),
        None,
    )
    if session_class is None:
        raise ValueError("Pinned client session class was not found.")
    save_method = next(
        (
            node
            for node in session_class.body
            if isinstance(node, ast.FunctionDef) and node.name == "_save_session_data"
        ),
        None,
    )
    if save_method is None:
        raise ValueError("Pinned client persistence method was not found.")

    save_calls = calls(ast.unparse(save_method))
    default_plaintext = {"open", "dump"}.issubset(save_calls)
    bypasses_override = (
        "PyiCloudSession._save_session_data" in calls(cloudkit_source)
    )
    blockers = []
    if default_plaintext:
        blockers.append(
            "The default session persistence method writes JSON to an ordinary file."
        )
    if bypasses_override:
        blockers.append(
            "CloudKit mutations call PyiCloudSession._save_session_data directly; "
            "overriding that method in a subclass does not intercept every write."
        )
    blockers.append(
        "Do not authenticate with the unpatched client. worker.probe applies the "
        "approved storage patch; live-account compatibility remains unverified."
    )
    return {
        "status": "blocked",
        "default_plaintext_session_write": default_plaintext,
        "cloudkit_bypasses_session_override": bypasses_override,
        "blockers": blockers,
    }


def check() -> dict[str, object]:
    package = distribution("pyicloud")
    if package.version != CLIENT_VERSION:
        raise ValueError(
            f"Expected pyicloud {CLIENT_VERSION}, found {package.version}; "
            "the compatibility review must be repeated."
        )
    session = Path(package.locate_file("pyicloud/session.py"))
    cloudkit = Path(package.locate_file("pyicloud/common/cloudkit/client.py"))
    return {
        "client_version": package.version,
        "python": platform.python_version(),
        "os_architecture": (
            os.environ.get("PROCESSOR_ARCHITEW6432")
            or os.environ.get("PROCESSOR_ARCHITECTURE")
            or "unknown"
        ),
        "python_platform": sysconfig.get_platform(),
        "network_requests": 0,
        **inspect_storage(
            session.read_text(encoding="utf-8"),
            cloudkit.read_text(encoding="utf-8"),
        ),
    }


def main() -> int:
    try:
        result = check()
    except PackageNotFoundError:
        result = {
            "status": "blocked",
            "error": "Install worker requirements in the selected Python environment.",
        }
    except (OSError, ValueError, SyntaxError) as error:
        result = {
            "status": "blocked",
            "error_type": type(error).__name__,
            "error": "Client source inspection failed; do not authenticate.",
        }
    print(json.dumps(result, indent=2))
    return 2


if __name__ == "__main__":
    sys.exit(main())
