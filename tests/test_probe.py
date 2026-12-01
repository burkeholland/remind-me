import getpass
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
from uuid import uuid4
import warnings

from requests import Request, Response, Session
from pyicloud.services.reminders import RemindersList

from worker.probe import ProbeError, configure_transport, run, secret, vault


class ProbeInputTests(unittest.TestCase):
    def test_noninteractive_execution_never_asks_for_credentials(self):
        with (
            patch("worker.probe.sys.stdin.isatty", return_value=False),
            patch("worker.probe.input") as prompt,
        ):
            with self.assertRaises(ProbeError):
                run(forget=False)
            prompt.assert_not_called()

    def test_getpass_echo_fallback_is_rejected(self):
        def fallback(prompt):
            warnings.warn("Cannot hide input.", getpass.GetPassWarning)
            self.fail("Password input would be echoed.")

        with patch("worker.probe.getpass.getpass", side_effect=fallback):
            with self.assertRaises(getpass.GetPassWarning):
                secret("Hidden input: ")

    def test_explicit_stored_password_mode_does_not_prompt_or_print_the_password(self):
        backend = Mock()
        backend.get_password.return_value = "dummy-saved-password"
        api = Mock()
        api.requires_2fa = False
        api.requires_2sa = False
        api.is_trusted_session = True
        with (
            tempfile.TemporaryDirectory() as directory,
            patch("worker.probe.sys.stdin.isatty", return_value=False),
            patch("worker.probe.vault", return_value=(backend, "test-target")),
            patch("worker.probe.account_directory", return_value=Path(directory)),
            patch("worker.probe.PyiCloudService", return_value=api) as constructor,
            patch("worker.probe.personal_lists", return_value=[]),
            patch("worker.probe.known_personal_lists", return_value=[]),
            patch("worker.probe.input") as prompt,
            patch("worker.probe.secret") as hidden_prompt,
            patch("worker.probe.print") as output,
        ):
            run(forget=False, username="test@example.invalid", stored_password=True)
            prompt.assert_not_called()
            hidden_prompt.assert_not_called()
            self.assertEqual(constructor.call_args.args[1], "dummy-saved-password")
            self.assertNotIn("dummy-saved-password", str(output.call_args_list))
            backend.set_password.assert_not_called()
            api.session.close.assert_called_once()

    def test_noninteractive_saved_login_stops_before_requesting_a_new_code(self):
        backend = Mock()
        backend.get_password.return_value = "dummy-saved-password"
        api = Mock()
        api.requires_2fa = True
        with (
            tempfile.TemporaryDirectory() as directory,
            patch("worker.probe.sys.stdin.isatty", return_value=False),
            patch("worker.probe.vault", return_value=(backend, "test-target")),
            patch("worker.probe.account_directory", return_value=Path(directory)),
            patch("worker.probe.PyiCloudService", return_value=api),
            patch("worker.probe.input") as prompt,
            patch("worker.probe.print"),
        ):
            with self.assertRaisesRegex(ProbeError, "fresh verification"):
                run(forget=False, username="test@example.invalid", stored_password=True)
            api.request_2fa_code.assert_not_called()
            prompt.assert_not_called()
            api.session.close.assert_called_once()

    def test_approved_write_test_selects_only_the_exact_private_list(self):
        backend = Mock()
        backend.get_password.return_value = "dummy-saved-password"
        api = Mock()
        api.requires_2fa = False
        api.requires_2sa = False
        api.is_trusted_session = True
        target = RemindersList(id="List/example", title="Reminders")
        with (
            tempfile.TemporaryDirectory() as directory,
            patch("worker.probe.sys.stdin.isatty", return_value=False),
            patch("worker.probe.vault", return_value=(backend, "test-target")),
            patch("worker.probe.account_directory", return_value=Path(directory)),
            patch("worker.probe.PyiCloudService", return_value=api),
            patch("worker.probe.known_personal_lists", return_value=[target]),
            patch("worker.probe.reminders_in_list") as read_all,
            patch(
                "worker.probe.run_disposable_write_test",
                return_value={"passed": True, "tested": ["create", "delete"]},
            ) as write_test,
            patch("worker.probe.print"),
        ):
            run(
                forget=False,
                username="test@example.invalid",
                stored_password=True,
                reuse_discovery=True,
                write_test_list="Reminders",
                approve_disposable_test=True,
            )
            read_all.assert_not_called()
            write_test.assert_called_once()
            self.assertIs(write_test.call_args.args[1], target)

    def test_write_test_refuses_any_unapproved_or_different_list(self):
        with self.assertRaisesRegex(ProbeError, "both an exact list"):
            run(forget=False, write_test_list="Reminders")
        with self.assertRaisesRegex(ProbeError, "approved only"):
            run(
                forget=False,
                write_test_list="Other",
                approve_disposable_test=True,
            )


class TransportTests(unittest.TestCase):
    def test_missing_timeout_is_bounded_and_status_does_not_disclose_request(self):
        session = Session()
        request = Request(
            "POST",
            "https://idmsa.apple.com/verify/phone/securitycode?token=private-token",
            json={"securityCode": {"code": "123456"}},
        ).prepare()
        response = Response()
        with (
            patch.object(session, "send", return_value=response) as send,
            patch("worker.probe.print") as output,
        ):
            configure_transport(session)
            self.assertIs(session.send(request, timeout=None), response)
            self.assertEqual(send.call_args.kwargs["timeout"], (10, 30))
            status = str(output.call_args_list)
            self.assertIn("checking the verification code", status)
            self.assertNotIn("private-token", status)
            self.assertNotIn("123456", status)

    def test_explicit_timeout_is_preserved(self):
        session = Session()
        request = Request("GET", "https://example.invalid").prepare()
        with (
            patch.object(session, "send") as send,
            patch("worker.probe.print"),
        ):
            configure_transport(session)
            session.send(request, timeout=5)
            self.assertEqual(send.call_args.kwargs["timeout"], 5)

    def test_identical_read_pages_stop_instead_of_looping(self):
        session = Session()
        request = Request(
            "POST", "https://example.invalid/changes/zone", json={"syncToken": "same"}
        ).prepare()
        with (
            patch.object(session, "send", return_value=Response()) as send,
            patch("worker.probe.print"),
        ):
            begin_phase = configure_transport(session)
            for _ in range(3):
                session.send(request)
            with self.assertRaisesRegex(ProbeError, "pagination loop"):
                session.send(request)
            self.assertEqual(send.call_count, 3)
            begin_phase("next stage")
            session.send(request)
            self.assertEqual(send.call_count, 4)

    def test_phase_request_limit_stops_a_nonidentical_loop(self):
        session = Session()
        request = Request("GET", "https://example.invalid/validate").prepare()
        with (
            patch.object(session, "send", return_value=Response()) as send,
            patch("worker.probe.print"),
        ):
            configure_transport(session)
            for _ in range(40):
                session.send(request)
            with self.assertRaisesRegex(ProbeError, "request limit"):
                session.send(request)
            self.assertEqual(send.call_count, 40)

    def test_elapsed_limit_stops_before_another_request(self):
        session = Session()
        request = Request("GET", "https://example.invalid/validate").prepare()
        with (
            patch.object(session, "send") as send,
            patch("worker.probe.time.monotonic", side_effect=[0, 121]),
        ):
            configure_transport(session)
            with self.assertRaisesRegex(ProbeError, "request limit"):
                session.send(request)
            send.assert_not_called()


@unittest.skipUnless(os.name == "nt", "Windows Credential Manager is required.")
class CredentialManagerTests(unittest.TestCase):
    def test_password_round_trip_uses_explicit_windows_backend(self):
        account = f"irw-test-{uuid4()}@example.invalid"
        backend, target = vault(account)
        try:
            backend.set_password(target, account, "temporary-test-value")
            self.assertEqual(
                backend.get_password(target, account), "temporary-test-value"
            )
        finally:
            if backend.get_password(target, account) is not None:
                backend.delete_password(target, account)
        self.assertIsNone(backend.get_password(target, account))
