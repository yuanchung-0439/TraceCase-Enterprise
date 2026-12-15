"""Measure authenticated, uncached page reads against a disposable protected tenant."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from io import BytesIO
import json
import math
from pathlib import Path
import statistics
from tempfile import TemporaryDirectory
from time import perf_counter

from .protected_drive import run_check


def samples():
    from docx import Document
    from openpyxl import Workbook
    from pptx import Presentation

    word = Document()
    deck = Presentation()
    for i, title in enumerate(("Quarterly roadmap", "Delivery checklist")):
        if i:
            word.add_page_break()
        word.add_heading(title, 0)
        word.add_paragraph("Team meeting schedule and project milestones.")
        word.add_paragraph("文件預覽功能驗收，請核對段落、表格與頁碼。")
        slide = deck.slides.add_slide(deck.slide_layouts[0])
        slide.shapes.title.text = title
        slide.placeholders[1].text = "Project milestones"
    book = Workbook()
    book.active.append(["Milestone", "Team", "Status"])
    book.active.append(["Discovery", "Engineering", "Ready"])
    book.active.append(["Review", "Design", "Active"])
    for ext, sample in (("docx", word), ("pptx", deck), ("xlsx", book)):
        out = BytesIO()
        sample.save(out)
        yield ext, out.getvalue()
    yield "txt", "會議紀錄\n本週工作排程與文件清單。".encode()
    yield "csv", b"Item,Status\nReview,Active\n"


def exercise(clients, _counts, _public):
    author, other = clients[:2]
    samples_ms = {}
    routes = {}
    for ext, body in samples():
        start = perf_counter()
        r = author.post("documents", params={"name": "schedule." + ext}, content=body)
        r.raise_for_status()
        receipt = r.json()
        assert receipt["state"] == "released", (ext, receipt["state"])
        routes[ext] = f"documents/{receipt['doc']}/1/reader?layout=true"
        samples_ms[ext] = dict(
            upload_ms=round((perf_counter() - start) * 1000), level=receipt["level"]
        )
        assert other.get(routes[ext]).status_code == 403

    def read(item):
        ext, page = item
        start = perf_counter()
        r = author.get(routes[ext] + f"&page={page}")
        elapsed = round((perf_counter() - start) * 1000)
        r.raise_for_status()
        data = r.json()
        assert data["page"] == page and "evidence" not in data
        if data["mode"] == "page":
            assert data["image"].startswith("data:image/webp;base64,")
        return dict(ext=ext, page=page, mode=data["mode"], ms=elapsed)

    tasks = []
    for ext in routes:
        first = read((ext, 1))
        samples_ms[ext].update(mode=first["mode"], first_ms=first["ms"])
        print(ext, samples_ms[ext], flush=True)
        tasks.append((ext, 1))
        if ext in {"docx", "pptx"} and first["mode"] == "page":
            tasks.append((ext, 2))
    start = perf_counter()
    with ThreadPoolExecutor(max_workers=3) as workers:
        results = list(workers.map(read, tasks * 2))
    elapsed = perf_counter() - start
    times = sorted(result["ms"] for result in results)
    return dict(
        measured=datetime.now(timezone.utc).isoformat(),
        environment="Docker Desktop, PostgreSQL, MinIO, LibreOffice, ClamAV, Presidio, local detectors",
        samples=samples_ms,
        foreign_denied=len(routes),
        concurrency=3,
        requests=len(results),
        throughput=round(len(results) / elapsed, 2),
        p50_ms=statistics.median(times),
        p95_ms=times[math.ceil(0.95 * len(times)) - 1],
        reads=results,
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--candidate", action="store_true")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="tc-preview-") as tmp:
        image = "tracecase-gateway:" + ("checked" if args.candidate else "local")
        report = run_check(Path(tmp), image, scenario=exercise)
    result = json.dumps(report, ensure_ascii=False, indent=2) + "\n"
    print(result)
    if args.output:
        args.output.write_text(result)
