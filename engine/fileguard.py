"""Bounded file identification and local clamd transport."""

import os
import io
from zipfile import ZipFile, BadZipFile
import socket
import struct
import subprocess
import shutil


def antivirus(body, large=False):
    """A large file gets more time, and is "large" when clamd gave up on part of it."""
    path = os.getenv("TRACECASE_CLAMD_SOCKET")
    if not path:
        return "off"
    with socket.socket(socket.AF_UNIX) as conn:
        conn.settimeout(600 if large else 12)
        conn.connect(path)
        conn.sendall(b"zINSTREAM\0")
        chunks = (
            iter(lambda: body.read(65536), b"")
            if hasattr(body, "read")
            else (body[i : i + 65536] for i in range(0, len(body), 65536))
        )
        for chunk in chunks:
            conn.sendall(struct.pack("!I", len(chunk)) + chunk)
        conn.sendall(b"\0" * 4)
        data = b""
        while b"\0" not in data and len(data) < 4096:
            piece = conn.recv(1024)
            if not piece:
                break
            data += piece
    if data == b"stream: OK\0":
        return "clean"
    if large and data.startswith(b"stream: Heuristics.Limits.Exceeded"):
        return "large"
    if data.startswith(b"stream: ") and data.endswith(b" FOUND\0"):
        return "infected"
    raise OSError("無法確認掃描結果")


def preflight():
    langs = (
        subprocess.check_output(["tesseract", "--list-langs"], timeout=5)
        .decode()
        .split()
    )
    if (
        not shutil.which("file")
        or not {"chi_tra", "eng"} <= set(langs)
        or antivirus(b"health") != "clean"
    ):
        raise ValueError("需要 libmagic、繁中與英文 OCR 及 ClamAV")


TEXT = {"csv", "txt", "md", "tsv", "json", "xml", "log"}
ODF = {"odt": "text", "ods": "spreadsheet", "odp": "presentation"}


def validate_office(body, ext):
    if ext in ODF:
        try:
            with ZipFile(io.BytesIO(body)) as archive:
                entries = archive.infolist()
                if (
                    len(entries) > 512
                    or sum(i.file_size for i in entries) > 16 * 1024**2
                    or any(
                        i.filename.lower().startswith(("basic/", "scripts/", "object "))
                        for i in entries
                    )
                    or "content.xml" not in archive.namelist()
                    or archive.read("mimetype")
                    != ("application/vnd.oasis.opendocument." + ODF[ext]).encode()
                ):
                    raise ValueError()
        except (BadZipFile, KeyError) as exc:
            raise ValueError() from exc
    elif ext == "rtf":
        if not body.startswith(b"{\\rtf") or b"\\object" in body.lower():
            raise ValueError()
    elif not body.startswith(bytes.fromhex("d0cf11e0a1b11ae1")) or any(
        marker.encode("utf-16le") in body
        for marker in ("VBA", "Macros", "ObjectPool", "EncryptedPackage")
    ):
        raise ValueError()


def identify(body, ext):
    mime, _, charset = (
        subprocess.check_output(
            ["file", "-b", "--mime", "-"], input=body[:262144], timeout=3
        )
        .decode()
        .strip()
        .partition("; charset=")
    )
    # A long text that begins with a character like 預 looks like a DOS program to file(1). No program is valid UTF-8.
    if mime == "application/x-dosexec" and charset == "utf-8":
        mime = "text/plain"
    from .media import IMAGES
    from .office import LEGACY

    if ext in IMAGES:
        if not mime.startswith("image/"):
            raise ValueError()
    elif ext in LEGACY:
        validate_office(body, ext)
    elif ext in TEXT or ext == "musicxml":
        if not (
            # Other names file(1) has for plain text: a saved e-mail, SVG markup, JSON lines.
            mime.startswith(("text/", "message/"))
            or mime
            in (
                "application/json",
                "application/x-ndjson",
                "application/xml",
                "image/svg+xml",
            )
            or len(body) < 4
        ):
            raise ValueError()
    elif ext == "pdf":
        if mime != "application/pdf" or not body.startswith(b"%PDF-"):
            raise ValueError()
    elif ext in ("docx", "xlsx", "pptx"):
        # macOS file(1) reports some valid OOXML packages as generic binary.
        if mime == "application/octet-stream" and body.startswith(b"PK\x03\x04"):
            with ZipFile(io.BytesIO(body)) as archive:
                if "[Content_Types].xml" in archive.namelist():
                    mime = "application/zip"
        if mime not in (
            "application/zip",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ) or not body.startswith(b"PK\x03\x04"):
            raise ValueError()
    else:
        raise ValueError()
    return mime
