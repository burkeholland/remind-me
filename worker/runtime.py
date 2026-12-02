"""JSON-lines worker runtime for the WinUI application."""

from __future__ import annotations

from datetime import datetime, timezone
import json
import logging
import sys
from typing import Any

from pyicloud import PyiCloudService
from pyicloud.exceptions import (
    PyiCloudAcceptTermsException,
    PyiCloudAccountLockedException,
    PyiCloudConnectionException,
    PyiCloudFailedLoginException,
    PyiCloudPasswordException,
    PyiCloudServiceNotActivatedException,
)
from pyicloud.common.cloudkit import (
    CKErrorItem,
    CKRecord,
    CKZoneChangesZoneReq,
    CKZoneIDReq,
)
from pyicloud.common.cloudkit.models import CKTombstoneRecord
from pyicloud.services.reminders import Reminder, RemindersList
from pyicloud.services.reminders.exceptions import RemindersApiError, RemindersAuthError
from requests import Session
from requests.exceptions import ConnectionError, Timeout

from worker import client_patch
from worker.probe import vault
from worker.reminders_adapter import (
    _throttle_delay, known_personal_lists, personal_lists, read_with_retry, reminders_in_list,
)
from worker.secure_storage import EncryptedStore, account_directory


class RuntimeErrorCategory(RuntimeError):
    def __init__(self, category: str, message: str):
        super().__init__(message)
        self.category = category


class Runtime:
    def __init__(self) -> None:
        self.api: PyiCloudService | None = None
        self.service = None
        self.account: str | None = None
        self.lists: dict[str, RemindersList] = {}
        self.pending_password: tuple[object, str, str, str] | None = None

    @staticmethod
    def _configure_session(session: Session) -> None:
        original_send = session.send

        def send(request, **kwargs):
            if kwargs.get("timeout") is None:
                kwargs["timeout"] = (10, 30)
            return original_send(request, **kwargs)

        session.send = send

    @staticmethod
    def _iso(value: datetime | None) -> str | None:
        if value is None:
            return None
        if value.tzinfo is None:
            value = value.replace(tzinfo=timezone.utc)
        return value.astimezone(timezone.utc).isoformat()

    @classmethod
    def _reminder(cls, value: Reminder) -> dict[str, Any]:
        unsupported = bool(
            value.parent_reminder_id
            or value.recurrence_rule_ids
            or value.attachment_ids
            or value.hashtag_ids
            or value.undecodable_text_fields
        )
        return {
            "id": value.id,
            "list_id": value.list_id,
            "title": value.title,
            "notes": value.desc or "",
            "completed": value.completed,
            "due_utc": cls._iso(value.due_date),
            "all_day": value.all_day,
            "time_zone": value.time_zone,
            "priority": value.priority,
            "flagged": value.flagged,
            "remote_tag": value.record_change_tag,
            "deleted": value.deleted,
            "modified_utc": cls._iso(value.modified),
            "unsupported": unsupported,
        }

    @staticmethod
    def _list(value: RemindersList) -> dict[str, Any]:
        return {
            "id": value.id,
            "title": value.title,
            "color": value.color,
            "count": value.count,
        }

    def authenticate(self, params: dict[str, Any]) -> dict[str, Any]:
        username = str(params.get("username") or "").strip().casefold()
        if not username:
            raise RuntimeErrorCategory("validation", "An Apple account is required.")
        password = params.get("password")
        use_stored = bool(params.get("use_stored_password"))
        remember = bool(params.get("remember_password"))
        if self.api is not None:
            self.api.session.close()
        backend, target = vault(username)
        if use_stored:
            password = backend.get_password(target, username)
            if not password:
                raise RuntimeErrorCategory(
                    "reauthentication", "No remembered password is available."
                )
        if not isinstance(password, str) or not password:
            raise RuntimeErrorCategory("validation", "An Apple password is required.")

        client_patch.install()
        api = PyiCloudService(
            username,
            password,
            cookie_directory=str(account_directory(username)),
            authenticate=False,
            refresh_interval=None,
            with_family=False,
            verify=True,
        )
        self._configure_session(api.session)
        try:
            api.authenticate()
            # pyicloud's requires_2sa is also true for modern 2FA accounts, so check 2FA first.
            if api.requires_2fa:
                if api.security_key_names:
                    raise RuntimeErrorCategory(
                        "reauthentication", "Security-key sign-in is not supported yet."
                    )
                if not api.request_2fa_code():
                    raise RuntimeErrorCategory(
                        "reauthentication", "Apple did not start two-factor verification."
                    )
                self.api = api
                self.account = username
                if remember:
                    self.pending_password = (backend, target, username, password)
                return {
                    "trusted": False,
                    "requires_two_factor": True,
                    "used_stored_password": use_stored,
                    "message": "Enter the new six-digit code sent by Apple.",
                }
            if api.requires_2sa:
                raise RuntimeErrorCategory(
                    "reauthentication", "Legacy two-step sign-in is not supported."
                )
            if not api.is_trusted_session:
                raise RuntimeErrorCategory(
                    "reauthentication", "A trusted iCloud session was not established."
                )
            if remember:
                backend.set_password(target, username, password)
            self.api = api
            self.account = username
            return {
                "trusted": True,
                "requires_two_factor": False,
                "used_stored_password": use_stored,
            }
        except BaseException:
            if api is not self.api:
                api.session.close()
            raise
        finally:
            password = None

    def verify_2fa(self, params: dict[str, Any]) -> dict[str, Any]:
        if self.api is None or self.account is None:
            raise RuntimeErrorCategory("reauthentication", "Sign in before verifying a code.")
        code = str(params.get("code") or "").strip()
        if len(code) != 6 or not code.isascii() or not code.isdigit():
            raise RuntimeErrorCategory("validation", "Enter a six-digit verification code.")
        if not self.api.validate_2fa_code(code) or not self.api.is_trusted_session:
            raise RuntimeErrorCategory(
                "reauthentication", "Apple did not accept the verification code."
            )
        if self.pending_password is not None:
            backend, target, username, password = self.pending_password
            backend.set_password(target, username, password)
            self.pending_password = None
        return {
            "trusted": True,
            "requires_two_factor": False,
            "used_stored_password": False,
        }

    def _require_service(self):
        if self.api is None or self.account is None or not self.api.is_trusted_session:
            raise RuntimeErrorCategory("reauthentication", "Sign in to iCloud again.")
        return self.api.reminders

    def snapshot(self, _params: dict[str, Any]) -> dict[str, Any]:
        service = self._require_service()
        self._load_lists(service)
        reminders: list[dict[str, Any]] = []
        for item in self.lists.values():
            reminders.extend(self._reminder(value) for value in reminders_in_list(service, item))
        return {
            "lists": [self._list(item) for item in self.lists.values()],
            "reminders": reminders,
        }

    def _load_lists(self, service) -> None:
        checkpoint = EncryptedStore(account_directory(self.account) / "discovery.dpapi")
        if checkpoint.load() is not None:
            lists = known_personal_lists(service, checkpoint)
        else:
            lists = personal_lists(service, checkpoint=checkpoint)
            if not all(item.scope == "private" for item in lists):
                raise RuntimeErrorCategory("validation", "Shared lists are not supported.")
        self.lists = {item.id: item for item in lists if item.scope == "private"}

    def sync(self, params: dict[str, Any]) -> dict[str, Any]:
        cursor = params.get("cursor")
        backfill = self._parse_backfill(cursor)
        if backfill is not None:
            return self._continue_backfill(*backfill)
        if not isinstance(cursor, str) or not cursor:
            service = self._require_service()
            self._load_lists(service)
            now = self._current_cursor(service)
            if now is not None:
                return self._start_backfill(service, now)
            # Paging the change feed from the start avoids the burst of record lookups
            # that Apple throttles on a newly trusted session.
            reminders, _deleted, next_cursor, _more = self._read_changes(service, None)
            return {
                "full": True,
                "more": False,
                "cursor": next_cursor,
                "lists": [self._list(item) for item in self.lists.values()],
                "reminders": [
                    item for item in reminders if item.get("list_id") in self.lists
                ],
                "deleted_ids": [],
            }

        service = self._require_service()
        reminders, deleted, next_cursor, _more = self._read_changes(service, cursor)
        return {
            "full": False,
            "more": False,
            "cursor": next_cursor,
            "lists": [],
            "reminders": reminders,
            "deleted_ids": deleted,
        }

    # Apple returns only about 70 reminders per change page, so a large history takes
    # minutes to download. First sync reads the history newest-first in short batches
    # so recent reminders appear right away, then resumes incremental sync from a
    # cursor taken before the backfill started.
    BACKFILL_PREFIX = "backfill1:"
    FIRST_BACKFILL_PAGES = 1
    BACKFILL_PAGES = 8

    @classmethod
    def _parse_backfill(cls, cursor: object) -> tuple[str, str] | None:
        if not isinstance(cursor, str) or not cursor.startswith(cls.BACKFILL_PREFIX):
            return None
        try:
            state = json.loads(cursor[len(cls.BACKFILL_PREFIX):])
            now, position = state["now"], state["position"]
        except (ValueError, TypeError, KeyError):
            return None
        if not isinstance(now, str) or not isinstance(position, str) or not now or not position:
            return None
        return now, position

    @classmethod
    def _backfill_cursor(cls, now: str, position: str) -> str:
        return cls.BACKFILL_PREFIX + json.dumps(
            {"now": now, "position": position}, separators=(",", ":")
        )

    @staticmethod
    def _current_cursor(service) -> str | None:
        token = read_with_retry(lambda: service._raw.current_sync_token(
            zone_id=CKZoneIDReq(zoneName="Reminders", zoneType="REGULAR_CUSTOM_ZONE"),
        ))
        return token if isinstance(token, str) and token else None

    def _backfill_result(
        self, now: str, reminders, deleted, position: str, more: bool, *, full: bool
    ) -> dict[str, Any]:
        if self.lists:
            reminders = [item for item in reminders if item.get("list_id") in self.lists]
        return {
            "full": full,
            "more": more,
            "cursor": self._backfill_cursor(now, position) if more else now,
            "lists": [self._list(item) for item in self.lists.values()] if full else [],
            "reminders": reminders,
            "deleted_ids": deleted,
        }

    def _start_backfill(self, service, now: str) -> dict[str, Any]:
        reminders, deleted, position, more = self._read_changes(
            service, None, reverse=True, max_pages=self.FIRST_BACKFILL_PAGES
        )
        return self._backfill_result(now, reminders, deleted, position, more, full=True)

    def _continue_backfill(self, now: str, position: str) -> dict[str, Any]:
        service = self._require_service()
        try:
            reminders, deleted, position, more = self._read_changes(
                service, position, reverse=True, max_pages=self.BACKFILL_PAGES
            )
        except RemindersApiError:
            # Apple may expire an abandoned backfill position; start over cleanly.
            self._load_lists(service)
            return self._start_backfill(service, self._current_cursor(service) or now)
        return self._backfill_result(now, reminders, deleted, position, more, full=False)

    def _read_changes(
        self,
        service,
        cursor: str | None,
        *,
        reverse: bool = False,
        max_pages: int | None = None,
    ) -> tuple[list[dict[str, Any]], list[str], str, bool]:
        reminders: list[dict[str, Any]] = []
        deleted: list[str] = []
        next_cursor = cursor
        more = True
        pages = 0
        while more and (max_pages is None or pages < max_pages):
            pages += 1
            response = read_with_retry(lambda: service._raw.changes(
                zone_req=CKZoneChangesZoneReq(
                    zoneID={
                        "zoneName": "Reminders",
                        "zoneType": "REGULAR_CUSTOM_ZONE",
                    },
                    desiredRecordTypes=["Reminder"],
                    syncToken=next_cursor,
                    reverse=reverse,
                ),
                results_limit=2000,
            ))
            if len(response.zones) != 1 or response.zones[0].zoneID.zoneName != "Reminders":
                raise RuntimeErrorCategory(
                    "icloud", "Apple did not return the requested Reminders changes."
                )
            zone = response.zones[0]
            for record in zone.records:
                if isinstance(record, CKTombstoneRecord):
                    deleted.append(record.recordName)
                elif isinstance(record, CKErrorItem):
                    raise RuntimeErrorCategory(
                        "icloud", "Apple rejected part of the Reminders change feed."
                    )
                elif isinstance(record, CKRecord) and record.recordType == "Reminder":
                    mapped = service._mapper.record_to_reminder(record)
                    if mapped.deleted:
                        deleted.append(mapped.id)
                    else:
                        reminders.append(self._reminder(mapped))
            if zone.moreComing and (
                not zone.syncToken or zone.syncToken == next_cursor
            ):
                raise RuntimeErrorCategory(
                    "icloud", "Apple repeated a Reminders continuation token."
                )
            next_cursor = zone.syncToken or next_cursor
            more = bool(zone.moreComing)
        if not next_cursor:
            raise RuntimeErrorCategory(
                "icloud", "Apple did not return a Reminders sync token."
            )
        return reminders, deleted, next_cursor, more

    @staticmethod
    def _datetime(value: object) -> datetime | None:
        if value is None:
            return None
        if not isinstance(value, str):
            raise RuntimeErrorCategory("validation", "A due date is invalid.")
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=timezone.utc)
        return parsed

    def _list_for(self, reminder: dict[str, Any]) -> RemindersList:
        list_id = str(reminder.get("list_id") or "")
        if not self.lists or list_id not in self.lists:
            service = self._require_service()
            checkpoint = EncryptedStore(
                account_directory(self.account) / "discovery.dpapi"
            )
            saved = checkpoint.load()
            if saved is not None and isinstance(saved.get("lists"), list):
                for raw in saved["lists"]:
                    try:
                        parsed = RemindersList.model_validate(raw)
                        if parsed.scope == "private" and not parsed.deleted and not parsed.is_group:
                            self.lists[parsed.id] = parsed
                    except Exception:
                        pass
            if list_id not in self.lists:
                self.lists = {
                    item.id: item for item in known_personal_lists(service, checkpoint)
                }
        try:
            return self.lists[list_id]
        except KeyError as error:
            raise RuntimeErrorCategory(
                "validation", "The reminder's Apple list is no longer available."
            ) from error

    @staticmethod
    def _expected(reminder: dict[str, Any], params: dict[str, Any]) -> str:
        expected = params.get("expected_remote_tag") or reminder.get("remote_tag")
        if not isinstance(expected, str) or not expected:
            raise RuntimeErrorCategory(
                "conflict", "The reminder has no remote revision for a conditional update."
            )
        return expected

    def create(self, params: dict[str, Any]) -> dict[str, Any]:
        service = self._require_service()
        reminder = params.get("reminder")
        if not isinstance(reminder, dict):
            raise RuntimeErrorCategory("validation", "A reminder payload is required.")
        current_list = self._list_for(reminder)
        created = service.create(
            current_list,
            str(reminder.get("title") or ""),
            desc=str(reminder.get("notes") or ""),
            due_date=self._datetime(reminder.get("due_utc")),
            priority=int(reminder.get("priority") or 0),
            flagged=bool(reminder.get("flagged")),
            all_day=bool(reminder.get("all_day")),
            time_zone=reminder.get("time_zone"),
        )
        return self._reminder(created)

    def update(self, params: dict[str, Any]) -> dict[str, Any]:
        service = self._require_service()
        value = params.get("reminder")
        if not isinstance(value, dict):
            raise RuntimeErrorCategory("validation", "A reminder payload is required.")
        current_list = self._list_for(value)
        current = service.get(str(value.get("id")), list_context=current_list)
        expected = self._expected(value, params)
        if current.record_change_tag != expected:
            raise RuntimeErrorCategory(
                "conflict", "The remote reminder changed; local changes were not sent."
            )
        if (
            current.parent_reminder_id
            or current.recurrence_rule_ids
            or current.attachment_ids
            or current.hashtag_ids
            or current.undecodable_text_fields
        ):
            raise RuntimeErrorCategory(
                "validation", "This reminder uses fields the first version cannot safely edit."
            )
        current.title = str(value.get("title") or "")
        current.desc = str(value.get("notes") or "")
        current.completed = bool(value.get("completed"))
        current.due_date = self._datetime(value.get("due_utc"))
        current.all_day = bool(value.get("all_day"))
        current.time_zone = value.get("time_zone")
        current.priority = int(value.get("priority") or 0)
        current.flagged = bool(value.get("flagged"))
        service.update(current)
        return self._reminder(current)

    def delete(self, params: dict[str, Any]) -> dict[str, Any] | None:
        service = self._require_service()
        value = params.get("reminder")
        if not isinstance(value, dict):
            raise RuntimeErrorCategory("validation", "A reminder payload is required.")
        current_list = self._list_for(value)
        current = service.get(str(value.get("id")), list_context=current_list)
        expected = self._expected(value, params)
        if current.record_change_tag != expected:
            raise RuntimeErrorCategory(
                "conflict", "The remote reminder changed; deletion was not sent."
            )
        service.delete(current)
        return None

    def forget(self, _params: dict[str, Any]) -> None:
        if self.account is None:
            return None
        backend, target = vault(self.account)
        if backend.get_password(target, self.account) is not None:
            backend.delete_password(target, self.account)
        directory = account_directory(self.account)
        EncryptedStore(directory / "session.dpapi").clear()
        EncryptedStore(directory / "probe.dpapi").clear()
        EncryptedStore(directory / "discovery.dpapi").clear()
        EncryptedStore(directory / "write-test.dpapi").clear()
        self.pending_password = None
        self.lists = {}
        return None

    def dispatch(self, action: str, params: dict[str, Any]) -> object:
        handlers = {
            "authenticate": self.authenticate,
            "verify_2fa": self.verify_2fa,
            "snapshot": self.snapshot,
            "sync": self.sync,
            "create": self.create,
            "update": self.update,
            "delete": self.delete,
            "forget": self.forget,
        }
        try:
            return handlers[action](params)
        except KeyError as error:
            raise RuntimeErrorCategory("validation", "Unknown worker action.") from error

    def close(self) -> None:
        self.pending_password = None
        if self.api is not None:
            self.api.session.close()
            self.api = None


def _error(error: BaseException) -> dict[str, str]:
    if isinstance(error, RuntimeErrorCategory):
        return {"category": error.category, "message": str(error)}
    if isinstance(error, PyiCloudAccountLockedException):
        return {
            "category": "reauthentication",
            "message": "Your Apple account is locked. Unlock it at iforgot.apple.com, then try again.",
        }
    if isinstance(error, PyiCloudAcceptTermsException):
        return {
            "category": "reauthentication",
            "message": "Apple needs you to accept new terms. Sign in at icloud.com once, then try again.",
        }
    if isinstance(error, PyiCloudServiceNotActivatedException):
        return {
            "category": "reauthentication",
            "message": "iCloud isn't fully set up for this account. Sign in at icloud.com once, then try again.",
        }
    if isinstance(error, (PyiCloudFailedLoginException, PyiCloudPasswordException)):
        return {
            "category": "reauthentication",
            "message": "Apple didn't accept that email and password. Check them and try again.",
        }
    if isinstance(error, (PyiCloudConnectionException, ConnectionError, Timeout)):
        return {
            "category": "connection",
            "message": "Cannot reach iCloud. Your cached reminders and queued edits "
            "are safe on this PC. Sync will retry automatically.",
        }
    if _throttle_delay(error) is not None:
        return {
            "category": "connection",
            "message": "Apple is busy right now. Sync will retry automatically.",
        }
    if isinstance(error, RemindersAuthError):
        return {"category": "reauthentication", "message": "Sign in to iCloud again."}
    if isinstance(error, RemindersApiError):
        return {
            "category": "icloud",
            "message": "Apple rejected the reminder operation; no raw response was logged.",
        }
    return {
        "category": "worker",
        "message": f"The iCloud worker stopped in {type(error).__name__}.",
    }


def main() -> int:
    logging.disable(logging.CRITICAL)
    runtime = Runtime()
    for raw_line in sys.stdin:
        line = raw_line.lstrip("\ufeff")
        if not line.strip():
            continue
        try:
            request = json.loads(line)
            request_id = request.get("id")
            if not isinstance(request_id, str):
                continue
            action = request.get("action")
            params = request.get("params")
            if action == "shutdown":
                print(json.dumps({"id": request_id, "ok": True, "data": None}), flush=True)
                break
            if not isinstance(action, str) or not isinstance(params, dict):
                response = {
                    "id": request_id,
                    "ok": False,
                    "error": {"category": "validation", "message": "Invalid worker request."},
                }
            else:
                response = {"id": request_id, "ok": True, "data": runtime.dispatch(action, params)}
        except BaseException as error:
            request_id = locals().get("request_id") if "request_id" in locals() else None
            if not isinstance(request_id, str):
                request_id = "invalid"
            response = {"id": request_id, "ok": False, "error": _error(error)}
        print(json.dumps(response, separators=(",", ":"), ensure_ascii=True), flush=True)
    runtime.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
