"""Turn one page into sanitized text, masked text or re-encoded pixels."""

import csv
from io import StringIO
import re

from . import dlp
from .errors import Rejected
from .inspection import inspect
from .screen import PATTERNS, normalize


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
