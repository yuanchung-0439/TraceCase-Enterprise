"""Normalize exported records without interpreting executable data."""

import csv
import io
import json
from datetime import datetime, timezone
from pathlib import Path

from defusedxml.ElementTree import fromstring
from defusedxml.common import DefusedXmlException
from xml.etree.ElementTree import ParseError

KINDS = (
    "gateway",
    "login",
    "process",
    "access",
    "create",
    "modify",
    "rename",
    "delete",
    "restore",
)
MAX_ROWS = 5000
MAX_BYTES = 5 * 1024 * 1024


def timestamp(value):
    dt = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if dt.tzinfo is None:
        raise ValueError("時間必須含時區")
    return (
        dt.astimezone(timezone.utc)
        .isoformat(timespec="microseconds")
        .replace("+00:00", "Z")
    )


def windows(data):
    try:
        root = fromstring(data, forbid_dtd=True)
    except (ParseError, DefusedXmlException, LookupError) as exc:
        raise ValueError("XML 不完整或含不允許的宣告") from exc
    nodes = [root] if root.tag.split("}")[-1] == "Event" else root.findall("./{*}Event")
    for i, event in enumerate(nodes, 1):
        system = event.find("./{*}System")
        if system is None:
            raise ValueError(f"事件 {i} 缺少 System")
        code = system.findtext("./{*}EventID")
        provider = system.find("./{*}Provider")
        if (
            code not in ("4624", "4688", "4663")
            or provider is None
            or provider.get("Name") != "Microsoft-Windows-Security-Auditing"
        ):
            yield i, None
            continue
        fields = {
            n.get("Name"): n.text or "" for n in event.findall("./{*}EventData/{*}Data")
        }
        time = system.find("./{*}TimeCreated")
        prefix = "Target" if code == "4624" else "Subject"
        domain = fields.get(prefix + "DomainName", "")
        user = fields.get(prefix + "UserName", "")
        yield (
            i,
            dict(
                at=time.get("SystemTime", "") if time is not None else "",
                host=system.findtext("./{*}Computer") or "",
                user=domain + "\\" + user if user and domain else user,
                kind={"4624": "login", "4688": "process", "4663": "access"}[code],
                process=fields.get(
                    "NewProcessName" if code == "4688" else "ProcessName", ""
                ),
                path=fields.get("ObjectName", ""),
                code=code,
                record=system.findtext("./{*}EventRecordID") or "",
                pid=fields.get("NewProcessId" if code == "4688" else "ProcessId", ""),
                parent=fields.get("ParentProcessName", "") if code == "4688" else "",
            ),
        )


def records(name, data):
    suffix = Path(name).suffix.lower()
    if suffix == ".xml":
        yield from windows(data)
        return
    text = data.decode("utf-8-sig")
    if suffix == ".csv":
        reader = csv.DictReader(io.StringIO(text, newline=""), strict=True)
        if len(set(reader.fieldnames or [])) != len(reader.fieldnames or []):
            raise ValueError("CSV 欄名重複")
        for row in reader:
            if None in row:
                raise ValueError(f"第 {reader.line_num} 行欄位過多")
            yield reader.line_num, row
    elif suffix == ".jsonl":
        for i, line in enumerate(text.splitlines(), 1):
            if line.strip():
                try:
                    row = json.loads(line)
                except json.JSONDecodeError as exc:
                    raise ValueError(f"第 {i} 行 JSON 格式錯誤") from exc
                if not isinstance(row, dict):
                    raise ValueError(f"第 {i} 行必須是物件")
                yield i, row
    else:
        raise ValueError("僅接受 .csv、.jsonl 或 .xml")


def parse(name, data):
    if not 0 < len(data) <= MAX_BYTES:
        raise ValueError("檔案須為 1 byte 至 5 MiB")
    events, skipped = [], 0
    for line, row in records(name, data):
        if row is None:
            skipped += 1
            continue
        item = {"line": line}
        for key in (
            "at",
            "kind",
            "host",
            "user",
            "process",
            "path",
            "pid",
            "parent",
            "code",
            "record",
            "bytes",
            "reason",
        ):
            value = row.get(key, "")
            if (
                not isinstance(value, str)
                or len(value) > 512
                or any(ord(c) < 32 or 0xD800 <= ord(c) <= 0xDFFF for c in value)
            ):
                raise ValueError(f"第 {line} 筆 {key} 須為 512 字以內的文字")
            item[key] = value.strip()
        if not item["host"] or item["kind"] not in KINDS:
            raise ValueError(f"第 {line} 筆缺少主機或事件類型錯誤")
        try:
            item["at"] = timestamp(item["at"])
        except (ValueError, OverflowError) as exc:
            raise ValueError(f"第 {line} 筆時間須為含時區的 ISO 8601") from exc
        if item["kind"] not in ("login", "process") and not item["path"]:
            raise ValueError(f"第 {line} 筆缺少 path")
        events.append(item)
        if len(events) > MAX_ROWS:
            raise ValueError("單一來源最多 5,000 筆事件")
    if not events:
        raise ValueError("未找到支援的事件")
    return events, skipped
