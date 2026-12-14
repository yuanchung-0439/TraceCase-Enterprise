"""Single-process OIDC authorization code login for a registered origin."""

import base64
import hashlib
import os
import secrets
import ssl
import time
from threading import Lock
from urllib.parse import urlencode, urlsplit

from . import deployment

import httpx
import jwt
from fastapi import HTTPException
from starlette.responses import JSONResponse, RedirectResponse

SESSION = "tc_session"
ATTEMPT = "tc_attempt"


def random_key():
    return secrets.token_urlsafe(36)


def challenge(verifier):
    return (
        base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest())
        .decode()
        .rstrip("=")
    )


def tls_context():
    return ssl.create_default_context(cafile=os.getenv("TRACECASE_IDP_CA"))


class BrowserLogin:
    def __init__(self, config):
        self.client = config["client_id"]
        self.authorize = config["authorization_endpoint"]
        self.exchange = config["token_endpoint"]
        self.redirect = config["redirect_uri"]
        callback = urlsplit(self.redirect)
        self.secure = deployment.production()
        if self.secure:
            if (
                not self.client
                or self.redirect != deployment.origin() + "/api/sso/callback"
            ):
                raise ValueError("正式回呼必須符合 TRACECASE_ORIGIN")
        elif (
            not self.client
            or callback.hostname not in ("localhost", "127.0.0.1")
            or self.redirect != "http://" + callback.netloc + "/api/sso/callback"
            or callback.username
        ):
            raise ValueError("SSO 需指定本機回呼網址")
        for endpoint in (self.authorize, self.exchange):
            url = urlsplit(endpoint)
            if (
                url.scheme != "https"
                or not url.hostname
                or url.username
                or url.query
                or url.fragment
            ):
                raise ValueError("請使用完整 HTTPS 身分服務端點")
        self.origin = callback.scheme + "://" + callback.netloc
        self.secret = os.environ.get("TRACECASE_OIDC_SECRET")
        self.pending = {}
        self.sessions = {}
        self.lock = Lock()

    def check_host(self, request):
        if request.headers.get("host", "") != urlsplit(self.origin).netloc:
            raise HTTPException(400, "請使用已註冊的登入網址")

    def put(self, table, value, ttl):
        now = time.time()
        with self.lock:
            for k in [k for k, v in table.items() if v[0] <= now]:
                del table[k]
            if len(table) >= 2048:
                raise HTTPException(503, "登入容量已滿")
            key = random_key()
            table[key] = (now + ttl, value)
        return key

    def start(self, request):
        self.check_host(request)
        state, nonce, verifier = random_key(), random_key(), random_key()
        key = self.put(self.pending, (state, nonce, verifier), 300)
        params = dict(
            client_id=self.client,
            redirect_uri=self.redirect,
            response_type="code",
            scope="openid",
            state=state,
            nonce=nonce,
            code_challenge=challenge(verifier),
            code_challenge_method="S256",
        )
        result = RedirectResponse(self.authorize + "?" + urlencode(params), 303)
        result.set_cookie(
            ATTEMPT,
            key,
            max_age=300,
            secure=self.secure,
            httponly=True,
            samesite="lax",
            path="/api/sso",
        )
        return result

    def callback(self, request, code, state, directory):
        self.check_host(request)
        if not code or len(code) > 4096 or len(state) > 128:
            raise HTTPException(400, "登入回呼格式錯誤")
        with self.lock:
            expires, attempt = self.pending.pop(request.cookies.get(ATTEMPT), (0, None))
        if expires <= time.time() or not secrets.compare_digest(
            attempt[0].encode(), state.encode()
        ):
            raise HTTPException(401, "登入狀態已失效，請重新登入")
        data = dict(
            client_id=self.client,
            code=code,
            grant_type="authorization_code",
            redirect_uri=self.redirect,
            code_verifier=attempt[2],
        )
        try:
            with httpx.Client(
                trust_env=False, timeout=10, verify=tls_context()
            ) as client:
                response = client.post(
                    self.exchange,
                    data=data,
                    auth=(self.client, self.secret) if self.secret else None,
                )
                response.raise_for_status()
                token = response.json()["id_token"]
            key = directory.keys.get_signing_key_from_jwt(token)
            claims = jwt.decode(
                token,
                key.key,
                algorithms=["RS256"],
                issuer=directory.issuer,
                audience=self.client,
                options={"require": ["exp", "sub", "iat", "iss", "aud", "nonce"]},
            )
            audience = claims["aud"]
            if (
                (
                    isinstance(audience, list)
                    and len(audience) > 1
                    and "azp" not in claims
                )
                or claims.get("azp", self.client) != self.client
                or claims["nonce"] != attempt[1]
            ):
                raise ValueError()
            account = directory.accounts[claims["sub"]]["id"]
            ttl = min(3600, int(claims["exp"] - time.time()))
            if ttl <= 0:
                raise ValueError()
        except (
            jwt.PyJWTError,
            ValueError,
            TypeError,
            KeyError,
            httpx.HTTPError,
        ) as exc:
            raise HTTPException(401, "身分驗證失敗或未取得權限") from exc
        with self.lock:
            self.sessions.pop(request.cookies.get(SESSION), None)
        session = self.put(self.sessions, account, ttl)
        request.scope["actor"] = account
        result = RedirectResponse("/", 303, headers={"Referrer-Policy": "no-referrer"})
        result.delete_cookie(ATTEMPT, secure=self.secure, path="/api/sso")
        result.set_cookie(
            SESSION,
            session,
            max_age=ttl,
            secure=self.secure,
            httponly=True,
            samesite="lax",
            path="/api",
        )
        return result

    def current(self, request):
        self.check_host(request)
        key = request.cookies.get(SESSION)
        with self.lock:
            expiry, user = self.sessions.get(key, (0, None))
            if expiry <= time.time():
                self.sessions.pop(key, None)
                return None
        if request.method == "POST" and request.headers.get("X-TraceCase") != "1":
            raise HTTPException(403, "需要同源操作標記")
        return user

    def logout(self, request):
        user = self.current(request)
        if user:
            request.scope["actor"] = user
        with self.lock:
            self.sessions.pop(request.cookies.get(SESSION), None)
        result = JSONResponse({"ok": True})
        result.delete_cookie(SESSION, secure=self.secure, path="/api")
        return result
