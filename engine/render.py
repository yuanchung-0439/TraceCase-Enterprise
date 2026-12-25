"""Draw the final PDF exactly as signers will see it, and list what changed since the version in force."""

from difflib import SequenceMatcher
import io
import json
import re

MAX_PAGES = 100
MAX_CHANGES = 500
MAX_BYTES = 40 * 1024**2
UNREADABLE = "這份 PDF 無法開啟，或設有密碼。"
FORM = "這份 PDF 使用動態表單（XFA），無法固定內容。請另存為一般 PDF。"
LOCKED = "這份 PDF 的簽章不允許再加入內容，無法加上公司簽章。"
BROKEN = "這份 PDF 原有的簽章已經失效，簽署後可能被改過。請改用原始檔案。"
UNSEALABLE = "這份 PDF 的結構無法加入簽章。請重新匯出後再上傳。"


def failed(notice):
    return dict(pages=0, signatures=0, changes=None, notice=notice)


def run(args, inside, out):
    import pypdfium2 as pdfium
    from pyhanko.pdf_utils.misc import PdfError
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.fields import MDPPerm
    from pyhanko.sign.general import SigningError
    from pyhanko.sign.validation.errors import SignatureValidationError

    from . import seal, verify

    body = (inside / "final").read_bytes()
    if len(body) > MAX_BYTES:
        return failed("定稿超過 40 MB，請縮小檔案後再送審。")
    try:
        reader = PdfFileReader(io.BytesIO(body), strict=False)
        if reader.encrypted:
            return failed(UNREADABLE)
        if "/AcroForm" in reader.root and "/XFA" in reader.root["/AcroForm"]:
            return failed(FORM)
        signatures = reader.embedded_signatures
        doc = pdfium.PdfDocument(body)
    except (PdfError, pdfium.PdfiumError, ValueError, TypeError, KeyError):
        return failed(UNREADABLE)
    if not 1 <= len(doc) <= MAX_PAGES:
        return failed(f"定稿超過 {MAX_PAGES} 頁，無法完整顯示給簽核人。")
    if any(s.docmdp_level == MDPPerm.NO_CHANGES for s in signatures):
        return failed(LOCKED)
    # Fails now rather than after everybody has approved.
    try:
        if not all(verify.untouched(verify.check(s)) for s in signatures):
            return failed(BROKEN)
    except (PdfError, SignatureValidationError, ValueError):
        return failed(BROKEN)
    try:
        seal.prepare(body, seal.REHEARSAL)
    except (PdfError, SigningError, ValueError, TypeError, KeyError):
        return failed(UNSEALABLE)

    doc.init_forms()  # Filled-in fields are part of what people approve.
    for number in range(len(doc)):
        page = doc[number]
        scale = min(4, 1800 / max(page.get_size()))
        image = page.render(scale=scale).to_pil().convert("RGB")
        image.save(out / f"page-{number + 1}.webp", format="WEBP", quality=88)
    changes = None
    if (inside / "previous").exists():
        with pdfium.PdfDocument((inside / "previous").read_bytes()) as before:
            found = compare(paragraphs(before), paragraphs(doc))
        changes = len(found)
        body_ = dict(changes=found[:MAX_CHANGES], truncated=changes > MAX_CHANGES)
        (out / "diff.json").write_text(json.dumps(body_, ensure_ascii=False))
    (out / "rendition.pdf").write_bytes(body)
    return dict(
        pages=len(doc), signatures=len(signatures), changes=changes, notice=None
    )


def paragraphs(doc):
    """Sentences with their page. Line breaks move whenever text is edited, so they do not count."""
    found = []
    for number in range(len(doc)):
        lines = doc[number].get_textpage().get_text_bounded().splitlines()
        longest = max(map(len, lines), default=0)
        text = ""
        for line in lines:
            line = re.sub(r"\s+", " ", line).strip()
            # Chinese continues without a space, other languages need one.
            glue = " " if text[-1:].isascii() and line[:1].isascii() and text else ""
            text += glue + line
            # A short line is a heading, a table cell or the end of a paragraph.
            if len(line) < longest * 0.7:
                text += "\n"
        for part in re.split(r"(?<=[。；！？])|(?<=[.;!?])\s|\n", text):
            if part.strip():
                found.append((number + 1, part.strip()))
    return found


def compare(old, new):
    changes = []
    matcher = SequenceMatcher(None, [t for _, t in old], [t for _, t in new], False)
    for tag, a, b, c, d in matcher.get_opcodes():
        if tag == "equal":
            continue
        for i in range(max(b - a, d - c)):
            before = old[a + i] if a + i < b else None
            after = new[c + i] if c + i < d else None
            changes.append(
                dict(
                    page=(after or before)[0],
                    parts=parts(before[1] if before else "", after[1] if after else ""),
                )
            )
    return changes


def parts(old, new):
    """Whole words for alphabets, single characters for Chinese."""
    a, b = (re.findall(r"[A-Za-z0-9]+|.", t) for t in (old, new))
    matcher = SequenceMatcher(None, a, b, False)
    if matcher.ratio() < 0.3:
        pieces = [("removed", old), ("added", new)]
    else:
        pieces = []
        for tag, i, j, k, m in matcher.get_opcodes():
            if tag == "equal":
                pieces.append(("same", "".join(a[i:j])))
            else:
                pieces += [("removed", "".join(a[i:j])), ("added", "".join(b[k:m]))]
    return [dict(kind=kind, text=text) for kind, text in pieces if text]
