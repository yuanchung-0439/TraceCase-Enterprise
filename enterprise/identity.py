"""Validate bearer access tokens against one configured issuer and local directory."""

import hashlib
import json
import time
import re
import threading
from urllib.parse import urlsplit

import jwt
from fastapi import HTTPException

from sqlalchemy import select, update, delete, or_
from .ledger import (
    workflows,
    bindings_flow,
    accounts,
    bindings,
    grants,
    docs,
    jobs,
    requests,
    record,
)
from .policies import delegates
from .sso import BrowserLogin, tls_context


def revoke(db, account):
    affected = select(workflows.c.id).where(
        or_(workflows.c.owner == account, workflows.c.reviewer == account)
    )
    db.execute(
        delete(bindings_flow).where(
            or_(bindings_flow.c.actor == account, bindings_flow.c.flow.in_(affected))
        )
    )
    db.execute(
        update(workflows)
        .where(
            workflows.c.id.in_(affected), workflows.c.state.in_(["shared", "submitted"])
        )
        .values(state="private")
    )
    owned = select(docs.c.id).where(docs.c.owner == account)
    db.execute(
        delete(grants).where(
            or_(grants.c.recipient == account, grants.c.doc.in_(owned))
        )
    )
    db.execute(
        delete(delegates).where(
            or_(delegates.c.manager == account, delegates.c.agent == account)
        )
    )
    invalid = db.execute(
        update(requests)
        .where(
            requests.c.status.in_(["approved", "pending"]),
            or_(requests.c.owner == account, requests.c.doc.in_(owned)),
        )
        .values(status="invalidated")
        .returning(requests.c.id, requests.c.doc, requests.c.version)
    ).all()
    for key, doc, v in invalid:
        record(db, "system", "approval.invalidated", doc, v, key, reason="directory")
    cancelled = db.execute(
        update(jobs)
        .where(
            jobs.c.actor == account, jobs.c.state.in_(["review", "queued", "running"])
        )
        .values(
            state="cancelled",
            params={},
            finished=int(time.time()),
            result="身分權限變更",
        )
        .returning(jobs.c.id, jobs.c.doc, jobs.c.version)
    ).all()
    for key, doc, v in cancelled:
        record(db, "system", "edit.cancelled", doc, v, reason=str(key))


def reconcile(ledger, directory):
    # Bind the local account to an issuer and subject across removals and restarts.
    mapping = {
        a["id"]: hashlib.sha256(
            json.dumps([directory.issuer, sub]).encode()
        ).hexdigest()
        for sub, a in directory.accounts.items()
    }
    with ledger.write() as db:
        if db.scalar(select(accounts.c.name).limit(1)):
            raise ValueError("帳密資料庫不能切換至企業目錄")
        rows = db.execute(select(bindings).with_for_update()).mappings().all()
        seen = {row.subject: row.account for row in rows}
        for row in rows:
            if mapping.get(row.account, row.subject) != row.subject:
                raise ValueError("帳號已綁定其他身分")
            role = directory.roles.get(row.account)
            unit = directory.units.get(row.account)
            if (row.role, row.unit) != (role, unit):
                revoke(db, row.account)
                db.execute(
                    update(bindings)
                    .where(bindings.c.account == row.account)
                    .values(role=role, unit=unit)
                )
        for account, subject in mapping.items():
            if subject in seen:
                if seen[subject] != account:
                    raise ValueError("身分已綁定其他帳號")
                continue
            db.execute(
                bindings.insert().values(
                    account=account,
                    subject=subject,
                    role=directory.roles[account],
                    unit=directory.units[account],
                )
            )


class Directory:
    def __init__(self, path):
        self.ledger = None
        self.path = path
        self.lock = threading.RLock()
        self.stamp = path.stat().st_mtime_ns
        config = json.loads(path.read_text())
        self.original = {k: v for k, v in config.items() if k != "accounts"}
        self.issuer = config["issuer"]
        self.audience = config["audience"]
        if not self.audience or any(
            urlsplit(url).scheme != "https" for url in [self.issuer, config["jwks"]]
        ):
            raise ValueError("需要 HTTPS issuer、JWKS URL 和專用 audience")
        self.keys = jwt.PyJWKClient(
            config["jwks"], timeout=4, ssl_context=tls_context()
        )
        self.browser = BrowserLogin(config["oidc"]) if "oidc" in config else None
        if self.browser and self.browser.client == self.audience:
            raise ValueError("登入與 API 必須使用不同的 audience")
        self.accounts = config["accounts"]
        self.roles = {}
        self.units = {}
        for sub, account in self.accounts.items():
            name = account["id"]
            if (
                not isinstance(account["unit"], str)
                or not sub
                or not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", name)
                or name in self.roles
                or not account["unit"]
                or account["role"] not in ("employee", "manager", "analyst", "reviewer")
            ):
                raise ValueError("帳號、角色或單位設定錯誤")
            self.roles[name] = account["role"]
            self.units[name] = account["unit"]

    def bind(self, ledger):
        reconcile(ledger, self)
        self.ledger = ledger

    def sync(self):
        with self.lock:
            try:
                if self.path.stat().st_mtime_ns == self.stamp:
                    return
                new = Directory(self.path)
                if self.original != new.original:
                    raise ValueError()
                if self.ledger:
                    reconcile(self.ledger, new)
                if self.browser:
                    with self.browser.lock:
                        self.browser.sessions.clear()
                        self.browser.pending.clear()
                self.accounts = new.accounts
                self.roles.clear()
                self.roles.update(new.roles)
                self.units.clear()
                self.units.update(new.units)
                self.stamp = new.stamp
            except (OSError, ValueError, TypeError, KeyError, AttributeError) as exc:
                raise HTTPException(503, "身分目錄更新失敗") from exc

    def authenticate(self, auth):
        if not auth.startswith("Bearer "):
            raise HTTPException(401, "需要存取權杖")
        token = auth[7:]
        try:
            key = self.keys.get_signing_key_from_jwt(token)
            claims = jwt.decode(
                token,
                key.key,
                algorithms=["RS256"],
                issuer=self.issuer,
                audience=self.audience,
                options={"require": ["exp", "iat", "sub", "iss", "aud"]},
            )
            return self.accounts[claims["sub"]]["id"]
        except (jwt.PyJWTError, KeyError, ValueError, TypeError) as exc:
            raise HTTPException(401, "權杖無效或未配發權限") from exc
