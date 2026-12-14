"""Loopback-only application. Use one worker so pending transfers can be reconciled on restart."""

import argparse
import json
import os
import secrets
from pathlib import Path
from urllib.parse import quote

import uvicorn
from fastapi import FastAPI, Request, HTTPException, Depends
from fastapi.responses import JSONResponse, Response
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel, Field, StrictBool
from starlette.concurrency import run_in_threadpool

from .assistant import suggest
from .ledger import Ledger, Rejected

ROLES = {
    "FIN-17": "employee",
    "FIN-18": "employee",
    "MGR-02": "manager",
    "SOC-04": "analyst",
}
MAX = 5 * 1024 * 1024


class Application(BaseModel):
    doc: int = Field(gt=0)
    version: int = Field(gt=0)
    purpose: str = Field(min_length=2, max_length=160, pattern=r"^\S[^\r\n]*$")
    nonce: str = Field(min_length=8, max_length=80, pattern=r"^[\w-]+$")


class Decision(BaseModel):
    approve: StrictBool


class Delivery(Response):
    def __init__(self, ledger, user, key, name, data):
        self.ledger, self.user, self.key = ledger, user, key
        super().__init__(
            data,
            media_type="application/octet-stream",
            headers={
                "Content-Disposition": "attachment; filename*=UTF-8''"
                + quote(name, safe="")
            },
        )

    async def __call__(self, scope, receive, send):
        sent = 0
        state = "interrupted"
        try:
            await send(
                {
                    "type": "http.response.start",
                    "status": 200,
                    "headers": self.raw_headers,
                }
            )
            for start in range(0, len(self.body), 65536):
                chunk = self.body[start : start + 65536]
                await send(
                    {"type": "http.response.body", "body": chunk, "more_body": True}
                )
                sent += len(chunk)
            await send({"type": "http.response.body", "body": b"", "more_body": False})
            state = "completed"
        finally:
            await run_in_threadpool(
                self.ledger.finish, self.user, self.key, state, sent
            )


class LocalOnly:
    def __init__(self, app):
        self.app = app

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http":
            return await self.app(scope, receive, send)
        request = Request(scope, receive)
        host = request.headers.get("host", "")
        if (
            request.url.hostname not in ("localhost", "127.0.0.1")
            or request.headers.get("origin", "http://" + host) != "http://" + host
        ):
            return await Response(status_code=403)(scope, receive, send)
        if request.method == "POST":
            size = request.headers.get("content-length", "")
            if (
                not size.isdecimal()
                or len(size) > 9
                or int(size) > (MAX if request.url.path == "/api/documents" else 4096)
            ):
                return await JSONResponse({"detail": "請求大小無效"}, 413)(
                    scope, receive, send
                )

        async def secured(message):
            if message["type"] == "http.response.start":
                message["headers"].extend(
                    [
                        (b"cache-control", b"no-store"),
                        (b"x-content-type-options", b"nosniff"),
                        (
                            b"content-security-policy",
                            b"default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'",
                        ),
                    ]
                )
            await send(message)

        await self.app(scope, receive, secured)


def make_app(url, *, demo=False, tokens=None, model=None):
    if not demo and (
        not tokens
        or set(tokens) != set(ROLES)
        or len(set(tokens.values())) != len(ROLES)
        or not all(
            isinstance(v, str) and len(v) >= 32 and v.isascii() for v in tokens.values()
        )
    ):
        raise ValueError("請為四個身分設定不同的高熵存取金鑰")
    ledger = Ledger(url)
    ledger.recover()
    app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)
    app.add_middleware(LocalOnly)
    app.state.ledger = ledger

    @app.exception_handler(Rejected)
    async def rejected(request, exc):
        return JSONResponse({"detail": str(exc)}, exc.status)

    def who(request: Request):
        auth = request.headers.get("authorization", "")
        for name in ROLES:
            if secrets.compare_digest(
                auth.encode(), ("Bearer " + (name if demo else tokens[name])).encode()
            ):
                return name
        raise HTTPException(401, "請提供有效的個人金鑰")

    def require(role):
        def check(user=Depends(who)):
            if ROLES[user] != role:
                raise HTTPException(403, "此身分無權執行該操作")
            return user

        return Depends(check)

    @app.get("/api/config")
    def config():
        return {"demo": demo, "model": model}

    @app.get("/api/workspace")
    def workspace(user=Depends(who)):
        return ledger.view(user, ROLES[user])

    @app.post("/api/documents")
    async def publish(
        request: Request,
        name: str,
        doc: int | None = None,
        base: int | None = None,
        user=require("employee"),
    ):
        if (
            not name.strip()
            or len(name) > 120
            or any(c in name for c in "/\\")
            or not name.isprintable()
            or not name.lower().endswith((".txt", ".csv", ".pdf", ".xlsx"))
        ):
            raise HTTPException(400, "限 TXT、CSV、PDF、XLSX，檔名不可含路徑")
        data = await request.body()
        if not 0 < len(data) <= MAX:
            raise HTTPException(400, "文件須為 1 byte 至 5 MiB")
        return await run_in_threadpool(ledger.publish, user, name, data, doc, base)

    @app.post("/api/requests")
    def apply(payload: Application, user=require("employee")):
        return ledger.request(user, **payload.model_dump())

    @app.post("/api/requests/{key}/decision")
    def decide(key: int, payload: Decision, user=require("manager")):
        return ledger.decide(user, key, payload.approve)

    @app.post("/api/requests/{key}/transfer")
    def download(key: int, user=require("employee")):
        name, body = ledger.reserve(user, key)
        return Delivery(ledger, user, key, name, body)

    @app.get("/api/requests/{key}/events")
    def events(key: int, user=require("analyst")):
        return ledger.evidence(key)

    @app.post("/api/requests/{key}/review")
    def review(key: int, user=require("analyst")):
        result = suggest(ledger.evidence(key), model)
        if result["outcome"] != suggest(ledger.evidence(key), None)["outcome"]:
            raise Rejected("研判期間狀態已變更，請重新整理")
        return result

    app.mount("/", StaticFiles(directory=Path(__file__).parent / "static", html=True))
    return app


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--demo", action="store_true")
    parser.add_argument("--model")
    parser.add_argument("--port", type=int, default=8093)
    args = parser.parse_args()
    root = Path("data")
    root.mkdir(exist_ok=True)
    tokens = None
    if args.demo:
        url = "sqlite:///data/demo.sqlite3"
    else:
        url = os.environ.get(
            "TRACECASE_DATABASE_URL", "sqlite:///data/documents.sqlite3"
        )
        path = root / "credentials.json"
        if not path.exists():
            with os.fdopen(
                os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w"
            ) as f:
                json.dump({k: secrets.token_urlsafe(32) for k in ROLES}, f, indent=2)
        tokens = json.loads(path.read_text())
    uvicorn.run(
        make_app(url, demo=args.demo, tokens=tokens, model=args.model),
        host="127.0.0.1",
        port=args.port,
        access_log=False,
        proxy_headers=False,
    )


if __name__ == "__main__":
    main()
