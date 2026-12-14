"""Durable version-bound edits. A queued job can publish only over its original version."""

import json
import logging
import os
import secrets
import subprocess
import sys
import tempfile
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path

from sqlalchemy import select, update

from .security import check_edit
from .ledger import Rejected, document, jobs, record


def transform(text, find, replacement):
    matches = text.count(find)
    if not matches or find == replacement:
        raise Rejected("沒有需要替換的內容", 422)
    if len(text) + matches * (len(replacement) - len(find)) > 256 * 1024:
        raise Rejected("編輯結果過大", 422)
    expected = text.replace(find, replacement)
    if not expected.strip() or len(expected.encode()) > 256 * 1024:
        raise Rejected("編輯結果空白或過大", 422)
    with tempfile.TemporaryDirectory() as tmp:
        try:
            result = subprocess.run(
                [
                    os.environ.get("TRACECASE_LFX_PYTHON", sys.executable),
                    str(Path(__file__).with_name("flow_worker.py").resolve()),
                ],
                cwd=tmp,
                env={
                    "HOME": tmp,
                    "PATH": os.environ["PATH"],
                    "DO_NOT_TRACK": "1",
                    "LANGFLOW_DO_NOT_TRACK": "true",
                    "PYTHONUTF8": "1",
                },
                input=json.dumps(dict(text=text, find=find, replacement=replacement)),
                text=True,
                capture_output=True,
                timeout=60,
                check=True,
            )
            output = json.loads(result.stdout)
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            raise Rejected("Langflow 執行失敗，請檢查 lfx 環境", 503) from exc
    if output != expected:
        raise Rejected("Langflow 輸出不符，已停止發布", 422)
    return output.encode()


PERIOD = {"daily": 86400, "weekly": 604800}


def render_date(template, due):
    return template.replace(
        "{{date}}",
        datetime.fromtimestamp(due, timezone(timedelta(hours=8))).date().isoformat(),
    )


def enqueue_next(db, job, version):
    """Runs inside the publication transaction, never before publication succeeds."""
    params = job.params
    if params.get("remaining", 1) <= 1:
        return
    step = PERIOD[params["repeat"]]
    due = job.due + max(1, (int(time.time()) - job.due) // step + 1) * step
    params = {
        **params,
        "remaining": params["remaining"] - 1,
        "attempt": 0,
        "find": render_date(params["replacement"], job.due),
    }
    key = db.execute(
        jobs.insert().values(
            actor=job.actor,
            doc=job.doc,
            version=version,
            due=due,
            state="queued",
            params=params,
        )
    ).inserted_primary_key[0]
    record(db, job.actor, "edit.queued", job.doc, version, reason=str(key))


class Scheduler:
    def __init__(self, ledger, roles, directory=None):
        self.directory = directory
        self.ledger = ledger
        self.roles = roles

    def schedule(
        self,
        user,
        doc,
        version,
        find,
        replacement,
        due,
        repeat="once",
        runs=1,
        policy=None,
    ):
        now = int(time.time())
        if due is None:
            due = now
        if not now - 60 <= due <= now + 90 * 86400:
            raise Rejected("請設定 90 天內的排程", 422)
        if repeat == "once" and runs != 1:
            raise Rejected("單次排程只能執行一次", 422)
        if repeat != "once" and (runs < 2 or "{{date}}" not in replacement):
            raise Rejected("週期替換請設定至少兩次並在替換文字加入 {{date}}", 422)
        with self.ledger.write() as db:
            row = document(db, doc, editing=True)
            if row.owner != user:
                raise Rejected("限擁有者編輯", 403)
            if version != row.version:
                raise Rejected("版本已更新")
            if not row.name.lower().endswith((".txt", ".csv")):
                raise Rejected("僅支援 TXT、CSV", 422)
            state = "queued"
            if policy is not None:
                from .policies import policy_route

                spec, route = policy_route(db, user, policy, doc, version)
                find, replacement = spec["find"], spec["replacement"]
                if route == "review":
                    state = "review"
            check_edit(find, replacement)
            if db.scalar(
                select(jobs.c.id).where(
                    jobs.c.doc == doc,
                    jobs.c.version == version,
                    jobs.c.state.in_(["queued", "running", "review"]),
                )
            ):
                raise Rejected("此版本已有編輯排程")
            key = db.execute(
                jobs.insert().values(
                    actor=user,
                    doc=doc,
                    version=version,
                    due=due,
                    state=state,
                    params={
                        "policy": policy,
                        "find": find,
                        "replacement": replacement,
                        "repeat": repeat,
                        "remaining": runs,
                    },
                )
            ).inserted_primary_key[0]
            record(db, user, "edit." + state, doc, version, reason=str(key))
            return {"id": key, "due": due, "state": state}

    def list(self, user):
        with self.ledger.engine.connect() as db:
            return [
                {
                    **{k: v for k, v in row.items() if k != "params"},
                    "repeat": row.params.get("repeat"),
                    "remaining": row.params.get("remaining"),
                }
                for row in db.execute(
                    select(jobs)
                    .where(jobs.c.actor == user)
                    .order_by(jobs.c.id.desc())
                    .limit(100)
                ).mappings()
            ]

    def end(self, row, state, reason):
        with self.ledger.write() as db:
            if row.state == "running":
                current = db.scalar(
                    select(jobs.c.params).where(jobs.c.id == row.id).with_for_update()
                )
                if current.get("claim") != row.params.get("claim"):
                    return
            result = db.execute(
                update(jobs)
                .where(jobs.c.id == row.id, jobs.c.state == row.state)
                .values(
                    state=state, result=reason, params={}, finished=int(time.time())
                )
            )
            if not result.rowcount:
                raise Rejected("狀態已變更")
            record(
                db, row.actor, "edit." + state, row.doc, row.version, reason=str(row.id)
            )

    def cancel(self, user, key):
        with self.ledger.engine.connect() as db:
            row = (
                db.execute(
                    select(jobs).where(
                        jobs.c.id == key,
                        jobs.c.actor == user,
                        jobs.c.state.in_(["queued", "review"]),
                    )
                )
                .mappings()
                .first()
            )
        if not row:
            raise Rejected("無可取消的排程")
        self.end(row, "cancelled", "已取消")
        return {"id": key}

    def recover(self):
        with self.ledger.engine.connect() as db:
            interrupted = (
                db.execute(select(jobs).where(jobs.c.state == "running"))
                .mappings()
                .all()
            )
        for row in interrupted:
            self.end(row, "failed", "服務重啟，請重新排程")

    def tick(self, key=None):
        if self.directory:
            self.directory.sync()
        claim = secrets.token_hex(16)
        with self.ledger.write() as db:
            row = (
                db.execute(
                    select(jobs)
                    .where(
                        jobs.c.state == "queued",
                        jobs.c.due <= int(time.time()),
                        jobs.c.id == key if key else True,
                    )
                    .order_by(jobs.c.due, jobs.c.id)
                    .limit(1)
                    .with_for_update()
                )
                .mappings()
                .first()
            )
            if not row:
                return False
            db.execute(
                update(jobs)
                .where(jobs.c.id == row.id)
                .values(
                    state="running",
                    started=int(time.time()),
                    params={
                        **row.params,
                        "claim": claim,
                        "attempt": row.params.get("attempt", 0) + 1,
                    },
                )
            )
            record(
                db, row.actor, "edit.running", row.doc, row.version, reason=str(row.id)
            )
        with self.ledger.engine.connect() as db:
            row = db.execute(select(jobs).where(jobs.c.id == row.id)).mappings().one()
        if row.state != "running" or row.params.get("claim") != claim:
            return False
        try:
            with self.ledger.write() as db:
                doc = document(db, row.doc, editing=True)
                if doc.owner != row.actor or self.roles.get(row.actor) != "employee":
                    raise Rejected("編輯權限已撤回", 403)
                if row.version != doc.version:
                    raise Rejected("版本已變更")
                body, reason = self.ledger.read_version(db, row.doc, row.version)
                if reason or len(body) > 256 * 1024:
                    raise Rejected("原檔驗證失敗或超過 256 KiB", 422)
            source = body.decode("utf8")
            find = row.params["find"]
            replacement = row.params["replacement"]
            if row.params.get("repeat", "once") != "once":
                replacement = render_date(replacement, row.due)
                if source.count(find) != 1 or replacement in source:
                    raise Rejected("週期排程須有唯一的替換位置且新文字不可重複", 422)
            from .governance import current

            with self.ledger.engine.connect() as db:
                policy = current(db)[1]
            check_edit(find, replacement, policy=policy)
            output = transform(source, find, replacement)
            if self.directory:
                self.directory.sync()
                if self.roles.get(row.actor) != "employee":
                    raise Rejected("編輯權限已撤回", 403)
            self.ledger.publish(
                row.actor,
                doc.name,
                output,
                row.doc,
                row.version,
                job=row.id,
                claim=claim,
            )
        except Rejected as exc:
            if key and exc.status == 503:
                from .worker import retry

                with self.ledger.write() as db:
                    current = (
                        db.execute(
                            select(jobs).where(jobs.c.id == row.id).with_for_update()
                        )
                        .mappings()
                        .one()
                    )
                    if (
                        current.state == "running"
                        and current.params.get("claim") == claim
                    ):
                        retry(db, current, str(exc))
            else:
                self.end(row, "failed", str(exc))
        except Exception:
            self.end(row, "failed", "編輯失敗，原版本保留")
        return True

    def work(self, stop):
        while not stop.is_set():
            try:
                if self.tick():
                    continue
            except Exception:
                logging.error("Schedule polling failed")
            stop.wait(1)
