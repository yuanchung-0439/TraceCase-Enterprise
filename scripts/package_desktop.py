"""Build the local desktop distribution from committed sources only.

Requires Git and Python-Markdown on the packaging machine, not on the desktop.
"""

from io import BytesIO
from pathlib import Path
import argparse
import subprocess
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

from markdown import markdown

ROOT = Path(__file__).resolve().parents[1]
PREFIX = "TraceCase/"
PAGE = """<!doctype html>
<html lang="zh-Hant">
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>TraceCase ｜ 一鍵部署手冊</title>
<style>
* {box-sizing:border-box}
body {margin:0;background:#edf3f7;color:#20394c;font:16px/1.8 system-ui,"Microsoft JhengHei",sans-serif}
main {width:min(100%,1020px);margin:32px auto;background:white;box-shadow:0 8px 32px #12365610}
header {display:flex;align-items:center;gap:16px;padding:22px 5%;background:#102b43;color:#fff}
header strong {font-size:22px;letter-spacing:-.5px}
header span {color:#8ce7d6;font-size:12px;letter-spacing:2px}
header small {margin-left:auto;font-family:monospace}
article {padding:12px 5% 42px}
h1 {color:#112d46;font-size:clamp(24px,4vw,35px);line-height:1.4}
h2 {color:#066c63;margin-top:34px;padding-top:14px;border-top:1px solid #d9e5ed;font-size:22px}
table {width:100%;border-collapse:collapse;font-size:15px;margin:18px 0 22px}
th,td {padding:12px 14px;text-align:left;border:1px solid #dce7ee;vertical-align:top}
th {background:#153e56;color:white}tr:nth-child(even) {background:#f6f9fb}
a {color:#006e65;text-underline-offset:3px}
blockquote {margin:22px 0;padding:12px 18px;background:#e8f7f3;border-left:4px solid #008474}
blockquote p {margin:0}
code {font: .91em/1.6 ui-monospace,Consolas,monospace;color:#194d70;background:#eaf1f7;padding:2px 4px;overflow-wrap:anywhere}
li {margin-bottom:10px}li::marker {color:#077668;font-weight:bold}
@media(max-width:720px){main{margin:0 auto}table{display:block;overflow-x:auto}td,th{min-width:7em;padding:8px}header span{display:none}}
@media print{body{background:white;font-size:10pt}main{margin:0;box-shadow:none}article{padding:0}h2,tr,li,blockquote{break-inside:avoid}h2{break-after:avoid}th,header,header span{color:#102b43}td,th{padding:5px;font-size:9pt}}
</style>
<main><header><strong>TraceCase</strong><span>ENTERPRISE</span><small>macOS / Windows · REVISION</small></header>
<article>CONTENT</article></main></html>
"""


def package(manual=False):
    def git(*args):
        return subprocess.check_output(["git", *args], cwd=ROOT)

    commit = git("rev-parse", "HEAD").decode().strip()
    archive = git("archive", "--format=zip", "--prefix=" + PREFIX, commit)
    dist = ROOT / "dist"
    dist.mkdir(exist_ok=True)
    with ZipFile(BytesIO(archive)) as source:
        for entry in source.infolist():
            path = Path(entry.filename)
            if (
                "data" in path.parts
                or path.name in {"stack.env", "credentials.json"}
                or path.suffix in {".key", ".sqlite3", ".db"}
            ):
                raise ValueError(f"Unexpected runtime file: {path}")
        for stem in ("TraceCase", "Stop-TraceCase"):
            mac = source.getinfo(PREFIX + stem + ".command")
            if not (mac.external_attr >> 16) & 0o100 or b"\r" in source.read(mac):
                raise ValueError(
                    "macOS launcher requires executable permissions and LF"
                )
            if b"\r\n" not in source.read(PREFIX + stem + ".cmd"):
                raise ValueError("Windows launcher requires CRLF")
        guide = source.getinfo(PREFIX + "docs/deploy.md")
        body = markdown(source.read(guide).decode(), extensions=["tables"])
        body = body.replace(
            'href="workflow-studio.md"',
            'href="架構與資安手冊.html#part5"'
            if manual
            else 'href="docs/workflow-studio.md"',
        )
        body = body.replace(
            'href="drive.md"',
            'href="架構與資安手冊.html#part6"' if manual else 'href="docs/drive.md"',
        )
        body = body.replace(
            'href="protected-desktop.md"',
            'href="架構與資安手冊.html#part7"'
            if manual
            else 'href="docs/protected-desktop.md"',
        )
        page = PAGE.replace("REVISION", commit[:7]).replace("CONTENT", body)
        (dist / "TraceCase-Setup.html").write_text(
            page.replace("架構與資安手冊.html#part", "TraceCase-Architecture.html#part")
            .replace(
                'href="docs/workflow-studio.md"', 'href="../docs/workflow-studio.md"'
            )
            .replace(
                'href="docs/protected-desktop.md"',
                'href="../docs/protected-desktop.md"',
            )
            .replace('href="docs/drive.md"', 'href="../docs/drive.md"'),
            encoding="utf-8",
        )
        out = dist / "TraceCase-Desktop.zip"
        out.write_bytes(archive)
        with ZipFile(out, "a", compression=ZIP_DEFLATED) as target:
            info = ZipInfo(PREFIX + "開始使用.html", guide.date_time)
            info.external_attr = 0o100644 << 16
            target.writestr(info, page.encode(), compress_type=ZIP_DEFLATED)
            if manual:
                html = (dist / "TraceCase-Architecture.html").read_bytes()
                if b"<script" in html.lower() or html.count(b"<figure>") < 22:
                    raise ValueError("Invalid offline manual")
                info = ZipInfo(PREFIX + "架構與資安手冊.html", guide.date_time)
                info.external_attr = 0o100644 << 16
                target.writestr(info, html, compress_type=ZIP_DEFLATED)
        print(f"TraceCase {commit[:7]} packaged in {out.name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--manual", action="store_true")
    package(parser.parse_args().manual)
