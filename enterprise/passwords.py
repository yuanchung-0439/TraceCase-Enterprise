"""Password directory and short-lived browser JWTs for the single gateway."""

import argparse
from collections import deque
from getpass import getpass
from hashlib import scrypt
import os
import re
import secrets
import sys
from threading import BoundedSemaphore, Lock
import time

from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi import HTTPException
from fastapi.responses import JSONResponse
import jwt
from pydantic import BaseModel, ConfigDict, Field, SecretStr
from sqlalchemy import select, update

from . import deployment
from .identity import revoke
from .ledger import Ledger, accounts, bindings

ROLES = ("employee", "manager", "analyst", "reviewer", "admin")
COOKIE = "tc_jwt"
TTL = 1800
ISSUER = "tracecase-enterprise"
AUDIENCE = "tracecase-workspace"


class Login(BaseModel):
    model_config = ConfigDict(extra="forbid")
    username: str = Field(pattern=r"^[a-zA-Z0-9_-]{1,64}$")
    password: SecretStr = Field(min_length=1, max_length=128)


class ChangePassword(BaseModel):
    model_config = ConfigDict(extra="forbid")
    current: SecretStr = Field(min_length=1, max_length=128)
    password: SecretStr = Field(min_length=12, max_length=128)


def derive(password, salt):
    return scrypt(
        password.encode(), salt=salt, n=2**15, r=8, p=3, maxmem=64 << 20, dklen=32
    )


def password_record(password):
    if not 12 <= len(password) <= 128 or not password.strip():
        raise ValueError("密碼需為 12 至 128 字")
    salt = secrets.token_bytes(16)
    return dict(
        salt=salt, digest=derive(password, salt), revision=secrets.token_hex(16)
    )


def manage(
    ledger,
    name,
    *,
    password=None,
    role=None,
    unit=None,
    disable=False,
    expected=None,
    create_only=False,
):
    if not re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", name):
        raise ValueError("無效帳號")
    values = {} if disable else password_record(password)
    with ledger.write() as db:
        if db.scalar(select(bindings.c.account).limit(1)):
            raise ValueError("企業目錄已綁定此資料庫")
        row = db.execute(
            select(accounts).where(accounts.c.name == name).with_for_update()
        ).first()
        if row and create_only:
            raise ValueError("帳號已存在，未變更原有設定")
        if expected is not None and (
            not row or not row.active or row.revision != expected
        ):
            raise HTTPException(401, "請重新登入")
        if not row:
            if (
                disable
                or role not in ROLES
                or not unit
                or not unit.strip()
                or len(unit) > 64
            ):
                raise ValueError("新帳號需提供有效角色與單位")
            db.execute(
                accounts.insert().values(
                    name=name, role=role, unit=unit, active=True, **values
                )
            )
        else:
            if (role and role != row.role) or (unit and unit != row.unit):
                raise ValueError("既有帳號不可重新指派角色與單位")
            if disable:
                revoke(db, name)
                values = dict(revision=secrets.token_hex(16))
            db.execute(
                update(accounts)
                .where(accounts.c.name == name)
                .values(active=not disable, **values)
            )


def prompt():
    if not sys.stdin.isatty():
        raise ValueError("請使用互動式終端機")
    password = getpass("新密碼（12 至 128 字） ")
    if password != getpass("確認新密碼 "):
        raise ValueError("兩次輸入的密碼不符")
    return password


def operator_ledger():
    if os.getenv("TRACECASE_DIRECTORY") or (
        deployment.production() and os.getenv("TRACECASE_AUTH") != "password"
    ):
        raise ValueError("請在帳密模式下操作")
    url = os.getenv("TRACECASE_DATABASE_URL")
    if deployment.production() and not (url or "").startswith("postgresql+psycopg://"):
        raise ValueError("正式模式需要 PostgreSQL")
    os.makedirs("data", mode=0o700, exist_ok=True)
    return Ledger(url or "sqlite:///data/documents.sqlite3")


class PasswordDirectory:
    browser = None

    def __init__(self):
        self.roles, self.units = {}, {}
        self.key = Ed25519PrivateKey.generate()
        self.sessions = {}
        self.attempts = deque()
        self.lock = Lock()
        self.slots = BoundedSemaphore(2)

    def bind(self, ledger):
        self.ledger = ledger
        with ledger.engine.connect() as db:
            if db.scalar(select(bindings.c.account).limit(1)):
                raise ValueError("企業目錄資料庫不能切換至帳密登入")
        self.sync()

    def sync(self):
        with self.lock, self.ledger.engine.connect() as db:
            rows = db.execute(
                select(accounts.c.name, accounts.c.role, accounts.c.unit).where(
                    accounts.c.active
                )
            ).all()
            active = {r.name for r in rows}
            for name in self.roles.keys() - active:
                self.roles.pop(name)
                self.units.pop(name)
            self.units.update({r.name: r.unit for r in rows})
            self.roles.update({r.name: r.role for r in rows})

    def check(self, request, name, password):
        if request.headers.get("X-TraceCase") != "1":
            raise HTTPException(403, "需要同源操作標記")
        now = time.monotonic()
        with self.lock:
            while self.attempts and self.attempts[0][0] <= now - 60:
                self.attempts.popleft()
            if (
                len(self.attempts) >= 120
                or sum(n == name for _, n in self.attempts) >= 6
            ):
                raise HTTPException(429, "請稍後再試")
            self.attempts.append((now, name))
        if not self.slots.acquire(False):
            raise HTTPException(429, "登入忙碌，請稍後再試")
        try:
            with self.ledger.engine.connect() as db:
                row = db.execute(
                    select(accounts).where(accounts.c.name == name)
                ).first()
            value = derive(password, row.salt if row else bytes(16))
            if (
                not row
                or not row.active
                or not secrets.compare_digest(row.digest, value)
            ):
                raise HTTPException(
                    403 if "jwt_id" in request.scope else 401, "帳號或密碼錯誤"
                )
            return row
        finally:
            self.slots.release()

    def login(self, request, data):
        row = self.check(request, data.username, data.password.get_secret_value())
        now = int(time.time())
        nonce = secrets.token_hex(24)
        token = jwt.encode(
            dict(
                iss=ISSUER,
                aud=AUDIENCE,
                sub=row.name,
                jti=nonce,
                iat=now,
                exp=now + TTL,
                rev=row.revision,
            ),
            self.key,
            algorithm="EdDSA",
        )
        with self.lock:
            self.sessions = {k: v for k, v in self.sessions.items() if v > now}
            self.sessions[nonce] = now + TTL
        request.scope["actor"] = row.name
        reply = JSONResponse(dict(user=row.name, expires=now + TTL))
        reply.set_cookie(
            COOKIE,
            token,
            max_age=TTL,
            httponly=True,
            secure=deployment.production(),
            samesite="strict",
            path="/api",
        )
        return reply

    def current(self, request):
        if request.headers.get("authorization"):
            return None
        raw = request.cookies.get(COOKIE)
        if not raw:
            return None
        try:
            value = jwt.decode(
                raw,
                self.key.public_key(),
                algorithms=["EdDSA"],
                issuer=ISSUER,
                audience=AUDIENCE,
                options={"require": ["sub", "exp", "iat", "jti", "rev", "iss", "aud"]},
            )
        except jwt.PyJWTError:
            return None
        with self.lock:
            if self.sessions.get(value["jti"], 0) <= time.time():
                return None
        with self.ledger.engine.connect() as db:
            rev = db.scalar(
                select(accounts.c.revision).where(
                    accounts.c.name == value["sub"], accounts.c.active
                )
            )
        if rev != value["rev"] or value["sub"] not in self.roles:
            return None
        if request.method == "POST" and request.headers.get("X-TraceCase") != "1":
            raise HTTPException(403, "需要同源操作標記")
        request.scope["jwt_id"] = value["jti"]
        request.scope["jwt_revision"] = rev
        return value["sub"]

    def logout(self, request):
        with self.lock:
            self.sessions.pop(request.scope.get("jwt_id"), None)
        reply = JSONResponse(dict(ok=True))
        reply.delete_cookie(
            COOKIE,
            path="/api",
            secure=deployment.production(),
            httponly=True,
            samesite="strict",
        )
        return reply

    def change(self, request, name, data):
        self.check(request, name, data.current.get_secret_value())
        try:
            manage(
                self.ledger,
                name,
                password=data.password.get_secret_value(),
                expected=request.scope["jwt_revision"],
            )
        except ValueError as e:
            raise HTTPException(422, str(e)) from None
        return self.logout(request)


def main():
    parser = argparse.ArgumentParser(description="TraceCase Enterprise 帳號維護")
    parser.add_argument("action", choices=["set", "disable", "list"])
    parser.add_argument("name", nargs="?")
    parser.add_argument("--role", choices=ROLES)
    parser.add_argument("--unit")
    args = parser.parse_args()
    try:
        ledger = operator_ledger()
        if args.action == "list":
            with ledger.engine.connect() as db:
                for row in db.execute(
                    select(
                        accounts.c.name,
                        accounts.c.role,
                        accounts.c.unit,
                        accounts.c.active,
                    )
                ):
                    print(*row)
            return
        if not args.name:
            parser.error("請提供帳號")
        manage(
            ledger,
            args.name,
            password=prompt() if args.action == "set" else None,
            role=args.role,
            unit=args.unit,
            disable=args.action == "disable",
        )
        print("已更新帳號", args.name)
    except ValueError as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
