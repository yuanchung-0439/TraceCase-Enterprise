"""Bounded text inspection. Extracted text is ephemeral and never part of the scan record."""

import io
import hashlib
import os
from .fileguard import identify, TEXT
from . import office
import json
import re
import subprocess
import sys
from zipfile import ZipFile

from .screen import PATTERNS, instruction, normalize, pay

# The exit code for content that is not what the file extension claims.
MISMATCH = 3
TABLES = {"csv", "tsv", "xlsx", "xls", "ods"}
# The method for a picture or chart in the text, whose words nobody has read.
UNREAD = "圖片未讀取"


def pages(payload, ext):
    from . import media

    if ext in media.IMAGES:
        yield media.IMAGES[ext] + " · OCR", media.image_text(payload, ext)
    elif ext == "musicxml":
        yield "MusicXML", media.score_text(payload)
    elif ext == "pptx":
        yield from media.slides(payload)
    elif ext in office.LEGACY:
        for method, text in pages(office.request(ext, payload), "pdf"):
            yield (
                method if method in ("OCR", UNREAD) else ext.upper() + " · PDF"
            ), text
    elif ext in TEXT:
        text = payload.decode("utf-8-sig")
        if "\0" in text:
            raise ValueError()
        yield "UTF-8", text
    elif ext == "docx":
        from defusedxml import ElementTree
        from zipfile import BadZipFile

        with ZipFile(io.BytesIO(payload)) as archive:
            names = archive.namelist()
            if (
                len(names) > 512
                or sum(i.file_size for i in archive.infolist()) > 16 * 1024**2
                or "word/document.xml" not in names
                or any(n.lower().endswith(".bin") for n in names)
            ):
                raise BadZipFile()
            for name in names:
                if name.startswith("word/") and name.endswith(".xml"):
                    root = ElementTree.fromstring(archive.read(name))
                    for para in root.iter(
                        "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}p"
                    ):
                        yield "DOCX", "".join(para.itertext())
            # Logos belong to the headers, which have a list of their own.
            links = "word/_rels/document.xml.rels"
            if links in names and re.search(rb"media/|charts/", archive.read(links)):
                yield UNREAD, ""
    elif ext == "xlsx":
        import openpyxl

        with ZipFile(io.BytesIO(payload)) as archive:
            if (
                len(archive.infolist()) > 512
                or sum(i.file_size for i in archive.infolist()) > 16 * 1024**2
            ):
                raise ValueError()
        book = openpyxl.load_workbook(
            io.BytesIO(payload), read_only=True, keep_links=False
        )
        count = 0
        for sheet in book.worksheets:
            sheet.reset_dimensions()
            for row in sheet.iter_rows(values_only=True):
                count += len(row) + 1
                if count > 150000:
                    raise ValueError()
                yield "XLSX", "\t".join(str(v) for v in row if v is not None)
        book.close()
    elif ext == "pdf":
        import pypdfium2 as pdf

        with pdf.PdfDocument(payload) as doc:
            if len(doc) > 25:
                raise ValueError()
            for page in doc:
                text = page.get_textpage().get_text_bounded()
                if text.strip():
                    yield "PDF", text
                    width, height = page.get_size()
                    for image in page.get_objects([pdf.raw.FPDF_PAGEOBJ_IMAGE]):
                        a, b, c, d = image.get_bounds()
                        if (c - a) * (d - b) > width * height / 20:  # Not a logo.
                            yield UNREAD, ""
                            break
                else:
                    width, height = page.get_size()
                    if not 0 < max(width, height) <= 4000:
                        raise ValueError()
                    bitmap = page.render(scale=min(2.5, 2200 / max(width, height)))
                    data = io.BytesIO()
                    bitmap.to_pil().save(data, format="PNG")
                    result = subprocess.run(
                        [
                            "tesseract",
                            "stdin",
                            "stdout",
                            "-l",
                            "chi_tra+eng"
                            if os.getenv("TRACECASE_MODE") == "production"
                            or os.getenv("TRACECASE_OCR_ZH") == "1"
                            else "eng",
                        ],
                        input=data.getvalue(),
                        stdout=subprocess.PIPE,
                        stderr=subprocess.DEVNULL,
                        check=True,
                        timeout=6,
                    )
                    yield "OCR", result.stdout.decode()
    else:
        raise ValueError()


def classify(payload, ext):
    methods = set()
    counts = {}
    lines = []
    length = 0
    preview = []
    safe = {
        "department",
        "month",
        "amount",
        "salary",
        "payroll",
        "email",
        "name",
        "id",
        "部門",
        "月份",
        "金額",
        "薪資",
        "姓名",
        "電話",
    }
    nonempty = False
    previous = ""
    for method, text in pages(payload, ext):
        length += len(text) + 1
        if length > 8 * 1024**2 + 1:
            raise ValueError()
        if text.strip():
            lines.append(text)
        methods.add(method)
        if method == "OCR" and not text.strip():
            raise ValueError()
        if text.strip():
            nonempty = True
        if len(preview) < 6:
            for line in text[:1500].splitlines()[: 6 - len(preview)]:
                cells = re.split(r"[,，\t]", line)[:8]
                preview.append(
                    " │ ".join(
                        c.strip().lower() if c.strip().lower() in safe else "●●●"
                        for c in cells
                    )
                )
        text = normalize(text)
        if method == "OCR":
            compact = "".join(text.split())
            if re.search(r"薪資|(?:員工|人事|每月)新資(?:明細|清冊|報表|單)", compact):
                counts["薪資欄位"] = 1
        combined = previous + text
        if instruction(combined):
            counts["疑似提示指令"] = 1
        previous = combined[-128:]
        for key, pattern in PATTERNS.items():
            hits = sum(1 for _ in re.finditer(pattern, text, re.I | re.ASCII))
            if hits:
                counts[key] = counts.get(key, 0) + hits
    from .media import MEDIA

    if not nonempty and ext not in MEDIA:
        raise ValueError()
    # A rule may speak of salaries. A list can show grades instead of amounts, and recognized numbers are not reliable.
    if (
        "薪資欄位" in counts
        and ext not in TABLES | MEDIA
        and not methods & {"OCR", UNREAD}
        and not pay(normalize("\n".join(lines)))
    ):
        counts["提及薪資"] = counts.pop("薪資欄位")
    level = (
        "L4"
        if counts.keys()
        & {"身分證格式", "薪資欄位", "私密金鑰", "憑證格式", "疑似提示指令"}
        else ("L3" if counts else "L2")
    )
    return dict(
        preview=preview,
        level=level,
        fields=counts,
        method=" + ".join(sorted(methods)),
        rule="dlp-5",
        _text="\n".join(lines),
    )


def extract_text(body, ext):
    lines = []
    total = 0
    for _, line in pages(body, ext):
        total += len(line) + 1
        if total > 48001:
            raise ValueError()
        if line.strip():
            lines.append(line)
    return {"text": "\n".join(lines)}


def inspect(
    name,
    body,
    extract=False,
    policy=None,
    *,
    allow_manual=False,
    thumbnail=False,
    page=None,
):
    ext = name.rsplit(".", 1)[-1].lower()
    try:
        result = subprocess.run(
            [
                sys.executable,
                "-m",
                "engine.inspection",
                ext,
                "page"
                if page is not None
                else "thumbnail"
                if thumbnail
                else "extract"
                if extract
                else "scan",
                str(page),
            ],
            input=body,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=50
            if ext in office.LEGACY or page is not None
            else 36
            if ext in ("pptx", "gif")
            else 18,
            check=True,
        )
        data = json.loads(result.stdout)
        if not extract and not thumbnail and page is None:
            text = data.pop("_text")
            if policy is not None:
                from .dlp import LETTERHEAD, analyze

                manual = bool(
                    allow_manual
                    and os.getenv("TRACECASE_GUARD_SOCKET")
                    and len(normalize(text)) > 48000
                )
                from . import media

                masked, fields, details = analyze(text, policy, use_service=not manual)
                # A model-only warning can never authorize retrieval or automation.
                # Keep deterministic findings, secret rules and prior judge blocks final.
                if (
                    name.rsplit(".", 1)[-1].lower() in media.MEDIA
                    and not data["fields"]
                    and "疑似提示指令" in fields
                    and set(fields) <= {"疑似提示指令", "PERSON"}
                    and not instruction(normalize(text))
                    and not details.get("reviewed", True)
                    and {"zh", "deberta"} <= details.get("scores", {}).keys()
                    and media.display_review(masked)
                ):
                    del fields["疑似提示指令"]
                    data.update(
                        displayOnly=True,
                        displayDigest=hashlib.sha256(masked.encode()).hexdigest(),
                    )
                    data["method"] += " · 限閱讀，禁止模型處理"

                data["fields"].update(fields)
                if details:
                    data["classifier"] = details
                if (
                    fields.keys() & {"企業機密詞", "疑似提示指令"}
                    or "疑似提示指令" in data["fields"]
                ):
                    data["level"] = "L5"
                elif fields:
                    mild = set(fields) <= {"PERSON"} or set(fields) <= LETTERHEAD
                    data["level"] = max(data["level"], "L3" if mild else "L4")
                elif (
                    data["level"] == "L2"
                    and not data.get("displayOnly")
                    and policy.public_prefix.strip()
                    and name.startswith(policy.public_prefix.strip())
                ):
                    data["level"] = "L1"
                if manual:
                    data.update(
                        opaque=True,
                        preview=[],
                        rule="manual-1",
                        method="文字超出深度檢測範圍，需人工檢查",
                    )
        return data
    except (ValueError, subprocess.SubprocessError, OSError) as error:
        return dict(
            level="未判定",
            fields={},
            method="檢測失敗",
            rule="dlp-5",
            mismatch=getattr(error, "returncode", None) == MISMATCH,
        )


if __name__ == "__main__":
    import resource

    resource.setrlimit(resource.RLIMIT_CPU, (16, 17))
    if sys.platform == "linux":
        resource.setrlimit(resource.RLIMIT_AS, (768 * 1024**2, 768 * 1024**2))
    from .media import thumbnail

    run = {
        "scan": classify,
        "extract": extract_text,
        "thumbnail": thumbnail,
        "page": office.render,
    }[sys.argv[2]]
    body = sys.stdin.buffer.read()
    try:
        mime = identify(body, sys.argv[1])
    except ValueError:
        sys.exit(MISMATCH)
    result = (
        run(body, sys.argv[1], int(sys.argv[3]))
        if run is office.render
        else run(body, sys.argv[1])
    )
    if run is classify:
        result["mime"] = mime
    print(json.dumps(result, ensure_ascii=False))
