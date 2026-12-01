"""Pinned, resumable initial discovery of private Reminders lists."""

from collections.abc import Callable

from pydantic import ValidationError
from pyicloud.common.cloudkit import (
    CKErrorItem, CKRecord, CKZoneChangesZoneReq, CKZoneID, CKZoneIDReq,
)
from pyicloud.common.cloudkit.models import CKTombstoneRecord
from pyicloud.services.reminders import Reminder, RemindersList, RemindersService

from worker.secure_storage import EncryptedStore


class SnapshotError(RuntimeError):
    pass


def known_personal_lists(
    service: RemindersService, checkpoint: EncryptedStore
) -> list[RemindersList]:
    saved = checkpoint.load()
    if saved is None or saved.get("schema") != 1 or saved.get("complete") is not True:
        raise SnapshotError("A completed list-discovery inventory is required.")
    try:
        known = [RemindersList.model_validate(item) for item in saved["lists"]]
    except (ValidationError, TypeError, KeyError) as error:
        raise SnapshotError("Stored list inventory is invalid.") from error
    result = []
    for item in known:
        if item.scope != "private":
            raise SnapshotError("The cached inventory contains an unsupported shared list.")
        response = service._raw.lookup(
            record_names=[item.id],
            zone_id=CKZoneIDReq(
                zoneName=item.zone_name, zoneType="REGULAR_CUSTOM_ZONE",
                ownerRecordName=item.zone_owner,
            ),
        )
        if (
            len(response.records) != 1
            or not isinstance(response.records[0], CKRecord)
            or response.records[0].recordName != item.id
            or response.records[0].recordType != "List"
        ):
            raise SnapshotError("A known list could not be refreshed; discovery must be repeated.")
        current = service._mapper.record_to_list(response.records[0])
        if not current.deleted and not current.is_group:
            result.append(current)
    return result


def reminders_in_list(
    service: RemindersService,
    current: RemindersList,
    *,
    progress: Callable[[int, int], None] | None = None,
) -> list[Reminder]:
    if current.scope != "private":
        raise SnapshotError("Shared-list reads are not supported by this adapter.")
    if current.count and not current.reminder_ids:
        raise SnapshotError("List membership is missing; refusing an empty snapshot.")
    names = list(dict.fromkeys(
        value if value.startswith("Reminder/") else f"Reminder/{value}"
        for value in current.reminder_ids
    ))
    result = []
    for offset in range(0, len(names), 100):
        batch = names[offset:offset + 100]
        response = service._raw.lookup(
            record_names=batch,
            zone_id=CKZoneIDReq(
                zoneName=current.zone_name, zoneType="REGULAR_CUSTOM_ZONE",
                ownerRecordName=current.zone_owner,
            ),
        )
        if len(response.records) != len(batch):
            raise SnapshotError("Apple returned an incomplete reminder lookup batch.")
        returned = set()
        for record in response.records:
            if (
                not isinstance(record, CKRecord)
                or record.recordType != "Reminder"
                or record.recordName not in batch
                or record.recordName in returned
            ):
                raise SnapshotError("A reminder lookup failed; no complete snapshot is recorded.")
            returned.add(record.recordName)
            item = service._mapper.record_to_reminder(record)
            if item.list_id != current.id:
                raise SnapshotError("List membership changed during the read; refresh is required.")
            if not item.deleted:
                result.append(item)
        if progress is not None:
            progress(min(offset + len(batch), len(names)), len(names))
    return result


def personal_lists(
    service: RemindersService,
    *,
    checkpoint: EncryptedStore | None = None,
    progress: Callable[[int, int], None] | None = None,
) -> list[RemindersList]:
    token = None
    result: dict[str, RemindersList] = {}
    page_number = 0
    saved = checkpoint.load() if checkpoint is not None else None
    if saved is not None and not saved.get("complete"):
        if (
            saved.get("schema") != 1
            or not isinstance(saved.get("token"), str)
            or not isinstance(saved.get("lists"), list)
            or not isinstance(saved.get("pages"), int)
        ):
            raise SnapshotError("List discovery checkpoint is invalid.")
        try:
            result = {
                item.id: item
                for value in saved["lists"]
                for item in [RemindersList.model_validate(value)]
            }
        except ValidationError as error:
            raise SnapshotError("Saved list discovery data is invalid.") from error
        token = saved["token"]
        page_number = saved["pages"]
    seen_tokens = {token} if token else set()
    while True:
        # List is not queryable on this account. Read latest-first with the
        # client's typed change API; filtered empty pages still advance.
        response = service._raw.changes(
            zone_req=CKZoneChangesZoneReq(
                zoneID=CKZoneID(
                    zoneName="Reminders", zoneType="REGULAR_CUSTOM_ZONE"
                ),
                desiredRecordTypes=["List"],
                desiredKeys=["Name", "Color", "Count", "Deleted", "IsGroup"],
                syncToken=token,
                reverse=True,
            ),
            results_limit=2000,
        )
        if len(response.zones) != 1:
            raise SnapshotError("Apple did not return the requested Reminders zone.")
        zone = response.zones[0]
        if zone.zoneID.zoneName != "Reminders":
            raise SnapshotError("Apple returned an unexpected Reminders zone.")
        if zone.moreComing and (not zone.syncToken or zone.syncToken in seen_tokens):
            raise SnapshotError("Apple repeated a list-discovery continuation token.")
        for record in zone.records:
            if isinstance(record, CKErrorItem):
                raise SnapshotError("Apple rejected a list record; discovery is incomplete.")
            if isinstance(record, CKTombstoneRecord):
                result.pop(record.recordName, None)
                continue
            if not isinstance(record, CKRecord) or record.recordType != "List":
                raise SnapshotError("Apple returned an unexpected list record.")
            item = service._mapper.record_to_list(record)
            if not item.deleted and not item.is_group:
                result[item.id] = item
            else:
                result.pop(item.id, None)
        page_number += 1
        token = zone.syncToken
        seen_tokens.add(token)
        if checkpoint is not None:
            checkpoint.save({
                "schema": 1,
                "complete": not bool(zone.moreComing),
                "token": token,
                "pages": page_number,
                "lists": [item.model_dump(mode="json") for item in result.values()],
            })
        if progress is not None:
            progress(page_number, len(result))
        if not zone.moreComing:
            return list(result.values())
