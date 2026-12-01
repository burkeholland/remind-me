"""Interactive, read-only account probe. Run in a local terminal, never via chat."""

import argparse
from collections.abc import Callable
import getpass
import hashlib
import logging
import sys
import time
from urllib.parse import urlsplit
import warnings

from keyring.backends.Windows import WinVaultKeyring
from keyring.errors import KeyringError
from pyicloud import PyiCloudService
from pyicloud.exceptions import (
    PyiCloudAPIResponseException, PyiCloudConnectionException, PyiCloudException,
)
from requests import PreparedRequest, Response, Session
from requests.exceptions import Timeout

from worker import client_patch
from worker.live_write_test import LiveWriteTestError, run_disposable_write_test
from worker.reminders_adapter import (
    SnapshotError, known_personal_lists, personal_lists, reminders_in_list,
)
from worker.secure_storage import (
    EncryptedStore, StorageError, account_directory, account_key,
)


class ProbeError(RuntimeError):
    pass


def api_error_category(error: PyiCloudAPIResponseException) -> str:
    reason = error.reason.lower()
    if error.response is not None:
        try:
            data = error.response.json()
        except ValueError:
            data = None
        if isinstance(data, dict):
            reason += " " + str(data.get("reason", "")).lower()
    if "queryable" in reason or "indexed" in reason:
        return "Apple does not support querying this record type or field."
    if "record type" in reason or "recordtype" in reason:
        return "Apple rejected the requested record type."
    if "filter" in reason or "query" in reason:
        return "Apple rejected this query shape."
    return "Apple rejected the request; response details were withheld."


def vault(account: str) -> tuple[WinVaultKeyring, str]:
    backend = WinVaultKeyring()
    backend.persist = 2  # Current user's local Credential Manager; no roaming.
    return backend, f"iCloudRemindersWindows/{account_key(account)}"


def secret(prompt: str) -> str:
    # getpass otherwise falls back to echoing input when no terminal is attached.
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        return getpass.getpass(prompt)


def configure_transport(session: Session) -> Callable[..., None]:
    original_send = session.send
    phase = "sign-in"
    request_limit = 40
    elapsed_limit = 120
    started = time.monotonic()
    request_count = 0
    previous_read = None
    repeated_reads = 0

    def begin_phase(
        name: str, *, max_requests: int = 40, max_seconds: int = 120
    ) -> None:
        nonlocal phase, started, request_count, previous_read, repeated_reads
        nonlocal request_limit, elapsed_limit
        phase = name
        request_limit = max_requests
        elapsed_limit = max_seconds
        started = time.monotonic()
        request_count = 0
        previous_read = None
        repeated_reads = 0

    def send(request: PreparedRequest, **kwargs) -> Response:
        nonlocal request_count, previous_read, repeated_reads
        if request_count >= request_limit or time.monotonic() - started > elapsed_limit:
            raise ProbeError(
                f"Stopped during {phase}: the diagnostic request limit was reached. "
                "No reminder changes were made."
            )
        request_count += 1
        if kwargs.get("timeout") is None:
            kwargs["timeout"] = (10, 30)
        path = urlsplit(request.url or "").path
        if path.endswith("/2sv/trust"):
            status = "Apple is establishing session trust..."
        elif path.endswith("/securitycode"):
            status = "Apple is checking the verification code..."
        elif path.endswith("/accountLogin"):
            status = "Apple is opening the iCloud session..."
        elif path.endswith(("/requestPCS", "/requestWebAccessState", "/enableDeviceConsentForPCS")):
            status = "Checking iCloud web access; watch your trusted Apple device for approval..."
        elif path.endswith("/signin/init"):
            status = "Starting Apple password verification..."
        elif path.endswith("/signin/complete"):
            status = "Completing Apple password verification..."
        elif path.endswith("/validate"):
            status = "Checking the saved Apple session..."
        elif path.endswith("/changes/zone"):
            status = "Reading a Reminders change page..."
        elif path.endswith("/changes/database"):
            status = "Discovering Reminders databases..."
        elif path.endswith("/zones/list"):
            status = "Discovering Reminders zones..."
        elif path.endswith("/records/query"):
            status = "Querying a Reminders page..."
        elif path.endswith("/records/lookup"):
            status = "Reading Reminders records..."
        elif path.endswith("/records/modify"):
            status = "Applying an approved disposable reminder change..."
        else:
            status = "Waiting for an Apple response..."
        if path.endswith(("/changes/zone", "/changes/database", "/records/query")):
            body = request.body or b""
            if isinstance(body, str):
                body = body.encode()
            if isinstance(body, bytes):
                fingerprint = hashlib.sha256(
                    (request.url or "").encode() + b"\0" + body
                ).digest()
                repeated_reads = repeated_reads + 1 if fingerprint == previous_read else 1
                previous_read = fingerprint
                if repeated_reads > 3:
                    raise ProbeError(
                        f"Stopped during {phase}: Apple received the same page request "
                        "repeatedly. Possible client pagination loop; no partial success recorded."
                    )
        else:
            previous_read = None
            repeated_reads = 0
        print(f"[{phase} {request_count}/{request_limit}] {status}", flush=True)
        response = original_send(request, **kwargs)
        print(f"[{phase}] Apple returned HTTP {response.status_code}.", flush=True)
        return response

    session.send = send
    return begin_phase


def run(
    *, forget: bool, username: str | None = None, stored_password: bool = False,
    reuse_discovery: bool = False, write_test_list: str | None = None,
    approve_disposable_test: bool = False,
) -> None:
    if bool(write_test_list) != approve_disposable_test:
        raise ProbeError(
            "Live testing requires both an exact list name and explicit disposable-test approval."
        )
    if write_test_list is not None and write_test_list != "Reminders":
        raise ProbeError(
            "This compatibility test is approved only for the Reminders list."
        )
    interactive = sys.stdin.isatty() and sys.stdout.isatty()
    if not interactive and not (username and stored_password and not forget):
        raise ProbeError("Run this probe in an interactive local terminal.")
    logging.disable(logging.CRITICAL)
    client_patch.install()
    account = (username or input("Apple account (or Ctrl+C to cancel): ")).strip().casefold()
    if not account:
        raise ProbeError("An Apple account is required; sign-in was not started.")
    directory = account_directory(account)
    backend, target = vault(account)
    if forget:
        if backend.get_password(target, account) is not None:
            backend.delete_password(target, account)
        EncryptedStore(directory / "session.dpapi").clear()
        EncryptedStore(directory / "probe.dpapi").clear()
        EncryptedStore(directory / "discovery.dpapi").clear()
        print("Local session and remembered password removed. Apple sessions elsewhere are unchanged.")
        return

    if write_test_list:
        print(
            "Approved compatibility test: create, edit, complete, reopen, and delete "
            f"one disposable reminder in {write_test_list}. No existing reminder is selected.",
            flush=True,
        )
    else:
        print("This probe only reads existing lists and reminder counts. It cannot change reminders.")
    saved = backend.get_password(target, account)
    if stored_password and saved is None:
        raise ProbeError("No remembered password is available for this account.")
    use_saved = stored_password or (
        saved is not None and input("Use remembered password? [y/N]: ").lower() == "y"
    )
    password = saved if use_saved else secret("Apple password (hidden): ")
    if not password:
        raise ProbeError("A password is required for this compatibility probe.")
    remember = False if use_saved else input("Remember password in Credential Manager? [y/N]: ").lower() == "y"
    api = PyiCloudService(
        account, password, cookie_directory=str(directory), authenticate=False,
        refresh_interval=None, with_family=False, verify=True,
    )
    try:
        begin_phase = configure_transport(api.session)
        print("Signing in to Apple...", flush=True)
        api.authenticate()
        if api.requires_2fa:
            if not interactive:
                raise ProbeError(
                    "Apple requires fresh verification. Continue in the local terminal "
                    "with --username and --stored-password; do not send codes in chat."
                )
            if api.security_key_names:
                raise ProbeError(
                    "This prototype does not support security-key sign-in yet. "
                    "Do not weaken your Apple account security settings."
                )
            print("Requesting a fresh Apple verification code...", flush=True)
            begin_phase("verification request")
            if not api.request_2fa_code():
                raise ProbeError("Apple did not start two-factor verification.")
            print("Use the code from this sign-in request, not an earlier attempt.", flush=True)
            code = secret("Apple verification code (hidden): ").strip()
            if len(code) != 6 or not code.isascii() or not code.isdigit():
                raise ProbeError("Enter the six-digit Apple verification code; sign-in stopped.")
            print("Verifying the code and establishing session trust...", flush=True)
            begin_phase("verification")
            # PyiCloud validates the challenge and calls trust_session internally.
            if not api.validate_2fa_code(code):
                raise ProbeError(
                    "Apple did not accept verification or session trust. "
                    "Restart sign-in to request a fresh challenge."
                )
            del code
        elif api.requires_2sa:
            raise ProbeError("Legacy two-step authentication is not supported by this prototype.")
        if not api.is_trusted_session:
            raise ProbeError("A trusted Apple session was not established.")
        if remember:
            backend.set_password(target, account, password)

        print("Signed in. Reading Reminders lists...", flush=True)
        begin_phase("list discovery", max_requests=1000, max_seconds=600)
        service = api.reminders
        checkpoint = EncryptedStore(directory / "discovery.dpapi")
        if reuse_discovery:
            print("Refreshing the completed list inventory; new-list discovery is not part of this retry.", flush=True)
            lists = known_personal_lists(service, checkpoint)
        else:
            personal_lists(
                service,
                checkpoint=checkpoint,
                progress=lambda page, count: print(
                    f"Discovery page {page}: {count} personal list(s) found so far.",
                    flush=True,
                ),
            )
            lists = known_personal_lists(service, checkpoint)
        print(f"Found {len(lists)} personal list(s):", flush=True)
        private_count = 0
        reminder_count = 0
        for number, item in enumerate(lists, start=1):
            if item.scope != "private":
                print(f"{number}. {item.title}: shared list skipped")
                continue
            if write_test_list:
                continue
            begin_phase(f"reminder read {number}", max_requests=1000, max_seconds=600)
            reminders = reminders_in_list(
                service, item,
                progress=lambda loaded, total: print(
                    f"Loaded {loaded}/{total} reminders.", flush=True,
                ),
            )
            count = len(reminders)
            private_count += 1
            reminder_count += count
            print(f"{number}. {item.title}: {count} reminder(s)")
        if write_test_list:
            matches = [
                item
                for item in lists
                if item.scope == "private" and item.title == write_test_list
            ]
            if len(matches) != 1:
                raise ProbeError(
                    f"Expected exactly one private list named {write_test_list}; "
                    "the write test was not started."
                )
            begin_phase("live disposable write", max_requests=100, max_seconds=300)
            print("Starting the uniquely marked disposable-reminder test...", flush=True)
            result = run_disposable_write_test(
                service, matches[0],
                EncryptedStore(directory / "write-test.dpapi"),
            )
            EncryptedStore(directory / "probe.dpapi").save({
                "schema": 1,
                "stage": "live_write_test",
                "private_lists": len(matches),
                "reminders": None,
                "live_write_test": result,
                "reused_list_inventory": reuse_discovery,
            })
            print(
                "Disposable test passed: create, refetch, edit, date/due fields, "
                "stale-conflict rejection, complete, reopen, and delete.",
                flush=True,
            )
            return
        EncryptedStore(directory / "probe.dpapi").save({
            "schema": 1,
            "stage": "read_only_discovery",
            "private_lists": private_count,
            "reminders": reminder_count,
            "live_write_test": "not_run",
            "reused_list_inventory": reuse_discovery,
        })
        print("Read-only discovery finished. No reminder was created, changed, or deleted.")
        print("Next: explicitly approve a disposable-reminder write test in a selected list.")
    finally:
        api.session.close()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--forget", action="store_true", help="Remove this app's local auth state without signing in.")
    parser.add_argument("--username", help="Apple account name (never a password).")
    parser.add_argument(
        "--stored-password", action="store_true",
        help="Use this account's remembered Credential Manager password without prompting.",
    )
    parser.add_argument(
        "--reuse-discovery", action="store_true",
        help="Refresh lists from a completed inventory without rediscovering new lists.",
    )
    parser.add_argument(
        "--write-test-list",
        help="Exact existing list for the approved disposable-reminder test.",
    )
    parser.add_argument(
        "--approve-disposable-test", action="store_true",
        help="Explicitly approve create/edit/complete/reopen/delete on one new test reminder.",
    )
    options = parser.parse_args()
    if options.stored_password and not options.username:
        parser.error("--stored-password requires --username")
    if options.approve_disposable_test != bool(options.write_test_list):
        parser.error(
            "--approve-disposable-test and --write-test-list must be supplied together"
        )
    try:
        run(
            forget=options.forget, username=options.username,
            stored_password=options.stored_password,
            reuse_discovery=options.reuse_discovery,
            write_test_list=options.write_test_list,
            approve_disposable_test=options.approve_disposable_test,
        )
    except (KeyboardInterrupt, EOFError):
        print("\nProbe canceled.", file=sys.stderr)
        return 130
    except (
        ProbeError, SnapshotError, StorageError, LiveWriteTestError,
        getpass.GetPassWarning,
    ) as error:
        print(str(error), file=sys.stderr)
        return 2
    except PyiCloudConnectionException as error:
        reason = "timed out" if isinstance(error.__cause__, Timeout) else "failed"
        print(
            f"The Apple connection {reason}; sign-in was not confirmed. "
            "Retry locally when connectivity is available.",
            file=sys.stderr,
        )
        return 2
    except PyiCloudAPIResponseException as error:
        print(api_error_category(error), file=sys.stderr)
        return 2
    except (PyiCloudException, KeyringError, OSError, ValueError) as error:
        # Apple error strings can contain response bodies and authentication data.
        print(
            f"Probe stopped ({type(error).__name__}). No success is recorded. "
            "Check Apple account access or connectivity and retry locally.",
            file=sys.stderr,
        )
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
