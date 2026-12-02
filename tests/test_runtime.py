from datetime import datetime, timezone
import unittest
from unittest.mock import Mock, patch

from pyicloud.services.reminders import Reminder
from pyicloud.common.cloudkit import CKZoneChangesResponse
from pyicloud.exceptions import (
    PyiCloudAccountLockedException,
    PyiCloudConnectionException,
    PyiCloudFailedLoginException,
)
from requests.exceptions import ConnectionError, Timeout

from worker.runtime import Runtime, RuntimeErrorCategory, _error


class RuntimeProtocolTests(unittest.TestCase):
    def test_connection_errors_are_retryable_without_raw_details(self):
        for error in (
            PyiCloudConnectionException("private response"),
            ConnectionError("private response"),
            Timeout("private response"),
        ):
            with self.subTest(error=type(error).__name__):
                result = _error(error)
                self.assertEqual(result["category"], "connection")
                self.assertIn("retry automatically", result["message"])
                self.assertNotIn("private response", result["message"])
                self.assertNotIn("worker stopped", result["message"])

    def test_login_failures_ask_for_sign_in_with_plain_messages(self):
        cases = (
            (PyiCloudFailedLoginException("private response"), "email and password"),
            (PyiCloudAccountLockedException("private response", None), "locked"),
        )
        for error, expected in cases:
            with self.subTest(error=type(error).__name__):
                result = _error(error)
                self.assertEqual(result["category"], "reauthentication")
                self.assertIn(expected, result["message"])
                self.assertNotIn("private response", result["message"])

    def test_modern_two_factor_is_not_mistaken_for_legacy_two_step(self):
        api = Mock(requires_2fa=True, requires_2sa=True, security_key_names=[])
        api.request_2fa_code.return_value = True
        with (
            patch("worker.runtime.vault", return_value=(Mock(), "target")),
            patch("worker.runtime.account_directory", return_value="."),
            patch("worker.runtime.client_patch"),
            patch("worker.runtime.PyiCloudService", return_value=api),
            patch.object(Runtime, "_configure_session"),
        ):
            result = Runtime().authenticate(
                {"username": "user@example.com", "password": "secret"}
            )
        self.assertTrue(result["requires_two_factor"])
        api.request_2fa_code.assert_called_once()

    def test_reminder_serialization_marks_complex_structures_read_only(self):
        value = Reminder(
            id="Reminder/example",
            list_id="List/example",
            title="Example",
            recurrence_rule_ids=["Recurrence/one"],
            due_date=datetime(2099, 1, 1, 12, 0, tzinfo=timezone.utc),
            record_change_tag="tag-1",
        )
        result = Runtime._reminder(value)
        self.assertTrue(result["unsupported"])
        self.assertEqual(result["remote_tag"], "tag-1")
        self.assertTrue(result["due_utc"].endswith("+00:00"))

    def test_reminder_serialization_allows_standard_due_date_alarms(self):
        value = Reminder(
            id="Reminder/timed",
            list_id="List/example",
            title="Timed reminder",
            alarm_ids=["Alarm/DueDateResolutionTokenAsNonce"],
            due_date=datetime(2099, 1, 1, 12, 0, tzinfo=timezone.utc),
            record_change_tag="tag-2",
        )
        result = Runtime._reminder(value)
        self.assertFalse(result["unsupported"])

    def test_unknown_action_is_typed_validation_error(self):
        with self.assertRaisesRegex(RuntimeErrorCategory, "Unknown worker"):
            Runtime().dispatch("unknown", {})

    def test_update_refuses_a_stale_tag_before_mutating(self):
        runtime = Runtime()
        runtime.api = Mock()
        runtime.account = "test@example.invalid"
        runtime.api.is_trusted_session = True
        runtime.lists = {"List/example": Mock(id="List/example")}
        current = Reminder(
            id="Reminder/example",
            list_id="List/example",
            title="Remote",
            record_change_tag="new-tag",
        )
        runtime.api.reminders.get.return_value = current
        with self.assertRaisesRegex(RuntimeErrorCategory, "remote reminder changed"):
            runtime.update({
                "reminder": {
                    "id": current.id,
                    "list_id": current.list_id,
                    "title": "Stale",
                    "remote_tag": "old-tag",
                },
                "expected_remote_tag": "old-tag",
            })
        runtime.api.reminders.update.assert_not_called()

    def test_incremental_sync_advances_cursor_and_maps_changed_records(self):
        runtime = Runtime()
        runtime.api = Mock()
        runtime.api.is_trusted_session = True
        runtime.account = "test@example.invalid"
        runtime.lists = {"List/example": Mock(id="List/example")}
        changed = Reminder(
            id="Reminder/changed",
            list_id="List/example",
            title="Changed",
            record_change_tag="new-tag",
        )
        runtime.api.reminders._raw.changes.return_value = (
            CKZoneChangesResponse.model_validate({
                "zones": [{
                    "zoneID": {"zoneName": "Reminders"},
                    "records": [{
                        "recordName": "Reminder/changed",
                        "recordType": "Reminder",
                        "fields": {},
                    }],
                    "syncToken": "cursor-2",
                    "moreComing": False,
                }]
            })
        )
        runtime.api.reminders._mapper.record_to_reminder.return_value = changed

        result = runtime.sync({"cursor": "cursor-1"})

        self.assertFalse(result["full"])
        self.assertEqual(result["cursor"], "cursor-2")
        self.assertEqual(result["reminders"][0]["title"], "Changed")
        self.assertEqual(result["deleted_ids"], [])


if __name__ == "__main__":
    unittest.main()
