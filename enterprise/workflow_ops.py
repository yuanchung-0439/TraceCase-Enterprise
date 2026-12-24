"""Pure graph operations. Only a terminal node can commit a document change."""

from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from decimal import Decimal
import csv
import hashlib
import io
import json
import math
import re
import struct
import time

from sqlalchemy import func, select

from . import answers, retrieval, security
from engine import dlp, fileguard, screen
from .jobs import pipeline, simulate
from .ledger import events, Rejected, grants, files, index, filing
from .workflow_graph import compile_graph, digest, require, REGISTRY, JOINS, LFX, ROLES


@dataclass(frozen=True)
class Frame:
    text: str
    chunks: tuple = ()
    total: str = ""
    offset: int = 0


def bounded(text):
    require(text.strip() and len(text.encode()) <= 262144, "中間結果空白或超過 256 KiB")
    return Frame(text)


def tabulate(text, k, arg, value):
    try:
        reader = csv.DictReader(io.StringIO(text), strict=True)
        fields = reader.fieldnames or []
        require(
            len(set(fields)) == len(fields) and len(fields) <= 256, "CSV 欄名重複或過多"
        )
        out = io.StringIO()
        names = arg.split(",") if k == "csv" else fields
        require(
            set(names) <= set(fields) and (k == "csv" or arg in fields),
            "找不到 CSV 欄位",
        )
        writer = csv.DictWriter(out, names, extrasaction="ignore", lineterminator="\n")
        writer.writeheader()
        total = Decimal(0)
        for row in reader:
            require(None not in row and None not in row.values(), "CSV 欄數不符")
            if k == "csv":
                writer.writerow(row)
                continue
            require(
                re.fullmatch(r"-?[0-9]{1,15}(?:\.[0-9]{1,4})?", row[arg]),
                "金額欄位不符",
            )
            amount = Decimal(row[arg])
            if k == "sum":
                total += amount
            elif amount >= Decimal(value):
                writer.writerow(row)
        if k == "sum":
            return Frame(text, total=str(total))
        return bounded(out.getvalue())
    except csv.Error:
        raise Rejected("CSV 格式錯誤", 422) from None


def condition(node, frame, ctx):
    k, a, v = node.kind, node.arg, node.value
    if k == "level":
        return ctx["scan"]["level"] >= a
    if k == "contains":
        return a in frame.text
    if k == "format":
        return ctx["ext"] == a
    if k == "unit":
        return ctx["unit"] == a
    if k == "large":
        return len(ctx["body"]) >= int(a)
    if k == "risk":
        return bool(ctx["scan"]["fields"])
    if k == "total":
        require(frame.total, "請先執行 CSV 欄位加總")
        return Decimal(frame.total) >= Decimal(a)
    if k == "all":
        return a in frame.text and v in frame.text
    if k == "any":
        return a in frame.text or v in frame.text
    raise Rejected("未知分支", 422)


def process(node, frame, ctx):
    k, a, v = node.kind, node.arg, node.value
    text = frame.text
    details = {}
    policy = ctx["policy"]
    if k in ("first", "last", "number"):
        lines = text.splitlines()
        if k == "number":
            return bounded(
                "\n".join(f"{i}. {line}" for i, line in enumerate(lines, 1))
            ), dict(lines=len(lines))
        selected = lines[: int(a)] if k == "first" else lines[-int(a) :]
        return bounded("\n".join(selected)), dict(lines=len(selected))
    if k == "profile":
        try:
            reader = csv.reader(io.StringIO(text), strict=True)
            fields = next(reader, [])
            require(
                0 < len(fields) <= 256 and len(fields) == len(set(fields)),
                "CSV 欄名無效",
            )
            missing = rows = 0
            for row in reader:
                require(len(row) == len(fields), "CSV 欄數不一致")
                rows += 1
                missing += sum(not cell.strip() for cell in row)
            return frame, dict(rows=rows, columns=len(fields), missing=missing)
        except csv.Error:
            raise Rejected("CSV 格式錯誤", 422) from None
    if k == "keywords":
        safe = security.checked(text, "retrieval", policy=policy)
        terms = re.findall(r"[a-zA-Z]{2,}|[一-鿿]{2,6}", safe.casefold())
        top = Counter(terms).most_common(int(a))
        return bounded("\n".join(f"{t} {count}" for t, count in top)), dict(
            terms=len(top)
        )
    if k in ("assert", "forbid"):
        require((a in text) == (k == "assert"), "文件未通過文字條件")
        return frame, dict(matched=a in text)
    if k == "metadata":
        return frame, dict(format=ctx["ext"], size=len(ctx["body"]))
    if k in ("access", "versions", "folderinfo", "indexinfo", "integrity"):
        with ctx["ledger"].engine.connect() as db:
            doc, version = ctx["doc"], ctx["version"]
            if k == "folderinfo":
                folder = db.scalar(select(filing.c.folder).where(filing.c.doc == doc))
                return frame, dict(
                    filed=bool(folder), depth=len(folder.split("/")) if folder else 0
                )
            if k == "integrity":
                body, error = ctx["ledger"].read_version(db, doc, version)
                require(
                    not error and hashlib.sha256(body).hexdigest() == ctx["source"],
                    "版本完整性驗證失敗",
                )
                return frame, dict(verified=True)
            table = {"versions": files, "access": grants, "indexinfo": index}[k]
            query = select(func.count()).select_from(table).where(table.c.doc == doc)
            if k != "versions":
                query = query.where(table.c.version == version)
            return frame, dict(count=db.scalar(query))
    if k in LFX or k == "subflow":
        steps = (
            ctx["macros"][a]
            if k == "subflow"
            else [
                dict(
                    op=k,
                    find=a if k == "replace" else "",
                    value=v if k == "replace" else a,
                )
            ]
        )
        if (
            k in ("uppercase", "lowercase", "trim")
            and {
                "trim": text.strip(),
                "uppercase": text.upper(),
                "lowercase": text.lower(),
            }[k]
            == text
        ):
            return frame, dict(changed=False)
        result = (
            simulate(text, steps)[0]
            if ctx["preview"]
            else pipeline(text, steps).decode()
        )
        return bounded(result), dict(changed=True)
    if k in ("dedup", "filter", "exclude", "sort", "clean"):
        lines = text.splitlines()
        if k == "dedup":
            lines = list(dict.fromkeys(lines))
        if k == "sort":
            lines.sort()
        if k == "clean":
            lines = [s for s in lines if s.strip()]
        if k in ("filter", "exclude"):
            lines = [s for s in lines if (a in s) == (k == "filter")]
        return bounded("\n".join(lines)), dict(lines=len(lines))
    if k == "normalize":
        return bounded(screen.normalize(text)), details
    if k == "prefix":
        return bounded(a + "\n" + text), details
    if k == "template":
        return bounded(a.replace("{{text}}", text)), details
    if k == "json":
        return bounded(json.dumps(text.splitlines(), ensure_ascii=False)), details
    if k in ("csv", "amount", "sum"):
        result = tabulate(text, k, a, v)
        return result, dict(rows=len(result.text.splitlines()) - 1)
    if k == "stats":
        details = dict(lines=len(text.splitlines()), characters=len(text))
    elif k == "parse":
        require(ctx["parsed"], "無法解析完整文件")
        return bounded(ctx["original"]), dict(method=ctx["scan"]["method"])
    elif k == "diff":
        require(ctx["version"] > 1, "沒有上一版")
        with ctx["ledger"].engine.connect() as db:
            old, error = ctx["ledger"].read_version(db, ctx["doc"], ctx["version"] - 1)
        require(not error, "無法驗證上一版")
        details = dict(changed=old != ctx["body"], delta=len(ctx["body"]) - len(old))
    elif k == "hash":
        details = dict(sha256=hashlib.sha256(text.encode()).hexdigest())
    elif k == "snapshot":
        details = dict(
            version=ctx["version"], revision=ctx["revision"], source=ctx["source"]
        )
    elif k == "lineage":
        with ctx["ledger"].engine.connect() as db:
            details = dict(
                events=db.scalar(
                    select(func.count())
                    .select_from(events)
                    .where(events.c.doc == ctx["doc"])
                )
            )
    elif k == "antivirus":
        try:
            result = fileguard.antivirus(ctx["body"])
        except OSError:
            raise Rejected("防毒服務中斷", 503) from None
        require(result == "clean", "未完成防毒掃描或未通過", 403)
        details = dict(status=result)
    elif k == "classify":
        details = dict(level=ctx["scan"]["level"])
    elif k in ("dlp", "mask", "injection", "secret"):
        masked, fields, report = dlp.analyze(text, policy)
        require(
            not fields.keys() & {"疑似提示指令", "企業機密詞", "憑證格式"},
            "內容檢查未通過",
            403,
        )
        details = dict(fields=sorted(fields), reviewed=report.get("reviewed", False))
        if k == "mask":
            return bounded(masked), details
    elif k in (
        "summary",
        "question",
        "extract",
        "split",
        "retrieve",
        "rank",
        "semantic",
        "context",
        "cite",
    ):
        safe = security.checked(text, "retrieval", policy=policy)
        require(len(safe) <= 48000, "模型處理上限為 48,000 字")
        if k == "extract":
            values = re.findall(
                r"(?:\d{4}[-/]\d{1,2}[-/]\d{1,2}|(?:NT\$|金額|\$)\s*[\d,.]+)", safe
            )[:100]
            return bounded("\n".join(values)), dict(matches=len(values))
        if k in ("summary", "question"):
            sentences = [
                s.strip()[:400] for s in re.split(r"[。！？\n]", safe) if s.strip()
            ][:30]
            require(sentences, "找不到可引用內容")
            require(ctx["model"] or k == "summary", "文件問答需設定本機模型", 503)
            ids, mode = answers.pick(
                ctx["model"],
                a or "整理重點",
                "ask" if k == "question" else "summary",
                sentences,
            )
            require(ids and (mode == "ollama" or k == "summary"), "無有效引用")
            return bounded("\n".join(sentences[i] for i in ids)), dict(
                mode=mode, citations=[i + 1 for i in ids]
            )
        if k == "cite":
            source = security.checked(ctx["original"], "retrieval", policy=policy)
            require(all(s in source for s in safe.splitlines()), "引用不符")
            return frame, dict(verified=True)
        if k == "split":
            chunks = tuple(safe[i : i + int(a)] for i in range(0, len(safe), int(a)))
            return Frame(safe, chunks), dict(parts=len(chunks))
        chunks = frame.chunks or tuple(
            safe[i : i + 800] for i in range(0, len(safe), 800)
        )
        if k == "context":
            require(frame.chunks, "請先分段或檢索")
            return bounded("\n".join(chunks[: int(a)])), dict(
                parts=min(len(chunks), int(a))
            )
        if k == "semantic":
            require(ctx["embedding"], "未配置嵌入模型", 503)
            require(len(chunks) <= 60, "向量分段數過多")
            raw = retrieval.embed(ctx["embedding"], [a, *chunks])
            query, *vectors = [struct.unpack(f"<{len(x) // 4}f", x) for x in raw]
            scores = [
                sum(x * y for x, y in zip(query, vec, strict=True)) for vec in vectors
            ]
        else:
            terms = set(retrieval.tokens(a))
            scores = [
                len(terms.intersection(retrieval.tokens(chunk)))
                / (math.sqrt(len(chunk)) if k == "rank" else 1)
                for chunk in chunks
            ]
        ordered = tuple(
            chunks[i]
            for i in sorted(range(len(scores)), key=scores.__getitem__, reverse=True)
            if scores[i] > 0
        )[:10]
        require(ordered, "沒有相符段落")
        return Frame(safe, ordered), dict(parts=len(ordered))
    else:
        raise Rejected("不支援此模組", 422)
    return frame, details


def evaluate(spec, ctx, trace):
    graph, nodes, waves = compile_graph(spec)
    frames = {}
    authorized = {}
    ports = {}
    sink = None

    def run(key):
        start = time.perf_counter()
        node = nodes[key]
        k = node.kind
        family = REGISTRY[k]["family"]
        frames_in = [
            frames[p]
            for p in graph.predecessors(key)
            if p in frames and ports[p] == graph[p][key]["port"]
        ]
        step = dict(
            id=key,
            kind=k,
            status="done",
            inputs=[
                p
                for p in graph.predecessors(key)
                if p in frames and ports[p] == graph[p][key]["port"]
            ],
        )
        if not frames_in and family != "source":
            return dict(step=dict(step, status="skipped"))
        frame = frames_in[0] if frames_in else Frame(ctx["original"])
        port = "next"
        details = {}
        try:
            if family == "branch":
                port = "yes" if condition(node, frame, ctx) else "no"
                details = dict(port=port)
            elif family == "process":
                frame, details = process(node, frame, ctx)
            elif k in JOINS:
                if k == "merge":
                    require(
                        all(frame == f for f in frames_in),
                        "分支資料不一致，請改用文字合併",
                    )
                elif len(frames_in) > 1:
                    frame = bounded("\n".join(f.text for f in frames_in))
                details = dict(branches=len(frames_in))
            elif family == "gate":
                fingerprint = digest(
                    [key, frame.text, frame.total, frame.chunks, ctx["revision"]]
                )
                votes = [
                    v
                    for v in ctx["votes"]
                    if v["node"] == key and v["fingerprint"] == fingerprint
                ]
                accepted = {v["role"] for v in votes}
                step["approved_by"] = [
                    v["actor"]
                    for v in votes
                    if v["role"] == "analyst" and v["action"] == "approve"
                ]
                remaining = [role for role in ROLES[k] if role not in accepted]
                if remaining and not (k == "either" and accepted):
                    step["status"] = (
                        "waiting" if not ctx["preview"] else "requires_review"
                    )
                    details = dict(
                        roles=remaining, assigned=node.arg, fingerprint=fingerprint
                    )
            elif k == "delay":
                until = ctx["delays"].get(key, int(time.time()) + int(node.arg))
                if until > time.time() and not ctx["preview"]:
                    step["status"] = "delayed"
                details = dict(until=until)
            elif family == "sink":
                if k == "publish":
                    require(ctx["ext"] in ("txt", "csv"), "發布只支援 TXT 和 CSV")
                    require(ctx["body"] != frame.text.encode(), "文件內容沒有變更")
                if k in ("isolate", "webhook") and not ctx["preview"]:
                    approvers = [
                        actor for p in step["inputs"] for actor in authorized[p]
                    ]
                    require(approvers, "此操作需要資安人員核准", 403)
                    ctx["analyst"] = approvers[0]
            return dict(
                frame=frame,
                port=port,
                step=dict(
                    step,
                    details=details,
                    bytes=len(frame.text.encode()),
                    ms=round((time.perf_counter() - start) * 1000, 2),
                ),
            )
        except Rejected as exc:
            return dict(step=dict(step, status="failed", error=str(exc)), error=exc)

    with ThreadPoolExecutor(max_workers=4) as pool:
        for wave in waves:
            results = list(pool.map(run, wave)) if len(wave) > 1 else [run(wave[0])]
            trace.extend(r["step"] for r in results)
            for result in results:
                if "error" in result:
                    raise result["error"]
            for result in results:
                step = result["step"]
                key = step["id"]
                if step["status"] == "skipped":
                    continue
                if step["status"] in ("waiting", "delayed"):
                    return step, None
                authorized[key] = set(step.get("approved_by", [])).union(
                    *(authorized[p] for p in step["inputs"])
                )
                frames[key] = result["frame"]
                ports[key] = result["port"]
                if REGISTRY[nodes[key].kind]["family"] == "sink":
                    require(sink is None, "每次執行只能觸發一個終點")
                    sink = nodes[key]
    require(sink, "找不到流程終點")
    return None, (sink, frames[sink.id])
