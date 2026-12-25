"""Turn one page into sanitized text, masked text or re-encoded pixels."""

import csv
import hashlib
from io import StringIO
import re

from . import dlp, fileguard, office
from .errors import Rejected, Unavailable
from .inspection import inspect
from .media import IMAGES
from .screen import PATTERNS, SECRETS, instruction, normalize

TEXT_LIMIT = 48000
MAX_PAGES = 100
TOO_LONG = "文件內容過長，無法產生預覽。"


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
            search=safe,
            text=safe or "本頁含受限內容，無法顯示。",
            image=None,
            pages=data["pages"],
            notice="本頁已隱藏原版面，可繼續翻頁或切換文字模式。",
        )
    # The text layer is exact. Recognized words only help where most of the page is a picture.
    layer = data["layer_length"]
    return dict(
        mode="page",
        text="",
        image=data["image"],
        pages=data["pages"],
        search=evidence[:layer] if layer * 2 >= len(evidence) - layer else evidence,
    )


def part(mode, text="", rows=None, image=None, notice=None, search=""):
    """Search holds the words this page shows and never more, because people find the document by them."""
    return dict(
        mode=mode, text=text, rows=rows, image=image, notice=notice, search=search
    )


def table_part(rows):
    return part("table", rows=rows, search="\n".join("\t".join(row) for row in rows))


def picture_words(name, body, policy):
    text = inspect(name, body, extract=True).get("text") or ""
    try:
        masked, fields, _ = dlp.analyze(text, policy)
    except Rejected as error:
        if error.status == 503:
            raise Unavailable("detectors") from None
        return ""
    return "" if fields else masked


def pages(name, body, scan, policy, notice):
    """Yield every page once. Explain through notice() when some or all are missing."""
    ext = name.rsplit(".", 1)[-1].lower()
    if scan["level"] == "L5":
        return notice("極機密文件不提供預覽。")
    clean = (
        scan["level"] in ("L1", "L2") and not scan["fields"] and not scan["displayOnly"]
    )
    if clean and ext in IMAGES:
        image = inspect(name, body, thumbnail=True).get("image")
        if image:
            yield part("image", image=image, search=picture_words(name, body, policy))
        else:
            notice("無法產生圖片預覽。")
        return
    if clean and ext in office.PAGED:
        shown = False
        for page in layout(ext, body, policy):
            shown = True
            yield page
        if shown:
            return
        notice("無法顯示原版面，已改用文字模式。")

    if ext in fileguard.TEXT:
        text = body.decode("utf-8-sig")
    else:
        text = inspect(name, body, extract=True).get("text")
    if not text:
        return notice("無法產生預覽。")
    if len(normalize(text)) > TEXT_LIMIT:
        return notice(TOO_LONG)
    try:
        masked, fields, _ = dlp.analyze(text, policy)
    except Rejected as error:
        if error.status == 503:
            raise Unavailable("detectors") from None
        return notice(TOO_LONG)
    if scan["displayOnly"]:
        safe = (
            set(fields) <= {"疑似提示指令", "PERSON"}
            and not instruction(normalize(text))
            and hashlib.sha256(masked.encode()).hexdigest() == scan["displayDigest"]
        )
    else:
        safe = not fields.keys() & (SECRETS | {"疑似提示指令", "企業機密詞"})
    if not safe:
        return notice("內容受限制，不提供預覽。")
    if ext in ("csv", "tsv") and (first := table_page(masked, ext, 1)):
        yield table_part(first["rows"])
        if first["pages"] > MAX_PAGES:
            notice(f"表格過長，只顯示前 {MAX_PAGES} 頁。")
        for number in range(2, min(first["pages"], MAX_PAGES) + 1):
            yield table_part(table_page(masked, ext, number)["rows"])
        return
    for start in range(0, len(masked), 3500):
        # A little of the next page, so a phrase across the two can be found.
        yield part(
            "text",
            masked[start : start + 3500],
            search=masked[start : start + 3530],
        )


def layout(ext, body, policy):
    """Convert once, then render page by page. Stops early when the first page fails."""
    if ext != "pdf":
        if not office.configured():
            return
        try:
            body = office.request(ext, body)
        except ValueError:
            return office.check()
    number, total = 1, 1
    while number <= total:
        page = page_image("page.pdf", body, number, policy)
        if page is None and number == 1:
            return
        if page is None:
            yield part("masked", "此頁無法安全顯示。")
        else:
            total = page["pages"]
            yield part(
                page["mode"],
                page["text"],
                None,
                page["image"],
                page.get("notice"),
                page["search"],
            )
        number += 1
