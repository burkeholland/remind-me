import unittest
from unittest.mock import Mock, patch

from pyicloud.services.reminders import Reminder, RemindersList
from pyicloud.services.reminders.exceptions import RemindersApiError

from worker.live_write_test import LiveWriteTestError, run_disposable_write_test


class LiveWriteTestTests(unittest.TestCase):
    def setUp(self):
        self.current_list = RemindersList(id="List/example", title="Reminders")
        self.journal = Mock()
        self.journal.load.return_value = None
        self.reminder = Reminder(
            id="Reminder/disposable", list_id=self.current_list.id,
            title="", desc="", record_change_tag="first",
        )
        self.service = Mock()

    def configure_success(self):
        def create(*args, **kwargs):
            self.reminder.title = args[1]
            self.reminder.desc = kwargs["desc"]
            self.reminder.priority = kwargs["priority"]
            self.reminder.flagged = kwargs["flagged"]
            self.reminder.due_date = kwargs["due_date"]
            self.reminder.all_day = False
            return self.reminder.model_copy(deep=True)

        self.service.create.side_effect = create

        self.service.get.side_effect = lambda *args, **kwargs: self.reminder.model_copy(
            deep=True
        )

        def update(reminder):
            if reminder.record_change_tag != self.reminder.record_change_tag:
                raise RemindersApiError(
                    "stale",
                    payload=[{"serverErrorCode": "SERVER_RECORD_CHANGED"}],
                )
            self.reminder = reminder.model_copy(deep=True)
            self.reminder.record_change_tag = f"tag-{self.service.update.call_count}"
            reminder.record_change_tag = self.reminder.record_change_tag

        self.service.update.side_effect = update
        self.service.delete.side_effect = lambda reminder: setattr(
            self.reminder, "deleted", True
        )

    def test_complete_mutation_sequence_cleans_up_known_record(self):
        self.configure_success()
        with patch("worker.live_write_test._marker", return_value="IRW-WRITE-TEST-1"):
            result = run_disposable_write_test(
                self.service, self.current_list, self.journal
            )
        self.assertTrue(result["passed"])
        self.service.create.assert_called_once()
        self.assertGreaterEqual(self.service.update.call_count, 4)
        self.service.delete.assert_called_once()
        stages = [call.args[0]["stage"] for call in self.journal.save.call_args_list]
        self.assertEqual(stages[-1], "passed")
        self.assertNotIn("failed", stages)

    def test_previous_unresolved_create_is_not_retried(self):
        self.journal.load.return_value = {
            "schema": 1, "stage": "create_pending", "marker": "existing"
        }
        with self.assertRaisesRegex(LiveWriteTestError, "unresolved"):
            run_disposable_write_test(self.service, self.current_list, self.journal)
        self.service.create.assert_not_called()

    def test_ambiguous_create_does_not_attempt_unidentified_cleanup(self):
        self.service.create.side_effect = TimeoutError("unknown outcome")
        with patch("worker.live_write_test._marker", return_value="IRW-WRITE-TEST-1"):
            with self.assertRaisesRegex(LiveWriteTestError, "cannot be identified"):
                run_disposable_write_test(
                    self.service, self.current_list, self.journal
                )
        self.service.delete.assert_not_called()

    def test_non_conflict_stale_rejection_is_a_failed_gate(self):
        self.configure_success()
        original_update = self.service.update.side_effect
        reject_stale = True

        def update(reminder):
            nonlocal reject_stale
            if reject_stale and reminder.record_change_tag != self.reminder.record_change_tag:
                raise RemindersApiError(
                    "rejected", payload=[{"serverErrorCode": "VALIDATION_ERROR"}]
                )
            return original_update(reminder)

        self.service.update.side_effect = update
        with patch("worker.live_write_test._marker", return_value="IRW-WRITE-TEST-1"):
            with self.assertRaisesRegex(LiveWriteTestError, "record changed identity|failed"):
                run_disposable_write_test(
                    self.service, self.current_list, self.journal
                )
        self.service.delete.assert_called_once()

    def test_cleanup_refuses_a_record_that_lost_its_marker(self):
        self.configure_success()
        original_update = self.service.update.side_effect

        def fail_after_create(reminder):
            if reminder.title.startswith("Edited"):
                self.reminder.title = "not-owned"
                raise OSError("test failure")
            return original_update(reminder)

        self.service.update.side_effect = fail_after_create
        with patch("worker.live_write_test._marker", return_value="IRW-WRITE-TEST-1"):
            with self.assertRaisesRegex(LiveWriteTestError, "cleanup could not be confirmed"):
                run_disposable_write_test(
                    self.service, self.current_list, self.journal
                )
        self.service.delete.assert_not_called()


if __name__ == "__main__":
    unittest.main()
