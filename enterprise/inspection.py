"""Bounded text inspection. Only classification metadata leaves this worker."""

import io
import json
import re
import subprocess
import sys
from zipfile import ZipFile

PATTERNS = {
    "身分證格式": r"(?<![A-Za-z0-9])[A-Z][12][0-9]{8}(?![A-Za-z0-9])",
    "行動電話": r"(?<![0-9])09[0-9]{2}[- ]?[0-9]{3}[- ]?[0-9]{3}(?![0-9])",
    "電子郵件": r"[a-z0-9._+-]{1,64}@[a-z0-9.-]{1,100}\.[a-z]{2,20}",
    "薪資欄位": r"薪資|底薪|薪水|\b(?:salary|payroll|wages)\b",
    "私密金鑰": r"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----",
}


def pages(payload, ext):
    if ext in ("txt", "csv"):
        text = payload.decode("utf-8-sig")
        if "\0" in text:
            raise ValueError()
        yield "UTF-8", text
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
                else:
                    width, height = page.get_size()
                    if not 0 < max(width, height) <= 4000:
                        raise ValueError()
                    bitmap = page.render(scale=min(2.5, 2200 / max(width, height)))
                    data = io.BytesIO()
                    bitmap.to_pil().save(data, format="PNG")
                    result = subprocess.run(
                        ["tesseract", "stdin", "stdout", "-l", "eng"],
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
    for method, text in pages(payload, ext):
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
        for key, pattern in PATTERNS.items():
            hits = sum(1 for _ in re.finditer(pattern, text, re.I | re.ASCII))
            if hits:
                counts[key] = counts.get(key, 0) + hits
    if not nonempty:
        raise ValueError()
    level = (
        "L4"
        if counts.keys() & {"身分證格式", "薪資欄位", "私密金鑰"}
        else ("L3" if counts else "L2")
    )
    return dict(
        preview=preview,
        level=level,
        fields=counts,
        method=" + ".join(sorted(methods)),
        rule="dlp-1",
    )


def extract_text(body, ext):
    lines = []
    total = 0
    for _, line in pages(body, ext):
        total += len(line) + 1
        if total > 48001:
            raise ValueError()
        lines.append(line)
    return {"text": "\n".join(lines)}


def inspect(name, body, extract=False):
    try:
        result = subprocess.run(
            [
                sys.executable,
                "-m",
                "enterprise.inspection",
                name.rsplit(".", 1)[-1].lower(),
                "extract" if extract else "scan",
            ],
            input=body,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=18,
            check=True,
        )
        return json.loads(result.stdout)
    except (ValueError, subprocess.SubprocessError, OSError):
        return dict(level="未判定", fields={}, method="檢測失敗", rule="dlp-1")


if __name__ == "__main__":
    import resource

    resource.setrlimit(resource.RLIMIT_CPU, (12, 13))
    if sys.platform == "linux":
        resource.setrlimit(resource.RLIMIT_AS, (768 * 1024**2, 768 * 1024**2))
    run = extract_text if sys.argv[2:] == ["extract"] else classify
    print(json.dumps(run(sys.stdin.buffer.read(), sys.argv[1])))
