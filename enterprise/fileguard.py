"""Bounded file identification and local clamd transport."""

import os
import socket
import struct
import subprocess
import shutil


def antivirus(body):
    path = os.getenv("TRACECASE_CLAMD_SOCKET")
    if not path:
        return "off"
    with socket.socket(socket.AF_UNIX) as conn:
        conn.settimeout(12)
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


def identify(body, ext):
    mime = (
        subprocess.check_output(
            ["file", "-b", "--mime-type", "-"], input=body[:262144], timeout=3
        )
        .decode()
        .strip()
    )
    from .media import IMAGES

    if ext in IMAGES:
        if not mime.startswith("image/"):
            raise ValueError()
    elif ext in ("csv", "txt", "md", "musicxml"):
        if not (
            mime.startswith("text/")
            or mime in ("application/json", "application/xml")
            or len(body) < 4
        ):
            raise ValueError()
    elif ext == "pdf":
        if mime != "application/pdf" or not body.startswith(b"%PDF-"):
            raise ValueError()
    elif ext in ("docx", "xlsx", "pptx"):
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
