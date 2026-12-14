"""Exercise the complete code flow against a short-lived, isolated TLS issuer."""

import base64
import json
import os
import secrets
import ssl
import subprocess
import tempfile
import time
from pathlib import Path
from uuid import uuid4
from unittest.mock import patch

import bcrypt
import httpx
from fastapi.testclient import TestClient
from enterprise.identity import Directory
from enterprise.server import make_app

issuer = "https://127.0.0.1:15556"
origin = "http://127.0.0.1:18094"
redirect = origin + "/api/sso/callback"


def verify(tmp):
    uid = str(uuid4())
    password = secrets.token_urlsafe(24)
    email = "demo@example.org"
    subject = (
        base64.urlsafe_b64encode(b"\x0a\x24" + uid.encode() + b"\x12\x05local")
        .decode()
        .rstrip("=")
    )
    cert = tmp / "cert.pem"
    subprocess.run(
        [
            "openssl",
            "req",
            "-x509",
            "-newkey",
            "rsa:2048",
            "-nodes",
            "-days",
            "1",
            "-subj",
            "/CN=localhost",
            "-addext",
            "subjectAltName=IP:127.0.0.1",
            "-keyout",
            tmp / "key.pem",
            "-out",
            cert,
        ],
        check=True,
        stderr=subprocess.DEVNULL,
    )
    cfg = dict(
        issuer=issuer,
        storage=dict(type="sqlite3", config={"file": ":memory:"}),
        web=dict(
            https="0.0.0.0:5556",
            tlsCert="/etc/demo/cert.pem",
            tlsKey="/etc/demo/key.pem",
        ),
        oauth2=dict(skipApprovalScreen=True),
        enablePasswordDB=True,
        staticPasswords=[
            dict(
                email=email,
                hash=bcrypt.hashpw(password.encode(), bcrypt.gensalt()).decode(),
                username="demo",
                userID=uid,
            )
        ],
        staticClients=[
            dict(
                id="tracecase-browser",
                public=True,
                redirectURIs=[redirect],
                name="TraceCase",
            )
        ],
    )
    (tmp / "dex.json").write_text(json.dumps(cfg))
    directory = tmp / "directory.json"
    conf = dict(
        issuer=issuer,
        jwks=issuer + "/keys",
        audience="tracecase-api",
        oidc=dict(
            client_id="tracecase-browser",
            authorization_endpoint=issuer + "/auth",
            token_endpoint=issuer + "/token",
            redirect_uri=redirect,
        ),
        accounts={subject: dict(id="employee1", role="employee", unit="finance")},
    )
    directory.write_text(json.dumps(conf))
    cid = subprocess.check_output(
        [
            "docker",
            "run",
            "--rm",
            "-d",
            "--user",
            "0",
            "-p",
            "127.0.0.1:15556:5556",
            "-v",
            str(tmp) + ":/etc/demo:ro",
            "ghcr.io/dexidp/dex:v2.43.1",
            "dex",
            "serve",
            "/etc/demo/dex.json",
        ],
        text=True,
    ).strip()
    try:
        with httpx.Client(
            verify=ssl.create_default_context(cafile=str(cert)), trust_env=False
        ) as idp:
            for _ in range(60):
                try:
                    if (
                        idp.get(
                            issuer + "/.well-known/openid-configuration"
                        ).status_code
                        == 200
                    ):
                        break
                except httpx.HTTPError:
                    pass
                time.sleep(0.25)
            else:
                raise RuntimeError("Dex startup failed")
            with patch.dict(os.environ, TRACECASE_IDP_CA=str(cert)):
                os.environ.pop("TRACECASE_OIDC_SECRET", None)
                app = make_app(
                    "sqlite:///" + str(tmp / "test.db"), directory=Directory(directory)
                )
                with TestClient(app, base_url=origin, follow_redirects=False) as client:
                    start = client.get("/api/sso/start")
                    page = idp.get(start.headers["location"], follow_redirects=True)
                    assert page.status_code == 200 and str(page.url).startswith(
                        issuer + "/auth/"
                    )
                    result = idp.post(
                        page.url, data=dict(login=email, password=password)
                    )
                    for _ in range(4):
                        location = result.headers["location"]
                        if location.startswith(redirect + "?"):
                            break
                        location = result.url.join(location)
                        assert str(location).startswith(issuer + "/")
                        result = idp.get(location)
                    assert location.startswith(redirect + "?")
                    callback = client.get(location)
                    assert callback.status_code == 303, callback.text
                    assert client.get("/api/workspace").json()["user"] == "employee1"
                    assert client.get(location).status_code == 401
                    conf["accounts"] = {}
                    directory.write_text(json.dumps(conf))
                    assert client.get("/api/workspace").status_code == 401
                    print(
                        "Dex TLS + PKCE: login, identity mapping, replay rejection and session revocation passed"
                    )
    finally:
        subprocess.run(["docker", "stop", cid], stdout=subprocess.DEVNULL, check=False)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(
        dir="/private/tmp" if Path("/private/tmp").exists() else None
    ) as path:
        verify(Path(path))
