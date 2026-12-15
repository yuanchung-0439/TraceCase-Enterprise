"""Render one authorized page. Only sanitized text or re-encoded pixels leave the reader."""

import csv
import hashlib
from io import StringIO
import re

from . import dlp, fileguard, office, security
from .inspection import inspect
from .ledger import Rejected
from .media import IMAGES
from .screen import PATTERNS, instruction, normalize


def table_page(masked, ext, page):
    """Split on record boundaries, including quoted newlines. Bound the DOM size."""
    groups = [[]]
    size = 0
    try:
        for row in csv.reader(
            StringIO(masked), delimiter="," if ext == "csv" else "\t", strict=True
        ):
            length = sum(map(len, row)) + len(row)
            if length > 3500 or len(row) > 60:
                return None
            if len(groups[-1]) >= 40 or size + length > 3500:
                groups.append([])
                size = 0
            groups[-1].append(row)
            size += length
    except csv.Error:
        return None
    if page > len(groups):
        raise Rejected("頁碼不存在", 404)
    return dict(
        mode="table", text="", image=None, rows=groups[page - 1], pages=len(groups)
    )


def page_image(name, body, page, policy):
    data = inspect(name, body, page=page)
    if data.get("missing"):
        raise Rejected("頁碼不存在", 404)
    if not data.get("image"):
        return None
    evidence = normalize(data["evidence"])
    masked, fields, _ = dlp.analyze(evidence, policy)
    hits = {
        name
        for name, pattern in PATTERNS.items()
        if re.search(pattern, evidence, re.I | re.ASCII)
    }
    if fields or masked != evidence or hits:
        # Keep physical page numbering when just this page requires protection.
        # Use the masked layer only. OCR may duplicate the same text differently.
        length = data["layer_length"]
        safe = masked[:length] if length else masked.strip()
        if (fields.keys() | hits) & {
            "疑似提示指令",
            "企業機密詞",
            "憑證格式",
            "私密金鑰",
            "薪資欄位",
        }:
            safe = ""
        return dict(
            mode="masked",
            text=safe or "本頁含受限內容，無法顯示。",
            image=None,
            pages=data["pages"],
            notice="本頁已隱藏原版面，可繼續翻頁或切換文字模式。",
        )
    return dict(mode="page", text="", image=data["image"], pages=data["pages"])


def preview(name, body, scan, page, layout, policy, doc, version):
    if page < 1:
        raise Rejected("頁碼不存在", 404)
    ext = name.rsplit(".", 1)[-1].lower()
    clean = (
        scan["level"] in ("L1", "L2")
        and not scan["fields"]
        and not scan.get("displayOnly")
    )
    legacy_image = scan.get("recheckedFrom") and scan.get("detected") in ("L1", "L2")
    if ext in IMAGES and (clean or legacy_image and not scan["fields"]):
        if page != 1:
            raise Rejected("頁碼不存在", 404)
        image = inspect(name, body, thumbnail=True).get("image")
        if not image:
            raise Rejected("無法產生圖片預覽", 422)
        return dict(mode="image", image=image, text="圖片預覽", pages=1)

    notice = None
    if layout and ext in office.PAGED:
        if clean and (ext == "pdf" or office.configured()):
            visual = page_image(name, body, page, policy)
            if visual:
                return visual
            notice = "此頁無法安全顯示原版面，已切換至文字模式。"
        elif not clean:
            notice = "依文件分級與檢測結果，僅提供安全文字。"
        else:
            notice = "未啟用 Office 轉檔，已切換至文字模式。"

    if ext in fileguard.TEXT:
        content = body.decode("utf-8-sig")
    else:
        content = inspect(name, body, extract=True).get("text")
    if not content:
        raise Rejected("無法產生安全預覽，請申請下載原檔", 422)
    if scan.get("displayOnly"):
        masked, fields, _ = dlp.analyze(content, policy)
        if (
            not set(fields) <= {"疑似提示指令", "PERSON"}
            or instruction(normalize(content))
            or hashlib.sha256(masked.encode()).hexdigest() != scan.get("displayDigest")
        ):
            raise Rejected("檢測結果已變更，請重新檢測", 409)
    else:
        masked = security.checked(content, "preview", doc, version, policy)
    if layout and ext in ("csv", "tsv") and len(masked) <= 48000:
        table = table_page(masked, ext, page)
        if table:
            return table
    start = (page - 1) * 3500
    if start >= len(masked):
        raise Rejected("頁碼不存在", 404)
    return dict(
        mode="text",
        text=masked[start : start + 3500],
        image=None,
        page=page,
        pages=(len(masked) + 3499) // 3500,
        notice=notice,
    )
