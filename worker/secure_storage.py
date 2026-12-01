"""User-bound Windows DPAPI storage; plaintext never reaches a file."""

import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import tempfile


class StorageError(RuntimeError):
    pass


class _Blob(ctypes.Structure):
    _fields_ = [
        ("size", wintypes.DWORD),
        ("data", ctypes.POINTER(ctypes.c_ubyte)),
    ]


def _blob(value: bytes) -> tuple[_Blob, ctypes.Array]:
    buffer = ctypes.create_string_buffer(value, max(1, len(value)))
    return _Blob(len(value), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_ubyte))), buffer


def _crypt(value: bytes, *, decrypt: bool) -> bytes:
    if os.name != "nt":
        raise StorageError("Authentication storage requires Windows DPAPI.")
    crypt32 = ctypes.WinDLL("crypt32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p
    protect = crypt32.CryptProtectData
    protect.argtypes = [
        ctypes.POINTER(_Blob), wintypes.LPCWSTR, ctypes.POINTER(_Blob),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(_Blob),
    ]
    protect.restype = wintypes.BOOL
    unprotect = crypt32.CryptUnprotectData
    unprotect.argtypes = [
        ctypes.POINTER(_Blob), ctypes.c_void_p, ctypes.POINTER(_Blob),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(_Blob),
    ]
    unprotect.restype = wintypes.BOOL
    source, source_buffer = _blob(value)
    entropy, entropy_buffer = _blob(b"iCloudRemindersWindows/session/v1")
    output = _Blob()
    # Keep both input buffers alive through the native call.
    _ = source_buffer, entropy_buffer
    operation = unprotect if decrypt else protect
    ok = operation(
        ctypes.byref(source), None, ctypes.byref(entropy),
        None, None, 1, ctypes.byref(output),  # CRYPTPROTECT_UI_FORBIDDEN
    )
    if not ok:
        raise StorageError(
            f"Windows DPAPI failed (error {ctypes.get_last_error()}); "
            "authentication state was not loaded or saved."
        )
    try:
        return ctypes.string_at(output.data, output.size)
    finally:
        kernel32.LocalFree(ctypes.cast(output.data, ctypes.c_void_p))


def account_key(account: str) -> str:
    normalized = account.strip().casefold()
    if not normalized:
        raise ValueError("An Apple account is required.")
    return hashlib.sha256(normalized.encode("utf-8")).hexdigest()


def account_directory(account: str) -> Path:
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        raise StorageError("LOCALAPPDATA is not configured.")
    return Path(local) / "iCloudRemindersWindows" / "accounts" / account_key(account)


class EncryptedStore:
    MAGIC = b"IRW-DPAPI-1\0"
    MAX_BYTES = 16 * 1024 * 1024

    def __init__(self, path: Path):
        self.path = path

    def load(self) -> dict | None:
        try:
            with self.path.open("rb") as stream:
                encoded = stream.read(self.MAX_BYTES + 1)
        except FileNotFoundError:
            return None
        if len(encoded) > self.MAX_BYTES or not encoded.startswith(self.MAGIC):
            raise StorageError("Unrecognized authentication file; refusing to load it.")
        try:
            value = json.loads(_crypt(encoded[len(self.MAGIC):], decrypt=True))
        except (UnicodeDecodeError, json.JSONDecodeError) as error:
            raise StorageError("Decrypted authentication data is invalid.") from error
        if not isinstance(value, dict):
            raise StorageError("Decrypted authentication data must be an object.")
        return value

    def save(self, value: dict) -> None:
        plaintext = json.dumps(value, ensure_ascii=True).encode("utf-8")
        if len(plaintext) > self.MAX_BYTES // 2:
            raise StorageError("Authentication state exceeds the storage limit.")
        encrypted = self.MAGIC + _crypt(plaintext, decrypt=False)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        descriptor, name = tempfile.mkstemp(
            prefix="auth-", suffix=".dpapi.tmp", dir=self.path.parent
        )
        temporary = Path(name)
        try:
            with os.fdopen(descriptor, "wb") as stream:
                stream.write(encrypted)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, self.path)
        finally:
            temporary.unlink(missing_ok=True)

    def clear(self) -> None:
        self.path.unlink(missing_ok=True)
