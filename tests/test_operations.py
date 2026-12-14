import io
import json
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock

import jwt
from cryptography.hazmat.primitives.asymmetric import rsa
from fastapi.testclient import TestClient
from openpyxl import Workbook
from PIL import Image, ImageDraw, ImageFont
from sqlalchemy import select, update

from enterprise.identity import Directory
from enterprise.inspection import inspect
from enterprise.ledger import Rejected, cases, files
from enterprise.seal import signing_key
from enterprise.server import make_app


def auth(name):
    return {"Authorization": "Bearer " + name}


class Operations(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.url = "sqlite:///" + tmp.name + "/test.db"
        self.key = signing_key(self.root)
        self.app = make_app(self.url, demo=True, key=self.key)
        self.db = self.app.state.ledger
        self.addCleanup(self.db.engine.dispose)
        self.client = TestClient(self.app, base_url="http://localhost")
        self.owner = "FIN-17"
        self.peer = "FIN-18"
        self.soc = auth("SOC-04")
        self.aud = auth("AUD-01")
        self.body = b"email,salary\nsample@example.org,4321"
        self.db.publish(self.owner, "data.csv", self.body)

    def approved(self, n=1, user=None):
        key = self.db.request(
            user or self.owner, 1, 1, "monthly", "unique-no-" + str(n)
        )["id"]
        self.db.decide("MGR-02", key, True)
        return key

    def deliver(self, n=1):
        key = self.approved(n)
        _, body = self.db.reserve(self.owner, key)
        self.db.finish(self.owner, key, "completed", len(body))
        return key

    def test_masked_preview_and_grant_revocation(self):
        base = "/api/documents/1/1/"
        self.assertEqual(
            self.client.post(base + "preview", headers=auth(self.peer)).status_code, 403
        )
        result = self.client.post(
            base + "grant",
            headers=auth(self.owner),
            json=dict(recipient=self.peer, enable=True),
        )
        self.assertEqual(result.status_code, 200)
        view = self.db.view(self.peer, "employee")
        self.assertEqual(view["documents"][0]["scan"]["level"], "L4")
        preview = self.client.post(base + "preview", headers=auth(self.peer)).json()
        self.assertIn(self.peer, preview["watermark"])
        self.assertEqual(preview["lines"], ["email │ salary", "●●● │ ●●●"])
        key = self.approved(user=self.peer)
        self.db.grant(self.owner, 1, 1, self.peer, False)
        self.assertFalse(self.db.view(self.peer, "employee")["documents"])
        self.db.grant(self.owner, 1, 1, self.peer, True)
        with self.assertRaises(Rejected):
            self.db.reserve(self.peer, key)
        self.db.publish(self.owner, "data.csv", b"clean", 1, 1)
        self.assertFalse(self.db.view(self.peer, "employee")["documents"])
        kinds = {e["kind"] for e in self.db.evidence(key)}
        self.assertTrue(
            {"preview.masked", "grant.revoked", "approval.invalidated"} <= kinds
        )

    def test_inspection_failures(self):
        for name, data in [
            ("bad.xlsx", b"junk"),
            ("bad.pdf", b"junk"),
            ("bad.txt", b"-----BEGIN PRIVATE KEY-----"),
        ]:
            response = self.client.post(
                "/api/documents?name=" + name, headers=auth(self.owner), content=data
            )
            self.assertEqual(response.status_code, 422)
        self.assertEqual(len(self.db.view(self.owner, "employee")["documents"]), 1)
        book = Workbook()
        book.active.append(["salary", "0900000000"])
        stream = io.BytesIO()
        book.save(stream)
        scan = inspect("data.xlsx", stream.getvalue())
        self.assertEqual(scan["fields"], {"薪資欄位": 1, "行動電話": 1})

    @unittest.skipUnless(shutil.which("tesseract"), "requires English OCR")
    def test_scanned_pdf(self):
        image = Image.new("RGB", (1000, 300), "white")
        ImageDraw.Draw(image).text(
            (90, 60), "SALARY", font=ImageFont.load_default(size=104), fill="black"
        )
        output = io.BytesIO()
        image.save(output, format="PDF", resolution=144)
        scan = inspect("scan.pdf", output.getvalue())
        self.assertEqual((scan["level"], scan["method"]), ("L4", "OCR"))

    def test_object_digest_and_storage_outage(self):
        bucket = Mock()
        bucket.put.return_value = "object"
        self.db.bucket = bucket
        self.db.publish(self.owner, "data.csv", b"salary", 1, 1)
        with self.db.engine.connect() as db:
            self.assertEqual(
                db.scalar(select(files.c.body).where(files.c.version == 2)), b""
            )
        key = self.db.request(self.owner, 1, 2, "export", "nonce-222")["id"]
        self.db.decide("MGR-02", key, True)
        bucket.read.side_effect = [OSError(), b"changed", b"salary"]
        for reason in ("storage_unavailable", "integrity_error"):
            with self.assertRaises(Rejected):
                self.db.reserve(self.owner, key)
            self.assertEqual(self.db.evidence(key)[-1]["reason"], reason)
        self.assertEqual(self.db.reserve(self.owner, key)[1], b"salary")

    def test_queue_and_burst_scope(self):
        for i in range(3):
            self.deliver(i)
        alerts = self.client.get("/api/alerts", headers=self.soc).json()
        self.assertEqual(
            [a["rule"] for a in alerts],
            ["十分鐘內交付三次", "敏感文件交付", "敏感文件交付"],
        )
        path = "/api/cases/" + str(alerts[0]["id"])
        self.client.post(path, headers=self.soc, json=dict(action="open", revision=0))
        self.deliver(4)
        run = self.client.post(
            path + "/query", headers=self.soc, json=dict(group="complete")
        ).json()
        self.assertEqual(len(run["citations"]), 3)
        self.assertIn(str(3 * len(self.body)) + " bytes", run["summary"])
        self.assertEqual(self.client.get(path, headers=self.aud).status_code, 403)
        self.assertEqual(
            self.client.post(
                path + "/query", headers=auth(self.owner), json=dict(group="all")
            ).status_code,
            403,
        )

    def test_signed_review_and_tamper_detection(self):
        self.deliver()
        route = "/api/cases/5"

        def change(action, actor, revision, query=None):
            return self.client.post(
                route,
                headers=actor,
                json=dict(action=action, note="已查證", revision=revision, query=query),
            ).status_code

        self.assertEqual(change("open", self.soc, 0), 200)
        self.assertEqual(change("submit", self.soc, 1, {"group": "refused"}), 422)
        self.assertEqual(change("submit", self.soc, 1, {"group": "complete"}), 200)
        self.assertEqual(change("close", self.soc, 2), 403)
        self.assertEqual(change("close", self.aud, 1), 409)
        self.assertEqual(
            self.client.get(route + "/report", headers=self.aud).status_code, 409
        )
        self.assertEqual(change("close", self.aud, 2), 200)
        self.assertEqual(change("return", self.aud, 3), 409)
        restored = make_app(self.url, demo=True, key=signing_key(self.root))
        self.addCleanup(restored.state.ledger.engine.dispose)
        client = TestClient(restored, base_url="http://localhost")
        envelope = client.get(route + "/report", headers=self.aud).json()
        self.assertEqual(envelope["payload"]["history"][1]["query"]["citations"], [5])
        report = self.root / "report.json"

        def verify():
            report.write_text(json.dumps(envelope))
            return subprocess.run(
                [
                    sys.executable,
                    "-m",
                    "enterprise.seal",
                    str(report),
                    "--public",
                    str(self.root / "signing.pub"),
                ],
                capture_output=True,
            ).returncode

        self.assertEqual(verify(), 0)
        envelope["payload"]["events"][-1]["bytes"] = 987
        self.assertNotEqual(verify(), 0)
        with self.db.write() as db:
            db.execute(update(cases).values(envelope=envelope))
        self.assertEqual(
            client.get(route + "/report", headers=self.aud).status_code, 409
        )

    def test_jwt_issuer_audience_and_unit(self):
        config = self.root / "directory.json"
        issuer = "https://issuer.example.org"
        config.write_text(
            json.dumps(
                dict(
                    issuer=issuer,
                    audience="gateway",
                    jwks=issuer + "/keys",
                    accounts={
                        "one": dict(id=self.owner, unit="a", role="employee"),
                        "two": dict(id="MGR-02", unit="b", role="manager"),
                    },
                )
            )
        )
        directory = Directory(config)
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        directory.keys = Mock()
        directory.keys.get_signing_key_from_jwt.return_value = SimpleNamespace(
            key=key.public_key()
        )

        def claims(**kwargs):
            data = dict(
                iss=issuer,
                sub="two",
                aud="gateway",
                iat=int(time.time()),
                exp=int(time.time()) + 60,
            )
            data.update(kwargs)
            return auth(jwt.encode(data, key, algorithm="RS256"))

        app = make_app(self.url, directory=directory, key=self.key)
        self.addCleanup(app.state.ledger.engine.dispose)
        client = TestClient(app, base_url="http://localhost")
        self.db.request(self.owner, 1, 1, "sample", "12345678")
        for bad in (
            claims(iss="other"),
            claims(sub="missing"),
            claims(exp=0),
            claims(aud="other"),
            self.soc,
        ):
            self.assertEqual(client.get("/api/workspace", headers=bad).status_code, 401)
        self.assertFalse(
            client.get("/api/workspace", headers=claims()).json()["requests"]
        )
        self.assertEqual(
            client.post(
                "/api/requests/1/decision", headers=claims(), json=dict(approve=True)
            ).status_code,
            403,
        )
