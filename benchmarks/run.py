"""Measure complete operations against an isolated, loopback-only gateway."""

import argparse
import json
import math
import platform
import socket
import statistics
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from importlib.metadata import version
from pathlib import Path
from threading import Barrier, Thread, local

import httpx
import uvicorn

from enterprise.server import make_app

REPORT = Path("docs/performance")
runtime = local()


def call(actor, path, data=None, **kw):
    method = "POST" if data is not None or kw else "GET"
    r = runtime.client.request(
        method,
        "/api/" + path,
        headers={"Authorization": "Bearer " + actor},
        json=data,
        **kw,
    )
    r.raise_for_status()
    return r


def upload(i):
    payload = ("department,salary\nTraceCase,12345\n" * 120).encode()
    return call("FIN-17", f"documents?name=Payroll-{i}.csv", content=payload).json()[
        "doc"
    ]


def delivery(i):
    key = call(
        "FIN-17",
        "requests",
        dict(doc=i, version=1, purpose="合成演練", nonce=f"bench-doc-{i}"),
    ).json()["id"]
    path = f"requests/{key}/"
    call("MGR-02", path + "decision", dict(approve=True))
    response = call("FIN-17", path + "transfer", {})
    assert response.content == b"department,salary\nTraceCase,12345\n" * 120


def review(i):
    path = f"cases/{i}"
    call("SOC-04", path, dict(action="open", revision=0))
    run = call("SOC-04", path + "/query", dict(group="complete")).json()
    assert i in run["citations"]
    call("SOC-04", path, dict(action="submit", revision=1, note="已核對"))
    call("AUD-01", path, dict(action="close", revision=2, note="覆核完成"))
    assert call("AUD-01", path + "/report").json()["payload"]["state"] == "closed"


def search(i, model=False):
    data = call(
        "FIN-17", "search", dict(question="找出薪資 CSV 文件", use_model=model)
    ).json()
    assert data["hits"] and all(h["level"] == "L4" for h in data["hits"])
    if model:
        assert data["filters"]["mode"] == "model"


def edit(i):
    key = call(
        "FIN-17", f"documents/{i}/1/edits", dict(find="TraceCase", replacement="Demo")
    ).json()["id"]
    start = time.monotonic()
    while time.monotonic() - start < 150:
        jobs = call("FIN-17", "edits").json()
        job = next(x for x in jobs if x["id"] == key)
        if job["state"] == "completed":
            assert job["result"] == "v2"
            return
        if job["state"] == "failed":
            raise ValueError(job["result"])
        time.sleep(0.25)
    raise TimeoutError()


def phase(base, stage, concurrency, items, fn):
    barrier = Barrier(concurrency)

    def worker(indices):
        times = []
        errors = []
        with httpx.Client(base_url=base, timeout=60, trust_env=False) as runtime.client:
            barrier.wait(timeout=30)
            start = time.perf_counter()
            for i in indices:
                before = time.perf_counter()
                try:
                    fn(i)
                except Exception as exc:
                    errors.append(type(exc).__name__)
                    print(stage, i, type(exc).__name__, str(exc)[:90], flush=True)
                times.append(round((time.perf_counter() - before) * 1000, 2))
            return times, errors, start, time.perf_counter()

    with ThreadPoolExecutor(max_workers=concurrency) as pool:
        results = list(
            pool.map(worker, [items[i::concurrency] for i in range(concurrency)])
        )
    times = sorted(t for r in results for t in r[0])
    errors = [e for r in results for e in r[1]]
    elapsed = max(r[3] for r in results) - min(r[2] for r in results)
    n = len(times)
    row = dict(
        stage=stage,
        clients=concurrency,
        n=n,
        errors=len(errors),
        failure_types=errors,
        elapsed_s=round(elapsed, 3),
        success_per_s=round((n - len(errors)) / elapsed, 2),
        median_ms=round(statistics.median(times), 2),
        p95_ms=times[math.ceil(0.95 * n) - 1],
        max_ms=max(times),
        latencies_ms=times,
    )
    print(stage, concurrency, n, len(errors), row["p95_ms"], flush=True)
    return row


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--model")
    parser.add_argument("--flow", action="store_true")
    args = parser.parse_args()
    rows = []
    with tempfile.TemporaryDirectory() as tmp, socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        app = make_app("sqlite:///" + tmp + "/load.db", demo=True, model=args.model)
        server = uvicorn.Server(
            uvicorn.Config(app, log_level="error", access_log=False)
        )
        thread = Thread(target=server.run, kwargs={"sockets": [sock]}, daemon=True)
        thread.start()
        try:
            for _ in range(100):
                if server.started:
                    break
                time.sleep(0.1)
            if not server.started:
                raise RuntimeError("gateway startup failed")

            def load(stage, fn, items):
                for j, c in enumerate([1, 4, 12]):
                    rows.append(phase(base, stage, c, items[j * 24 : j * 24 + 24], fn))

            ids = list(range(1, 73))
            load("P1 上傳與分類", upload, ids)
            load("P2 申請至交付", delivery, ids)
            with httpx.Client(base_url=base, trust_env=False) as runtime.client:
                alerts = call("SOC-04", "alerts").json()
            assert len(alerts) == 72
            load("P3 立案至簽章匯出", review, [r["id"] for r in alerts])
            load("P4 文件查找", search, ids)
            load("P5 稽核查詢", lambda i: call("SOC-04", "audit"), ids)
            if args.model:
                for c in [1, 2, 4]:
                    rows.append(
                        phase(
                            base,
                            "P6 Ollama 查找",
                            c,
                            ids[:8],
                            lambda i: search(i, True),
                        )
                    )
            if args.flow:
                for c, start in [(1, 0), (2, 2), (4, 6)]:
                    rows.append(
                        phase(
                            base,
                            "P7 Langflow 編輯",
                            c,
                            ids[start : start + 2 * c],
                            edit,
                        )
                    )
        finally:
            server.should_exit = True
            thread.join(80)
            app.state.ledger.engine.dispose()
    data = dict(
        at=datetime.now(timezone(timedelta(hours=8))).isoformat(),
        os=platform.system() + " " + platform.release(),
        arch=platform.machine(),
        python=platform.python_version(),
        fastapi=version("fastapi"),
        model=args.model,
        lfx=version("lfx") if args.flow else None,
        rows=rows,
    )
    REPORT.mkdir(parents=True, exist_ok=True)
    path = REPORT / ("baseline.json" if args.flow and args.model else "core.json")
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n")
    if any(r["errors"] for r in rows):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
