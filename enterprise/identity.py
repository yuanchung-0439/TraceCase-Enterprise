"""Validate bearer access tokens against one configured issuer and local directory."""

import json
import re
from urllib.parse import urlsplit

import jwt
from fastapi import HTTPException

from .sso import BrowserLogin


class Directory:
    def __init__(self, path):
        config = json.loads(path.read_text())
        self.issuer = config["issuer"]
        self.audience = config["audience"]
        if not self.audience or any(
            urlsplit(url).scheme != "https" for url in [self.issuer, config["jwks"]]
        ):
            raise ValueError("需要 HTTPS issuer、JWKS URL 和專用 audience")
        self.keys = jwt.PyJWKClient(config["jwks"], timeout=4)
        self.browser = BrowserLogin(config["oidc"]) if "oidc" in config else None
        if self.browser and self.browser.client == self.audience:
            raise ValueError("登入與 API 必須使用不同的 audience")
        self.accounts = config["accounts"]
        self.roles = {}
        self.units = {}
        for sub, account in self.accounts.items():
            name = account["id"]
            if (
                not sub
                or not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", name)
                or name in self.roles
                or not account["unit"]
                or account["role"] not in ("employee", "manager", "analyst", "reviewer")
            ):
                raise ValueError("帳號、角色或單位設定錯誤")
            self.roles[name] = account["role"]
            self.units[name] = account["unit"]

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
