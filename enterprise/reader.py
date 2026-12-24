"""Render one authorized page. Only sanitized text or re-encoded pixels leave the reader."""

import hashlib

from engine import dlp, fileguard, office
from engine.errors import Rejected
from engine.inspection import inspect
from engine.media import IMAGES
from engine.preview import page_image, table_page
from engine.screen import instruction, normalize
from . import security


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
                visual.pop("search", None)  # Only the new platform searches by content.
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
