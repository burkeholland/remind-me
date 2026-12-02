from datetime import datetime, timezone
import unittest
from unittest.mock import Mock, patch

from pyicloud.services.reminders import Reminder
from pyicloud.common.cloudkit import CKZoneChangesResponse
from pyicloud.exceptions import (
    PyiCloudAccountLockedException,
    PyiCloudAPIResponseException,
    PyiCloudConnectionException,
    PyiCloudFailedLoginException,
)
from requests.exceptions import ConnectionError, Timeout

from worker.reminders_adapter import read_with_retry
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

    def test_full_sync_pages_change_feed_and_keeps_live_private_reminders(self):
        runtime = Runtime()
        runtime.api = Mock()
        runtime.api.is_trusted_session = True
        runtime.account = "test@example.invalid"
        service = runtime.api.reminders

        def page(records, token, more):
            return CKZoneChangesResponse.model_validate({
                "zones": [{
                    "zoneID": {"zoneName": "Reminders"},
                    "records": records,
                    "syncToken": token,
                    "moreComing": more,
                }]
            })

        record = lambda name: {"recordName": name, "recordType": "Reminder", "fields": {}}
        service._raw.changes.side_effect = [
            page([record("Reminder/keep"), {"recordName": "Reminder/gone", "deleted": True}],
                 "page-2", True),
            page([record("Reminder/deleted"), record("Reminder/other")], "final", False),
        ]
        mapped = {
            "Reminder/keep": Reminder(id="Reminder/keep", list_id="List/mine", title="Keep"),
            "Reminder/deleted": Reminder(
                id="Reminder/deleted", list_id="List/mine", title="Old", deleted=True
            ),
            "Reminder/other": Reminder(
                id="Reminder/other", list_id="List/shared", title="Other"
            ),
        }
        service._mapper.record_to_reminder.side_effect = lambda rec: mapped[rec.recordName]
        mine = Mock(id="List/mine", scope="private")

        def load_lists(_service):
            runtime.lists = {"List/mine": mine}

        with (
            patch.object(runtime, "_load_lists", side_effect=load_lists),
            patch.object(Runtime, "_list", return_value={"id": "List/mine"}),
        ):
            result = runtime.sync({})

        self.assertTrue(result["full"])
        self.assertEqual(result["cursor"], "final")
        self.assertEqual([item["id"] for item in result["reminders"]], ["Reminder/keep"])
        self.assertIsNone(
            service._raw.changes.call_args_list[0].kwargs["zone_req"].syncToken
        )
        self.assertEqual(
            service._raw.changes.call_args_list[1].kwargs["zone_req"].syncToken, "page-2"
        )

    def test_first_sync_reads_newest_first_and_finishes_on_the_starting_cursor(self):
        runtime = Runtime()
        runtime.api = Mock()
        runtime.api.is_trusted_session = True
        runtime.account = "test@example.invalid"
        service = runtime.api.reminders
        service._raw.current_sync_token.return_value = "now"

        def page(name, token, more):
            return CKZoneChangesResponse.model_validate({
                "zones": [{
                    "zoneID": {"zoneName": "Reminders"},
                    "records": [{"recordName": name, "recordType": "Reminder", "fields": {}}],
                    "syncToken": token,
                    "moreComing": more,
                }]
            })

        service._raw.changes.side_effect = [
            page("Reminder/new", "older-1", True),
            page("Reminder/old", "older-2", False),
        ]
        service._mapper.record_to_reminder.side_effect = lambda rec: Reminder(
            id=rec.recordName, list_id="List/mine", title=rec.recordName
        )

        def load_lists(_service):
            runtime.lists = {"List/mine": Mock(id="List/mine")}

        with (
            patch.object(runtime, "_load_lists", side_effect=load_lists),
            patch.object(Runtime, "_list", return_value={"id": "List/mine"}),
        ):
            first = runtime.sync({})
            rest = runtime.sync({"cursor": first["cursor"]})

        self.assertTrue(first["full"])
        self.assertTrue(first["more"])
        self.assertEqual([item["id"] for item in first["reminders"]], ["Reminder/new"])
        self.assertFalse(rest["full"])
        self.assertFalse(rest["more"])
        self.assertEqual(rest["cursor"], "now")
        self.assertEqual([item["id"] for item in rest["reminders"]], ["Reminder/old"])
        requests = [call.kwargs["zone_req"] for call in service._raw.changes.call_args_list]
        self.assertTrue(all(request.reverse for request in requests))
        self.assertEqual([request.syncToken for request in requests], [None, "older-1"])


class ReadRetryTests(unittest.TestCase):
    @staticmethod
    def _api_error(status, body):
        response = Mock(status_code=status, text=body)
        return PyiCloudAPIResponseException("reason", status, response)

    def test_throttled_read_waits_and_retries(self):
        call = Mock(side_effect=[
            self._api_error(503, '{"serverErrorCode":"THROTTLED","retryAfter":2}'),
            "ok",
        ])
        with patch("worker.reminders_adapter.sleep") as sleep:
            self.assertEqual(read_with_retry(call), "ok")
        sleep.assert_called_once_with(2.0)

    def test_other_api_errors_are_not_retried(self):
        call = Mock(side_effect=self._api_error(503, '{"serverErrorCode":"INTERNAL"}'))
        with patch("worker.reminders_adapter.sleep") as sleep:
            with self.assertRaises(PyiCloudAPIResponseException):
                read_with_retry(call)
        sleep.assert_not_called()
        self.assertEqual(call.call_count, 1)

    def test_throttling_is_reported_as_a_retryable_connection_error(self):
        result = _error(self._api_error(503, '{"serverErrorCode":"THROTTLED"}'))
        self.assertEqual(result["category"], "connection")
        self.assertIn("retry automatically", result["message"])


if __name__ == "__main__":
    unittest.main()
