"""Local authorization server fixture. Real RS256 signatures, in-memory token exchange."""

import json
import time
from types import SimpleNamespace
from unittest.mock import Mock
from urllib.parse import parse_qs, urlsplit

import httpx
import jwt
from cryptography.hazmat.primitives.asymmetric import rsa

from enterprise.identity import Directory
from enterprise.sso import challenge


class Issuer:
    def __init__(self, root):
        self.key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        self.codes = {}
        self.override = {}
        self.issuer = "https://test.invalid"
        path = root / "directory.json"
        path.write_text(
            json.dumps(
                dict(
                    issuer=self.issuer,
                    audience="documents",
                    jwks=self.issuer + "/keys",
                    accounts={
                        "sub17": dict(id="FIN-17", unit="finance", role="employee")
                    },
                    oidc=dict(
                        client_id="tracecase-client",
                        authorization_endpoint=self.issuer + "/authorize",
                        token_endpoint=self.issuer + "/token",
                        redirect_uri="http://localhost/api/sso/callback",
                    ),
                )
            )
        )
        self.directory = Directory(path)
        self.directory.keys = Mock()
        self.directory.keys.get_signing_key_from_jwt.return_value = SimpleNamespace(
            key=self.key.public_key()
        )

    def start(self, client):
        response = client.get("/api/sso/start", follow_redirects=False)
        assert response.status_code == 303
        params = parse_qs(urlsplit(response.headers["location"]).query)
        assert params["code_challenge_method"] == ["S256"]
        state = params["state"][0]
        self.codes[state] = params
        return {"code": state, "state": state}

    def respond(self, request):
        assert str(request.url) == self.issuer + "/token"
        data = parse_qs(request.content.decode())
        params = self.codes.pop(data["code"][0])
        assert challenge(data["code_verifier"][0]) == params["code_challenge"][0]
        now = int(time.time())
        claims = dict(
            iss=self.issuer,
            sub="sub17",
            iat=now,
            exp=now + 120,
            aud="tracecase-client",
            nonce=params["nonce"][0],
        )
        claims.update(self.override)
        token = jwt.encode(claims, self.key, algorithm="RS256")
        return httpx.Response(200, json={"id_token": token}, request=request)
