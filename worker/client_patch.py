"""Approved, process-local persistence patch for exactly PyiCloud 2026.11.2."""

import hashlib
from http.cookiejar import Cookie
from importlib.metadata import version
import inspect
from pathlib import Path

from pyicloud.cookie_jar import PyiCloudCookieJar
from pyicloud.session import NON_PERSISTED_SESSION_KEYS, PyiCloudSession

from worker.preflight import CLIENT_VERSION
from worker.secure_storage import EncryptedStore, StorageError

_FINGERPRINTS = {
    "_load_session_data": "78b9a92c24ee3f11512057892cdf20ffb2b18933e4f0188481803f8615557d37",
    "_save_session_data": "d59d16c710109b80421776d2327f9212e07a7dac830cffbf5325f682cb37a726",
    "clear_persistence": "4111b718e3b370bcee1fc0a04aabe13333af23fd79137fdecafcffed8bccaca5",
}


class MemoryCookieJar(PyiCloudCookieJar):
    def save(self, *args, **kwargs):
        raise StorageError("Plaintext cookie persistence is disabled.")

    def load(self, *args, **kwargs):
        raise StorageError("Plaintext cookie persistence is disabled.")


def _store(session: PyiCloudSession) -> EncryptedStore:
    return EncryptedStore(Path(session._cookie_directory) / "session.dpapi")


def _load(session: PyiCloudSession) -> None:
    session.cookies = MemoryCookieJar()
    session._data = {}
    payload = _store(session).load()
    if payload is None:
        return
    if (
        payload.get("schema") != 1
        or not isinstance(payload.get("data"), dict)
        or not isinstance(payload.get("cookies"), list)
    ):
        raise StorageError("Stored authentication schema is invalid.")
    try:
        cookies = []
        for item in payload["cookies"]:
            if not isinstance(item, dict):
                raise StorageError("Stored cookie is invalid.")
            cookie = Cookie(**item)
            if not cookie.is_expired():
                cookies.append(cookie)
    except (TypeError, ValueError, KeyError) as error:
        raise StorageError("Stored cookies could not be decoded.") from error
    session._data = {
        key: value
        for key, value in payload["data"].items()
        if key not in NON_PERSISTED_SESSION_KEYS
    }
    for cookie in cookies:
        session.cookies.set_cookie(cookie)


def _save(session: PyiCloudSession) -> None:
    cookies = []
    for cookie in session.cookies:
        if cookie.is_expired():
            continue
        fields = vars(cookie).copy()
        fields["rest"] = fields.pop("_rest")
        cookies.append(fields)
    _store(session).save({
        "schema": 1,
        "data": {
            key: value
            for key, value in dict(session.data).items()
            if key not in NON_PERSISTED_SESSION_KEYS
        },
        "cookies": cookies,
    })


def _clear(session: PyiCloudSession, remove_files: bool = True) -> None:
    session.cookies.clear()
    session._data = {}
    if remove_files:
        _store(session).clear()
    else:
        _save(session)


_REPLACEMENTS = {
    "_load_session_data": _load,
    "_save_session_data": _save,
    "clear_persistence": _clear,
}


def install() -> None:
    if version("pyicloud") != CLIENT_VERSION:
        raise StorageError("Unreviewed client version; authentication is disabled.")
    current = {
        name: getattr(PyiCloudSession, name) for name in _REPLACEMENTS
    }
    if all(current[name] is replacement for name, replacement in _REPLACEMENTS.items()):
        return
    # Verify everything before changing anything, including repeat/partial patches.
    for name, expected in _FINGERPRINTS.items():
        source = inspect.getsource(current[name]).replace("\r\n", "\n")
        if hashlib.sha256(source.encode()).hexdigest() != expected:
            raise StorageError(
                "Client persistence implementation changed; authentication is disabled."
            )
    for name, replacement in _REPLACEMENTS.items():
        setattr(PyiCloudSession, name, replacement)
