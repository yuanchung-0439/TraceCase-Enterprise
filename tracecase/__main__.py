import argparse
import csv
import json
import sqlite3
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit, parse_qs

from . import store
from .ingest import MAX_BYTES


class Handler(BaseHTTPRequestHandler):
    def send(self, data, status=200, mime="application/json; charset=utf-8"):
        if not isinstance(data, bytes):
            data = json.dumps(data, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header(
            "Content-Security-Policy",
            "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'",
        )
        self.end_headers()
        self.wfile.write(data)

    def handle_request(self):
        port = self.server.server_port
        host = self.headers.get("Host")
        if (
            host not in [f"127.0.0.1:{port}", f"localhost:{port}"]
            or self.headers.get("Origin", f"http://{host}") != f"http://{host}"
        ):
            return self.send({"error": "僅限本機同源"}, 403)
        url = urlsplit(self.path)
        allowed = {
            "/": "index.html",
            "/style.css": "style.css",
            "/app.mjs": "app.mjs",
            "/canvas.mjs": "canvas.mjs",
        }
        if url.path in allowed and self.command == "GET":
            path = store.ROOT / "web" / allowed[url.path]
            mime = {
                ".html": "text/html",
                ".css": "text/css",
                ".mjs": "text/javascript",
            }[path.suffix]
            return self.send(path.read_bytes(), mime=mime + "; charset=utf-8")
        args = parse_qs(url.query)
        post = self.command == "POST"
        if post:
            if self.headers.get("X-TraceCase") != "1":
                return self.send({"error": "缺少本機請求標記"}, 403)
            size = int(self.headers.get("Content-Length", "0"))
            if not 0 < size <= MAX_BYTES:
                raise ValueError("內容上限 5 MiB，不可為空")
            raw = self.rfile.read(size)
            body = {} if url.path == "/api/import" else json.loads(raw)
            if not isinstance(body, dict):
                raise ValueError("格式錯誤")
        with closing(store.connect(self.server.path)) as db, db:
            db.execute("BEGIN IMMEDIATE" if post else "BEGIN")
            if url.path == "/api/cases":
                result = (
                    {"id": store.create(db, body["title"])}
                    if post
                    else [
                        dict(r)
                        for r in db.execute("select * from cases order by id desc")
                    ]
                )
            else:
                if not url.path.startswith("/api/"):
                    return self.send({"error": "找不到資源"}, 404)
                cid = int(args["case"][0])
                if not db.execute("select 1 from cases where id=?", (cid,)).fetchone():
                    raise ValueError("找不到案件")
                if post and url.path == "/api/import":
                    result = store.ingest(db, cid, args["name"][0], raw)
                elif post and url.path == "/api/note":
                    store.note(db, cid, int(body["eid"]), body["note"])
                    result = {"ok": True}
                elif post and url.path == "/api/run":
                    result = {"id": store.run(db, cid, body["graph"])}
                elif not post and url.path == "/api/run":
                    result = store.history(db, cid, int(args["id"][0]))
                elif not post and url.path == "/api/verify":
                    result = store.verify(db, cid)
                elif not post and url.path == "/api/case":
                    result = store.snapshot(db, cid)
                else:
                    return self.send({"error": "未知操作"}, 404)
        self.send(result)

    def do_GET(self):
        try:
            self.handle_request()
        except (
            ValueError,
            TypeError,
            KeyError,
            OverflowError,
            RecursionError,
            csv.Error,
        ) as exc:
            self.send({"error": str(exc)[:300]}, 400)
        except sqlite3.Error:
            self.send({"error": "資料庫操作失敗"}, 500)

    do_POST = do_GET


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", type=Path, default=Path("data/tracecase.sqlite3"))
    parser.add_argument("--port", type=int, default=8090)
    args = parser.parse_args()
    args.db.parent.mkdir(exist_ok=True, parents=True)
    store.initialize(args.db)
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    server.path = args.db
    print(f"TraceCase http://127.0.0.1:{server.server_port}", flush=True)
    server.serve_forever()
