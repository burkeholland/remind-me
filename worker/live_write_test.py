"""Disposable, identity-checked live mutation test for modern Apple Reminders."""

from __future__ import annotations

from datetime import datetime, timezone
import secrets
from zoneinfo import ZoneInfo

from pyicloud.services.reminders import Reminder, RemindersList, RemindersService
from pyicloud.services.reminders.exceptions import RemindersApiError

from worker.secure_storage import EncryptedStore


class LiveWriteTestError(RuntimeError):
    pass


def _marker() -> str:
    return f"IRW-WRITE-TEST-{secrets.token_hex(8).upper()}"


def _payload_codes(payload: object) -> set[str]:
    codes: set[str] = set()
    if isinstance(payload, dict):
        for key, value in payload.items():
            if key in {"serverErrorCode", "errorCode", "code"} and isinstance(value, str):
                codes.add(value.upper())
            codes.update(_payload_codes(value))
    elif isinstance(payload, list):
        for value in payload:
            codes.update(_payload_codes(value))
    return codes


def _has_conflict(error: RemindersApiError) -> bool:
    codes = _payload_codes(error.payload)
    return bool(codes & {"CONFLICT", "SERVER_RECORD_CHANGED"})


def _is_not_found(error: RemindersApiError) -> bool:
    return "NOT_FOUND" in _payload_codes(error.payload)


def _identity_matches(reminder: Reminder, list_id: str, marker: str) -> bool:
    return (
        reminder.list_id == list_id
        and marker in reminder.title
        and marker in reminder.desc
    )


def _save_stage(
    journal: EncryptedStore,
    *,
    marker: str,
    list_id: str,
    list_title: str,
    stage: str,
    reminder_id: str | None = None,
) -> dict:
    value = {
        "schema": 1,
        "test": "disposable_reminder",
        "marker": marker,
        "list_id": list_id,
        "list_title": list_title,
        "reminder_id": reminder_id,
        "stage": stage,
    }
    journal.save(value)
    return value


def _get_owned(
    service: RemindersService,
    current_list: RemindersList,
    reminder_id: str,
    marker: str,
) -> Reminder:
    reminder = service.get(reminder_id, list_context=current_list)
    if not _identity_matches(reminder, current_list.id, marker):
        raise LiveWriteTestError(
            "The known test record changed identity; refusing any further write."
        )
    return reminder


def _assert_unchanged_delete_read(reminder: Reminder, marker: str) -> None:
    if marker not in reminder.title or marker not in reminder.desc or not reminder.deleted:
        raise LiveWriteTestError(
            "Apple's delete response did not confirm deletion of the disposable record."
        )


def run_disposable_write_test(
    service: RemindersService,
    current_list: RemindersList,
    journal: EncryptedStore,
) -> dict:
    """Exercise ordinary fields and cleanup on one uniquely marked record."""
    saved = journal.load()
    if saved is not None and saved.get("stage") not in {"passed", "cleanup_complete"}:
        raise LiveWriteTestError(
            "A prior disposable test is unresolved. Refusing to create another reminder."
        )
    if saved is not None and saved.get("stage") == "passed":
        journal.clear()

    marker = _marker()
    title = f"Disposable iCloud Reminders Windows test {marker}"
    notes = f"Created only for compatibility validation. Delete if left behind: {marker}"
    timed_due = datetime(2099, 12, 30, 18, 30, tzinfo=ZoneInfo("America/Chicago"))
    _save_stage(
        journal,
        marker=marker,
        list_id=current_list.id,
        list_title=current_list.title,
        stage="create_pending",
    )

    reminder: Reminder | None = None
    try:
        reminder = service.create(
            current_list,
            title,
            desc=notes,
            due_date=timed_due,
            priority=1,
            flagged=True,
        )
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="created",
            reminder_id=reminder.id,
        )

        current = _get_owned(service, current_list, reminder.id, marker)
        expected_due = int(timed_due.timestamp())
        if (
            current.title != title
            or current.desc != notes
            or current.priority != 1
            or not current.flagged
            or current.all_day
            or current.due_date is None
            or int(current.due_date.timestamp()) != expected_due
        ):
            raise LiveWriteTestError("The created reminder did not refetch with expected fields.")

        stale = current.model_copy(deep=True)
        edited_due = datetime(2100, 1, 1, tzinfo=timezone.utc)
        current.title = f"Edited disposable test {marker}"
        current.desc = f"Edited by the compatibility test. {marker}"
        current.priority = 5
        current.flagged = False
        current.all_day = True
        current.due_date = edited_due
        current.time_zone = "UTC"
        service.update(current)
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="edited",
            reminder_id=reminder.id,
        )

        fresh = _get_owned(service, current_list, reminder.id, marker)
        if (
            fresh.title != current.title
            or fresh.desc != current.desc
            or fresh.priority != 5
            or fresh.flagged
            or not fresh.all_day
            or fresh.due_date is None
            or int(fresh.due_date.timestamp()) != int(edited_due.timestamp())
        ):
            raise LiveWriteTestError("The edited reminder did not refetch with expected fields.")

        stale.title = f"Stale disposable edit {marker}"
        try:
            service.update(stale)
        except RemindersApiError as error:
            if not _has_conflict(error):
                raise LiveWriteTestError(
                    "Apple rejected a stale update, but did not report a record conflict."
                ) from error
        else:
            raise LiveWriteTestError("Apple accepted an update with a stale change tag.")
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="conflict_verified",
            reminder_id=reminder.id,
        )

        fresh = _get_owned(service, current_list, reminder.id, marker)
        if fresh.title != current.title or fresh.desc != current.desc:
            raise LiveWriteTestError("The stale edit changed the test record.")
        fresh.completed = True
        service.update(fresh)
        completed = _get_owned(service, current_list, reminder.id, marker)
        if not completed.completed:
            raise LiveWriteTestError("Apple did not persist reminder completion.")
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="completed",
            reminder_id=reminder.id,
        )

        completed.completed = False
        service.update(completed)
        reopened = _get_owned(service, current_list, reminder.id, marker)
        if reopened.completed:
            raise LiveWriteTestError("Apple did not persist reminder reopening.")
        service.delete(reopened)
        try:
            deleted = _get_owned(service, current_list, reminder.id, marker)
        except RemindersApiError as error:
            if not _is_not_found(error):
                raise
        except LookupError:
            pass
        else:
            _assert_unchanged_delete_read(deleted, marker)
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="passed",
            reminder_id=reminder.id,
        )
        return {
            "passed": True,
            "tested": [
                "create", "refetch", "title", "notes", "timed_due",
                "date_only_due", "priority", "flag", "stale_conflict",
                "complete", "reopen", "delete",
            ],
            "reminder_id": reminder.id,
        }
    except BaseException as error:
        if reminder is None:
            raise LiveWriteTestError(
                "Create did not return a record identity. The test journal blocks a retry; "
                "cleanup was not attempted because the created record cannot be identified."
            ) from error
        try:
            latest = _get_owned(service, current_list, reminder.id, marker)
            if not latest.deleted:
                service.delete(latest)
        except BaseException as cleanup_error:
            _save_stage(
                journal,
                marker=marker,
                list_id=current_list.id,
                list_title=current_list.title,
                stage="cleanup_failed",
                reminder_id=reminder.id,
            )
            raise LiveWriteTestError(
                "The write test failed and cleanup could not be confirmed. "
                f"The encrypted journal identifies only the disposable record: {cleanup_error}"
            ) from error
        _save_stage(
            journal,
            marker=marker,
            list_id=current_list.id,
            list_title=current_list.title,
            stage="cleanup_complete",
            reminder_id=reminder.id,
        )
        raise LiveWriteTestError(
            f"The disposable write test failed and its known record was cleaned up: {error}"
        ) from error
