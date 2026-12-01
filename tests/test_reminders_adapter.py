import unittest
from unittest.mock import Mock

from pyicloud.common.cloudkit import CKLookupResponse, CKZoneChangesResponse
from pyicloud.services.reminders import Reminder, RemindersList

from worker.reminders_adapter import (
    SnapshotError, known_personal_lists, personal_lists, reminders_in_list,
)


def page(record_ids, *, token="final", more=False, error=False):
    records = (
        [{"serverErrorCode": "ACCESS_DENIED"}] if error else [
            {"recordName": record_id, "recordType": "List", "fields": {}}
            for record_id in record_ids
        ]
    )
    return CKZoneChangesResponse.model_validate({
        "zones": [{
            "zoneID": {"zoneName": "Reminders"},
            "records": records,
            "syncToken": token,
            "moreComing": more,
        }]
    })


class PersonalListSnapshotTests(unittest.TestCase):
    def service(self):
        service = Mock()
        service._mapper.record_to_list.side_effect = lambda record: RemindersList(
            id=record.recordName, title="Example",
            deleted=record.recordName == "deleted",
            is_group=record.recordName == "group",
        )
        return service

    def test_reads_latest_first_and_advances_empty_filtered_pages(self):
        service = self.service()
        service._raw.changes.side_effect = [
            page(["first", "deleted"], token="next-page", more=True),
            page([], token="empty-page", more=True),
            page(["second", "group"]),
        ]
        result = personal_lists(service)
        self.assertEqual([item.id for item in result], ["first", "second"])
        requests = service._raw.changes.call_args_list
        self.assertIsNone(requests[0].kwargs["zone_req"].syncToken)
        self.assertTrue(requests[0].kwargs["zone_req"].reverse)
        self.assertEqual(requests[1].kwargs["zone_req"].syncToken, "next-page")
        self.assertEqual(requests[2].kwargs["zone_req"].syncToken, "empty-page")
        service.lists.assert_not_called()
        service._raw.query.assert_not_called()

    def test_repeated_continuation_does_not_return_partial_lists(self):
        service = self.service()
        service._raw.changes.return_value = page(["first"], token="same-page", more=True)
        with self.assertRaisesRegex(SnapshotError, "continuation"):
            personal_lists(service)
        self.assertEqual(service._raw.changes.call_count, 2)

    def test_record_errors_do_not_become_an_empty_success(self):
        service = self.service()
        service._raw.changes.return_value = page([], error=True)
        with self.assertRaisesRegex(SnapshotError, "incomplete"):
            personal_lists(service)

    def test_failed_later_page_does_not_return_partial_lists(self):
        service = self.service()
        service._raw.changes.side_effect = [
            page(["first"], token="next-page", more=True), OSError("test failure")
        ]
        with self.assertRaises(OSError):
            personal_lists(service)

    def test_interrupted_scan_resumes_from_encrypted_checkpoint(self):
        service = self.service()
        service._raw.changes.side_effect = [
            page(["first"], token="next-page", more=True), OSError("test failure")
        ]
        checkpoint = Mock()
        checkpoint.load.return_value = None
        with self.assertRaises(OSError):
            personal_lists(service, checkpoint=checkpoint)
        saved = checkpoint.save.call_args.args[0]
        self.assertFalse(saved["complete"])
        checkpoint.load.return_value = saved
        service._raw.changes.side_effect = [page(["second"])]
        result = personal_lists(service, checkpoint=checkpoint)
        self.assertEqual([item.id for item in result], ["first", "second"])
        self.assertEqual(
            service._raw.changes.call_args.kwargs["zone_req"].syncToken, "next-page"
        )
        self.assertTrue(checkpoint.save.call_args.args[0]["complete"])

    def test_missing_zone_is_not_an_empty_success(self):
        service = self.service()
        service._raw.changes.return_value = CKZoneChangesResponse(zones=[])
        with self.assertRaisesRegex(SnapshotError, "zone"):
            personal_lists(service)


class MembershipReadTests(unittest.TestCase):
    def test_reads_all_members_in_bounded_batches_without_querying(self):
        service = Mock()
        current = RemindersList(
            id="List/example", title="Example",
            reminder_ids=[str(number) for number in range(205)],
        )

        def lookup(*, record_names, zone_id):
            return CKLookupResponse.model_validate({
                "records": [
                    {"recordName": name, "recordType": "Reminder", "fields": {}}
                    for name in record_names
                ]
            })

        service._raw.lookup.side_effect = lookup
        service._mapper.record_to_reminder.side_effect = lambda record: Reminder(
            id=record.recordName, list_id=current.id, title="Example", completed=True
        )
        result = reminders_in_list(service, current)
        self.assertEqual(len(result), 205)
        self.assertTrue(all(item.completed for item in result))
        self.assertEqual(
            [len(call.kwargs["record_names"]) for call in service._raw.lookup.call_args_list],
            [100, 100, 5],
        )
        service._raw.query.assert_not_called()

    def test_missing_membership_is_not_an_empty_success(self):
        current = RemindersList(id="List/example", title="Example", count=10)
        with self.assertRaisesRegex(SnapshotError, "membership"):
            reminders_in_list(Mock(), current)

    def test_incomplete_batch_is_not_a_complete_snapshot(self):
        current = RemindersList(
            id="List/example", title="Example", reminder_ids=["one"]
        )
        service = Mock()
        service._raw.lookup.return_value = CKLookupResponse(records=[])
        with self.assertRaisesRegex(SnapshotError, "incomplete"):
            reminders_in_list(service, current)

    def test_cached_inventory_requires_completed_discovery(self):
        checkpoint = Mock()
        checkpoint.load.return_value = {"schema": 1, "complete": False, "lists": []}
        with self.assertRaisesRegex(SnapshotError, "completed"):
            known_personal_lists(Mock(), checkpoint)
