"""Build the standalone reading edition with the SVGs rendered by architecture.cjs."""

import base64
import json
from pathlib import Path
import re
import sys
from markdown import markdown

diagrams = iter(json.load(sys.stdin))
names = [
    "架構總覽",
    "資安控制",
    "企業部署",
    "效能與精度",
    "API 契約",
    "流程設計中心",
    "文件協作與盲審",
    "桌面防護驗收",
]
page = """<!doctype html><html lang="zh-Hant"><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>TraceCase ｜ 平台架構與資安手冊</title>
<style>
*{box-sizing:border-box}body{margin:0;background:#f0f4f8;color:#162d41;font:16px/1.8 system-ui,sans-serif}header{padding:25px 5%;background:#102b43;color:white}header b{font-size:26px}header span{color:#81e5d1;margin-left:16px;letter-spacing:1px}
nav{position:sticky;top:0;z-index:2;display:flex;gap:20px;overflow:auto;padding:11px 5%;background:white;border-bottom:1px solid #dfe5eb}nav a{white-space:nowrap;text-decoration:none;font-weight:600}a{color:#007065}main{max-width:1260px;margin:auto}article{scroll-margin:65px;background:white;border-radius:12px;padding:30px 5%;margin:20px 10px;overflow-wrap:anywhere}
h1{font-size:clamp(23px,3vw,35px);margin-top:0;line-height:1.4}h2{font-size:22px;border-top:1px solid #d3e1eb;padding-top:22px;color:#065f58}img{max-width:100%}
figure,pre,.grid{margin:22px 0;overflow-x:auto}figure,pre{border:1px solid #dbe6ef;padding:16px;border-radius:10px;background:#fbfdff}figure>svg{display:block;min-width:780px;margin:auto;height:auto}pre{font-size:14px}table{border-collapse:collapse;width:100%;min-width:600px;font-size:14px}th{background:#173c55;color:white}th,td{border:1px solid #d9e3eb;padding:10px 14px;text-align:left;vertical-align:top}tr:nth-child(even){background:#f4f8fa}td{min-width:90px}
@media print{nav{display:none}article{break-before:page}figure{break-inside:avoid}figure>svg,table{min-width:0;max-width:100%!important}pre{white-space:pre-wrap}}
</style><header><b>TraceCase</b><span>企業文件平台技術手冊</span></header><nav>"""
page += (
    "".join(f'<a href="#part{i}">{i + 1:02}　{n}</a>' for i, n in enumerate(names))
    + "</nav><main>"
)
for i, src in enumerate(sys.argv[1:]):
    p = Path(src)
    body = markdown(p.read_text(), extensions=["tables", "fenced_code", "sane_lists"])

    def href(m):
        dest = m[1]
        if dest.startswith("https://"):
            return m[0]
        path = (p.parent / dest.split("#")[0]).resolve()
        for n, f in enumerate(sys.argv[1:]):
            if path == Path(f).resolve():
                return f'href="#part{n}"'
        if dest.startswith("#"):
            return 'href="#part' + str(i) + '"'
        return (
            'href="https://github.com/yuanchung-0439/TraceCase-Enterprise/blob/main/'
            + str(path.relative_to(Path.cwd()))
            + '"'
        )

    body = re.sub(r'href="([^"]+)"', href, body)
    body = re.sub(
        r'src="(assets/[^"]+.png)"',
        lambda m: (
            'src="data:image/png;base64,'
            + base64.b64encode((p.parent / m[1]).read_bytes()).decode()
            + '"'
        ),
        body,
    )
    body = re.sub(
        r'<pre><code class="language-mermaid">.*?</code></pre>',
        lambda m: "<figure>" + next(diagrams) + "</figure>",
        body,
        flags=re.S,
    )

    page += (
        f'<article id="part{i}">'
        + body.replace("<table>", '<div class="grid"><table>').replace(
            "</table>", "</table></div>"
        )
        + "</article>"
    )
Path("dist/TraceCase-Architecture.html").write_text(page + "</main></html>")
