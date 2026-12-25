"""Single-gateway document application. Use one worker so pending transfers can be reconciled on restart."""

import argparse
import hashlib
import tempfile
import os
import secrets
import time
from contextlib import asynccontextmanager
from pathlib import Path
from threading import Event, Thread
from typing import Literal
from urllib.parse import quote

import uvicorn
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import FileResponse, JSONResponse, Response
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel, Field, StrictBool
from sqlalchemy import select
from starlette.concurrency import run_in_threadpool

from . import (
    analytics,
    organization,
    regrade,
    answers,
    deployment,
    governance,
    library,
    policies,
    security,
)
from engine import dlp
from . import workflows, workflow_graph, seal, intake
from .assistant import suggest
from .cases import Docket
from .catalog import label, log_request, recent, search
from .identity import Directory
from .passwords import PasswordDirectory, Login, ChangePassword
from .jobs import Scheduler
from .ledger import Ledger, Rejected
from .query import execute, plan
from .retrieval import build, retrieve
from .seal import signing_key
from .storage import Bucket
from .telemetry import Observe, Telemetry
from .worker import Dispatcher

ROLES = {
    "FIN-17": "employee",
    "FIN-18": "employee",
    "MGR-02": "manager",
    "SOC-04": "analyst",
    "AUD-01": "reviewer",
}


class IndexRequest(BaseModel):
    action: Literal["keyword", "semantic", "remove"]


class Search(BaseModel):
    scope: Literal["catalog", "keyword", "semantic"] = "catalog"
    question: str = Field(min_length=1, max_length=160, pattern=r"^\S.*$")
    use_model: StrictBool = True


class Tags(BaseModel):
    labels: str = Field(max_length=100, pattern=r"^[^\r\n]*$")


class Edit(BaseModel):
    repeat: Literal["once", "daily", "weekly"] = "once"
    runs: int = Field(default=1, ge=1, le=52)
    find: str = Field(min_length=1, max_length=100)
    replacement: str = Field(max_length=200)
    due: int | None = Field(default=None, ge=0)


class Grant(BaseModel):
    review: StrictBool = False
    recipient: str
    enable: StrictBool


class Application(BaseModel):
    doc: int = Field(gt=0)
    version: int = Field(gt=0)
    purpose: str = Field(min_length=2, max_length=160, pattern=r"^\S[^\r\n]*$")
    nonce: str = Field(min_length=8, max_length=80, pattern=r"^[\w-]+$")


class Decision(BaseModel):
    approve: StrictBool


class Question(BaseModel):
    question: str = Field(min_length=1, max_length=240)


class Query(BaseModel):
    group: Literal["all", "approval", "delivery", "refused", "complete"]
    actor: str = Field(default="", max_length=64)


class Change(BaseModel):
    query: Query | None = None
    action: Literal["open", "submit", "return", "close"]
    revision: int = Field(ge=0)
    note: str = Field(default="", max_length=800)


class Delivery(Response):
    def __init__(self, ledger, user, key, name, data):
        self.ledger, self.user, self.key = ledger, user, key
        self.stream = data if hasattr(data, "read") else None
        super().__init__(
            b"" if self.stream else data,
            media_type="application/octet-stream",
            headers={
                "Content-Disposition": "attachment; filename*=UTF-8''"
                + quote(name, safe="")
            },
        )

        if self.stream:
            self.headers["Content-Length"] = str(self.stream.seek(0, 2))
            self.stream.seek(0)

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
            while True:
                chunk = (
                    await run_in_threadpool(self.stream.read, 65536)
                    if self.stream
                    else self.body[sent : sent + 65536]
                )
                if not chunk:
                    break
                await send(
                    {"type": "http.response.body", "body": chunk, "more_body": True}
                )
                sent += len(chunk)
            await send({"type": "http.response.body", "body": b"", "more_body": False})
            state = "completed"
        finally:
            if self.stream:
                self.stream.close()
            await run_in_threadpool(
                self.ledger.finish, self.user, self.key, state, sent
            )


# Signing in and out and searching stay possible while everything else is frozen.
READ_ONLY_PATHS = (
    "/api/auth/login",
    "/api/auth/logout",
    "/api/sso/logout",
    "/api/search",
)


def read_only():
    return os.getenv("TRACECASE_READ_ONLY") == "1"


class OriginBoundary:
    def __init__(self, app):
        self.app = app

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http":
            return await self.app(scope, receive, send)
        started = time.perf_counter()
        request = Request(scope, receive)
        host = request.headers.get("host", "")
        if deployment.production():
            site = deployment.origin()
            accepted = "https://" + host == site
        else:
            site = "http://" + host
            accepted = request.url.hostname in ("localhost", "127.0.0.1") or (
                os.getenv("TRACECASE_CONTAINER") == "1"
                and request.url.hostname == "gateway"
                and request.url.path == "/metrics"
            )
        if not accepted or request.headers.get("origin", site) != site:
            return await Response(status_code=403)(scope, receive, send)
        if (
            request.method not in ("GET", "HEAD")
            and read_only()
            and request.url.path not in READ_ONLY_PATHS
        ):
            return await JSONResponse(
                {"detail": "平台已改為唯讀，請到新平台處理文件"}, 503
            )(scope, receive, send)
        if request.method == "POST":
            size = request.headers.get("content-length", "")
            if (
                not size.isdecimal()
                or len(size) > 19
                or int(size)
                > (
                    2**63 - 1
                    if request.url.path == "/api/documents"
                    else 131072
                    if request.url.path.startswith("/api/studio/")
                    else 16384
                    if request.url.path == "/api/flows"
                    else 4096
                )
            ):
                return await JSONResponse({"detail": "請求大小無效"}, 413)(
                    scope, receive, send
                )

        async def secured(message):
            if message["type"] == "http.response.start":
                if scope["path"].startswith("/api/") and scope["path"] != "/api/config":
                    await run_in_threadpool(
                        log_request,
                        scope["app"].state.ledger,
                        scope,
                        message["status"],
                        round((time.perf_counter() - started) * 1000),
                    )
                message["headers"].append(
                    (b"x-request-id", scope["guard"]["request_id"].encode())
                )
                message["headers"].extend(
                    [
                        (b"cache-control", b"no-store"),
                        (b"x-content-type-options", b"nosniff"),
                        (
                            b"content-security-policy",
                            b"default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'",
                        ),
                    ]
                )
            await send(message)

        token = security.start(scope)
        try:
            await self.app(scope, receive, secured)
        finally:
            security.trace.reset(token)


def make_app(
    url,
    *,
    demo=False,
    model=None,
    key=None,
    bucket=None,
    directory=None,
    embedding=None,
):
    if demo and directory:
        raise ValueError("身分來源須互斥")
    if not demo and not directory:
        directory = PasswordDirectory()
    local = directory if isinstance(directory, PasswordDirectory) else None
    deployment.validate(demo, directory, url, bucket, key)
    roles = directory.roles if directory else ROLES
    browser = directory.browser if directory else None
    ledger = Ledger(url, bucket, directory.units if directory else None)
    if directory:
        directory.bind(ledger)
        deployment.validate_roles(directory)
    docket = Docket(ledger, key or Ed25519PrivateKey.generate())
    drive = intake.Admissions(ledger, roles, docket.key)
    ledger.recover()
    scheduler = Scheduler(ledger, roles, directory)
    scheduler.model = model or scheduler.model
    scheduler.embedding = embedding or scheduler.embedding
    studio = workflows.Studio(ledger, roles, scheduler.model, scheduler.embedding)
    dispatch = (
        Dispatcher(ledger, os.environ["TRACECASE_REDIS"])
        if not demo and os.getenv("TRACECASE_REDIS")
        else None
    )
    telemetry = Telemetry(ledger, dispatch)
    budget = security.Budget()

    def work(stop):
        if not dispatch:
            return scheduler.work(stop)
        while not stop.is_set():
            try:
                dispatch.sync()
            except Exception:
                import logging

                logging.error("Redis dispatch temporarily unavailable")
            stop.wait(1)

    @asynccontextmanager
    async def lifespan(app):
        if read_only():
            yield
            telemetry.provider.shutdown()
            return
        if not dispatch:
            scheduler.recover()
        stop = Event()
        thread = Thread(target=work, args=(stop,), daemon=True)
        thread.start()
        try:
            yield
        finally:
            stop.set()
            await run_in_threadpool(thread.join, 90)
            telemetry.provider.shutdown()

    app = FastAPI(
        title="TraceCase Enterprise",
        version="1.0.0",
        docs_url=None,
        redoc_url=None,
        openapi_url=None,
        lifespan=lifespan,
    )
    app.state.scheduler = scheduler
    app.state.budget = budget
    app.add_middleware(Observe, telemetry=telemetry)
    app.add_middleware(OriginBoundary)
    app.state.ledger = ledger

    @app.exception_handler(RequestValidationError)
    async def malformed(request, exc):
        # Pydantic errors can contain the submitted credentials or document text.
        return JSONResponse({"detail": "請求格式或欄位內容不符"}, 422)

    @app.exception_handler(Rejected)
    async def rejected(request, exc):
        return JSONResponse({"detail": str(exc)}, exc.status)

    def who(request: Request):
        if directory:
            directory.sync()
        name = authenticate(request)
        with ledger.engine.connect() as db:
            revision, rules = governance.current(db)
        request.scope["guard"].update(revision=revision, rules=rules)
        request.scope["actor"] = name
        return name

    def authenticate(request: Request):
        auth = request.headers.get("authorization", "")
        if local:
            name = local.current(request)
            if not name:
                raise HTTPException(401, "請使用帳號密碼登入")
            return name
        if browser and not auth:
            user = browser.current(request)
            if user:
                return user
        if directory:
            return directory.authenticate(auth)
        for name in roles:
            if secrets.compare_digest(auth.encode(), ("Bearer " + name).encode()):
                return name
        raise HTTPException(401, "演練身分無效")

    def require(role):
        def check(user=Depends(who)):
            if roles[user] != role:
                raise HTTPException(403, "此身分無權執行該操作")
            return user

        return Depends(check)

    @app.get("/api/config")
    def config(request: Request):
        if directory:
            directory.sync()
        with ledger.engine.connect() as db:
            setup = bool(local and organization.can_setup(db))
        return {
            "setup": setup,
            "demo": demo,
            "readOnly": read_only(),
            "production": deployment.production(),
            "model": model,
            "directory": bool(directory and not local),
            "password": bool(local),
            "embedding": embedding,
            "sso": bool(browser),
            "session": bool(
                (local and local.current(request))
                or browser
                and request.cookies.get("tc_session")
                and browser.current(request)
            ),
        }

    def password_provider():
        if not local:
            raise HTTPException(404, "未啟用帳密登入")
        return local

    @app.post("/api/auth/setup")
    def setupAccount(request: Request, payload: Login):
        password_provider()
        return organization.setup(ledger, request, payload)

    @app.get("/api/admin/directory")
    def adminDirectory(request: Request, user=require("admin")):
        return organization.directory(ledger, user, request.scope.get("jwt_revision"))

    @app.post("/api/admin/departments")
    def adminDepartment(
        request: Request, payload: organization.Department, user=require("admin")
    ):
        return organization.department(
            ledger, user, request.scope.get("jwt_revision"), payload
        )

    @app.post("/api/admin/members")
    def adminCreate(
        request: Request, payload: organization.Member, user=require("admin")
    ):
        return organization.member(
            ledger, user, request.scope.get("jwt_revision"), payload
        )

    @app.post("/api/admin/members/{name}")
    def adminUpdate(
        request: Request, name: str, payload: organization.Member, user=require("admin")
    ):
        return organization.member(
            ledger, user, request.scope.get("jwt_revision"), payload, name
        )

    @app.get("/api/people")
    def peers(user=Depends(who)):
        return organization.people(ledger, roles, user)

    @app.post("/api/documents/{doc}/{version}/feedback")
    def peerFeedback(doc: int, version: int, payload: Decision, user=Depends(who)):
        return organization.feedback(ledger, user, doc, version, payload.approve)

    @app.post("/api/auth/login")
    def signIn(request: Request, payload: Login):
        return password_provider().login(request, payload)

    @app.post("/api/auth/logout")
    def signOut(request: Request, user=Depends(who)):
        return password_provider().logout(request)

    @app.post("/api/auth/password")
    def changePassword(request: Request, payload: ChangePassword, user=Depends(who)):
        return password_provider().change(request, user, payload)

    def login_provider():
        if directory:
            directory.sync()
        if not browser:
            raise HTTPException(404, "尚未設定企業登入")
        return browser

    @app.get("/api/sso/start")
    def authorize(request: Request):
        return login_provider().start(request)

    @app.get("/api/sso/callback")
    def callback(request: Request, code: str, state: str):
        return login_provider().callback(request, code, state, directory)

    @app.post("/api/sso/logout")
    def logout(request: Request):
        return login_provider().logout(request)

    @app.get("/api/workspace")
    def workspace(personal: bool = False, user=Depends(who)):
        role = roles[user]
        if not personal and role != "admin":
            return ledger.view(user, role)
        result = ledger.view(user, "employee")
        return {
            **result,
            "role": role,
            "unit": (ledger.units or {}).get(user, ""),
            "personal": True,
        }

    @app.post("/api/search")
    def lookup(payload: Search, user=Depends(who)):
        question = security.question(payload.question)
        needs_model = payload.scope == "semantic" or (
            payload.scope == "catalog" and payload.use_model and model
        )
        with budget.use(user, needs_model):
            if payload.scope != "catalog":
                return retrieve(ledger, user, question, payload.scope, embedding)
            return search(ledger, user, question, model if payload.use_model else None)

    @app.post("/api/documents/{doc}/{version}/index")
    def indexing(doc: int, version: int, payload: IndexRequest, user=Depends(who)):
        if payload.action == "semantic" and not embedding:
            raise Rejected("尚未設定本機嵌入模型", 503)
        with budget.use(user, payload.action == "semantic"):
            return build(
                ledger,
                user,
                doc,
                version,
                embedding if payload.action == "semantic" else None,
                payload.action == "remove",
            )

    @app.post("/api/documents/{doc}/{version}/tags")
    def tag(doc: int, version: int, payload: Tags, user=Depends(who)):
        return label(ledger, user, doc, version, payload.labels)

    @app.post("/api/documents/{doc}/{version}/edits", status_code=202)
    def edit(doc: int, version: int, payload: Edit, user=Depends(who)):
        return scheduler.schedule(user, doc, version, **payload.model_dump())

    @app.get("/api/edits")
    def tasks(user=Depends(who)):
        return scheduler.list(user)

    @app.post("/api/edits/{key}/cancel")
    def cancel(key: int, user=Depends(who)):
        return scheduler.cancel(user, key)

    @app.get("/api/audit")
    def activity(denied: bool = False, user=require("analyst")):
        return recent(ledger, denied)

    @app.post("/api/documents")
    async def publish(
        request: Request,
        name: str,
        doc: int | None = None,
        base: int | None = None,
        grade: intake.Grade | Literal["auto"] = "auto",
        user=Depends(who),
    ):
        size = int(request.headers["content-length"])
        await run_in_threadpool(drive.start, user, name, size, doc, base)
        with tempfile.TemporaryFile() as stream:
            checksum = hashlib.sha256()
            received = 0
            async for chunk in request.stream():
                received += len(chunk)
                if received > size:
                    raise HTTPException(413, "檔案長度不符")
                checksum.update(chunk)
                await run_in_threadpool(stream.write, chunk)
            if received != size:
                raise HTTPException(400, "上傳未完成")
            return await run_in_threadpool(
                drive.receive,
                user,
                name,
                stream,
                size,
                checksum.hexdigest(),
                grade,
                doc,
                base,
            )

    @app.post("/api/documents/{doc}/{version}/protection")
    def changeProtection(
        doc: int, version: int, payload: regrade.Proposal, user=Depends(who)
    ):
        return regrade.submit(drive, user, doc, version, payload)

    @app.get("/api/drive")
    def driveHome(personal: bool = False, user=Depends(who)):
        return drive.view(user, personal)

    @app.post("/api/drive/rules")
    def driveRule(payload: intake.Rule, user=Depends(who)):
        return drive.policy(user, payload)

    @app.post("/api/drive/receipts/{key}")
    def driveVote(key: int, payload: intake.Vote, user=Depends(who)):
        return drive.vote(user, key, payload)

    @app.post("/api/drive/receipts/{key}/recheck")
    def driveRecheck(key: int, payload: intake.Recheck, user=Depends(who)):
        return drive.recheck(user, key, payload.fingerprint)

    @app.get("/api/drive/receipts/{key}/report")
    def driveReport(key: int, user=Depends(who)):
        return drive.signed(user, key)

    @app.get("/api/documents/{doc}/{version}/reader")
    def reader(
        doc: int, version: int, page: int = 1, layout: bool = False, user=Depends(who)
    ):
        return drive.reader(user, doc, version, page, layout)

    @app.get("/api/documents/{doc}/{version}/comments")
    def comments(doc: int, version: int, user=Depends(who)):
        return drive.conversation(user, doc, version)

    @app.post("/api/documents/{doc}/{version}/comments")
    def comment(doc: int, version: int, payload: intake.Comment, user=Depends(who)):
        return drive.conversation(user, doc, version, payload.body)

    @app.post("/api/documents/{doc}/{version}/grant")
    def grant(doc: int, version: int, payload: Grant, user=Depends(who)):
        if payload.recipient not in roles:
            raise Rejected("請指定員工帳號", 422)
        return ledger.grant(user, doc, version, **payload.model_dump())

    @app.post("/api/documents/{doc}/{version}/preview")
    def preview(doc: int, version: int, user=Depends(who)):
        return ledger.preview(user, doc, version)

    @app.post("/api/requests")
    def apply(payload: Application, user=Depends(who)):
        return ledger.request(user, **payload.model_dump())

    @app.post("/api/requests/{key}/decision")
    def decide(key: int, payload: Decision, user=require("manager")):
        return ledger.decide(user, key, payload.approve)

    @app.post("/api/requests/{key}/transfer")
    def download(key: int, user=Depends(who)):
        name, body = ledger.reserve(user, key)
        return Delivery(ledger, user, key, name, body)

    @app.get("/api/requests/{key}/events")
    def events(key: int, user=require("analyst")):
        return ledger.evidence(key)

    @app.post("/api/requests/{key}/review")
    def review(key: int, user=require("analyst")):
        with budget.use(user, model):
            result = suggest(ledger.evidence(key), model)
        if result["outcome"] != suggest(ledger.evidence(key), None)["outcome"]:
            raise Rejected("研判期間狀態已變更，請重新整理")
        return result

    def investigator(user=Depends(who)):
        if roles[user] not in ("analyst", "reviewer"):
            raise HTTPException(403, "調查權限不足")
        return user

    @app.get("/api/alerts")
    def alerts(user=Depends(investigator)):
        return docket.queue(roles[user] == "reviewer")

    @app.post("/api/cases/{number}")
    def action(number: int, payload: Change, user=Depends(investigator)):
        return docket.change(number, user, roles[user], **payload.model_dump())

    @app.get("/api/cases/{number}")
    def detail(number: int, user=Depends(investigator)):
        return docket.get(number, roles[user] == "reviewer")

    @app.post("/api/cases/{number}/plan")
    def draft(number: int, payload: Question, user=require("analyst")):
        docket.get(number)
        question = security.question(payload.question)
        with budget.use(user, model):
            return plan(question, model)

    @app.post("/api/cases/{number}/query")
    def run(number: int, payload: Query, user=Depends(investigator)):
        item = docket.get(number, roles[user] == "reviewer")
        return execute(item, **payload.model_dump())

    @app.get("/api/cases/{number}/report")
    def report(number: int, user=Depends(investigator)):
        return docket.get(number, roles[user] == "reviewer", export=True)

    @app.post("/api/library")
    def organize(payload: library.Batch, user=Depends(who)):
        return library.change(ledger, user, payload)

    @app.get("/api/trash")
    def trash(user=Depends(who)):
        return library.recycle(ledger, user)

    @app.get("/api/documents/{doc}/compare")
    def compare(doc: int, left: int, right: int, user=Depends(who)):
        return library.compare(ledger, user, doc, left, right)

    @app.post("/api/answers")
    def answer(payload: answers.Inquiry, user=Depends(who)):
        payload.question = security.question(payload.question)
        with budget.use(user, model or (embedding and payload.mode == "ask")):
            return answers.answer(ledger, user, payload, model, embedding)

    @app.get("/api/studio/catalog")
    def studioCatalog(user=Depends(who)):
        return studio.listing(user)

    @app.post("/api/studio/plan")
    def studioPlan(payload: Question, user=Depends(who)):
        with budget.use(user, True):
            return workflow_graph.plan(payload.question, studio.model)

    @app.post("/api/studio/check")
    def studioCheck(payload: workflow_graph.Graph, user=Depends(who)):
        _, _, waves = workflow_graph.compile_graph(payload, screen=True)
        return dict(waves=waves, digest=workflow_graph.digest(payload.model_dump()))

    @app.post("/api/studio/versions")
    def studioSave(payload: workflows.Save, user=Depends(who)):
        return studio.save(user, payload)

    @app.post("/api/studio/versions/{key}/decision")
    def studioDecision(key: int, payload: Decision, user=Depends(who)):
        return studio.review(user, key, payload.approve)

    @app.post("/api/studio/versions/{key}/binding")
    def studioBinding(key: int, payload: Decision, user=Depends(who)):
        return studio.bind(user, key, payload.approve)

    @app.post("/api/studio/versions/{key}/preview")
    def studioPreview(key: int, payload: workflows.Target, user=Depends(who)):
        with budget.use(user, True):
            return studio.preview(user, key, payload)

    @app.post("/api/studio/versions/{key}/start")
    def studioStart(key: int, payload: workflows.Start, user=Depends(who)):
        return studio.launch(user, key, payload)

    @app.get("/api/studio/runs")
    def studioRuns(user=Depends(who)):
        return studio.trace(user)

    @app.post("/api/studio/runs/{key}/action")
    def studioAction(key: int, payload: workflows.Action, user=Depends(who)):
        return studio.action(user, key, payload)

    @app.get("/api/studio/runs/{key}/report")
    def studioReport(key: int, user=Depends(who)):
        data = studio.trace(user, key)
        if data["state"] not in ("completed", "failed", "cancelled"):
            raise Rejected("工作尚未結束")
        return seal.sign({"schema": "tracecase-workflow/1", **data}, docket.key)

    @app.get("/api/studio/events")
    def studioEvents(request: Request, user=Depends(who)):
        import asyncio
        import json
        from fastapi.responses import StreamingResponse

        async def stream():
            previous = ""
            for _ in range(20):
                if await request.is_disconnected():
                    return
                try:
                    if await run_in_threadpool(who, request) != user:
                        return
                except HTTPException:
                    return
                value = workflow_graph.digest(
                    await run_in_threadpool(studio.trace, user)
                )
                if value != previous:
                    yield "data: " + json.dumps({"version": value}) + "\n\n"
                    previous = value
                await asyncio.sleep(1.5)

        return StreamingResponse(
            stream(),
            media_type="text/event-stream",
            headers={"X-Accel-Buffering": "no"},
        )

    @app.post("/api/flows")
    def design(payload: policies.Policy, user=Depends(who)):
        payload.inspect()
        with ledger.write() as db:
            key = db.execute(
                policies.policies.insert().values(
                    owner=user, spec=payload.model_dump(exclude_none=True)
                )
            ).inserted_primary_key[0]
        return {"id": key}

    @app.get("/api/flows")
    def flows(user=Depends(who)):
        table = policies.policies
        with ledger.engine.connect() as db:
            return [
                dict(r)
                for r in db.execute(
                    select(table.c.id, table.c.spec)
                    .where(table.c.owner == user)
                    .order_by(table.c.id.desc())
                ).mappings()
            ]

    @app.post("/api/flows/{key}/{doc}/{version}")
    def executeFlow(
        key: int,
        doc: int,
        version: int,
        payload: policies.Run | None = None,
        user=Depends(who),
    ):
        return scheduler.schedule(
            user,
            doc,
            version,
            "",
            "",
            **(payload or policies.Run()).model_dump(),
            policy=key,
        )

    @app.post("/api/flows/{key}/{doc}/{version}/preview")
    def previewFlow(key: int, doc: int, version: int, user=Depends(who)):
        return scheduler.preview(user, key, doc, version)

    @app.get("/api/inbox")
    def inbox(user=Depends(who)):
        return policies.inbox(ledger, user, roles)

    @app.post("/api/inbox/{key}")
    def resolve(key: int, payload: Decision, user=Depends(who)):
        return policies.decide(ledger, user, roles, key, payload.approve)

    @app.post("/api/delegations")
    def delegate(payload: policies.Delegate, user=require("manager")):
        return policies.delegate(ledger, user, roles, payload)

    @app.get("/api/security/policies")
    def policyHistory(user=Depends(investigator)):
        return governance.overview(ledger)

    @app.post("/api/security/policies")
    def proposePolicy(payload: governance.Proposal, user=require("analyst")):
        return governance.propose(ledger, user, payload)

    @app.post("/api/security/policies/{key}/decision")
    def reviewPolicy(key: int, payload: Decision, user=require("reviewer")):
        return governance.decide(ledger, user, key, payload.approve)

    @app.post("/api/security/exceptions/{key}/decision")
    def reviewException(key: int, payload: Decision, user=require("reviewer")):
        return governance.vote(ledger, user, key, payload.approve)

    @app.post("/api/security/trial")
    def trialPolicy(payload: governance.Trial, user=Depends(investigator)):
        from engine.screen import PATTERNS, normalize
        import re

        with budget.use(user, True):
            cleaned, fields, details = dlp.analyze(payload.sample, payload.spec)
        for kind, pattern in PATTERNS.items():
            if re.search(pattern, normalize(payload.sample), re.I | re.ASCII):
                fields[kind] = 1
        blocked = bool(
            fields.keys() & {"私密金鑰", "憑證格式", "企業機密詞", "疑似提示指令"}
        )
        action = (
            "block" if blocked else "sanitize" if cleaned != payload.sample else "allow"
        )
        security.note("trial", action, "sample")
        return dict(action=action, fields=fields, classifier=details)

    @app.get("/api/security/graph/{doc}/{version}")
    def evidenceGraph(doc: int, version: int, user=require("analyst")):
        return analytics.graph(ledger, doc, version)

    @app.post("/api/security/rescan/{doc}/{version}")
    def rescanVersion(doc: int, version: int, user=require("analyst")):
        return ledger.rescan(user, doc, version)

    @app.get("/api/security")
    def securityReport(
        action: Literal["allow", "sanitize", "flag", "block"] | None = None,
        request_id: str | None = None,
        user=Depends(investigator),
    ):
        return security.report(
            ledger, budget, roles[user] == "analyst", action, request_id
        )

    @app.post("/api/security/holds")
    def contain(payload: security.Containment, user=require("analyst")):
        return security.hold(ledger, user, payload)

    @app.post("/api/security/holds/{key}/release")
    def release(key: int, payload: security.Release, user=require("reviewer")):
        return security.release(ledger, user, key, payload)

    @app.get("/api/behavior")
    def behavior(user=require("analyst")):
        return analytics.behavior(ledger)

    @app.get("/api/health")
    def health(user=require("analyst")):
        return telemetry.health()

    @app.get("/metrics")
    def metrics(request: Request):
        token = os.getenv("TRACECASE_METRICS_TOKEN", "")
        if not token or not secrets.compare_digest(
            request.headers.get("authorization", "").encode(),
            ("Bearer " + token).encode(),
        ):
            raise HTTPException(403, "需監控金鑰")
        return Response(telemetry.metrics(), media_type="text/plain; version=0.0.4")

    @app.get("/canvas.mjs")
    def canvas():
        return FileResponse(
            Path(__file__).resolve().parents[1] / "web" / "canvas.mjs",
            media_type="text/javascript",
        )

    app.mount("/", StaticFiles(directory=Path(__file__).parent / "static", html=True))
    return app


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--demo", action="store_true")
    parser.add_argument("--model")
    parser.add_argument("--embedding")
    parser.add_argument(
        "--port",
        type=int,
        default=8093 if os.getenv("TRACECASE_CONTAINER") == "1" else 8095,
    )
    args = parser.parse_args()
    if deployment.production() and args.demo:
        parser.error("正式模式禁止演練")
    root = Path("data")
    root.mkdir(exist_ok=True)
    directory = None
    bucket = None
    if args.demo:
        url = "sqlite:///data/demo.sqlite3"
    else:
        url = os.environ.get(
            "TRACECASE_DATABASE_URL", "sqlite:///data/documents.sqlite3"
        )
        if os.getenv("TRACECASE_BUCKET"):
            bucket = Bucket(os.environ["TRACECASE_BUCKET"])
        if os.getenv("TRACECASE_DIRECTORY"):
            directory = Directory(Path(os.environ["TRACECASE_DIRECTORY"]))
    signing = root / (
        "production" if deployment.production() else "demo" if args.demo else "gateway"
    )
    signing.mkdir(exist_ok=True, mode=0o700)
    uvicorn.run(
        make_app(
            url,
            demo=args.demo,
            model=args.model,
            embedding=args.embedding,
            key=signing_key(signing),
            directory=directory,
            bucket=bucket,
        ),
        host="0.0.0.0"
        if os.getenv("TRACECASE_CONTAINER") == "1" and not args.demo
        else "127.0.0.1",
        port=args.port,
        access_log=False,
        proxy_headers=False,
    )


if __name__ == "__main__":
    main()
