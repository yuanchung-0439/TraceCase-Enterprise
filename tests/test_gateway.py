import asyncio
import json
import os
import secrets
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from unittest.mock import patch

import httpx
from fastapi.testclient import TestClient
from sqlalchemy import update
from enterprise import assistant
from enterprise.ledger import files, requests
from enterprise.server import Delivery, ROLES, make_app


class Gateway(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.app = make_app("sqlite:///" + tmp.name + "/db", demo=True)
        self.ledger = self.app.state.ledger
        self.addCleanup(self.ledger.engine.dispose)
        self.client = TestClient(self.app, base_url="http://localhost")
        self.doc = self.ledger.publish("FIN-17", "test.csv", b"synthetic")["doc"]
        self.key = self.ledger.request("FIN-17", self.doc, 1, "monthly", "abc-12345")[
            "id"
        ]
        self.url = f"/api/requests/{self.key}"
        self.worker = {"Authorization": "Bearer FIN-17"}
        self.manager = {"Authorization": "Bearer MGR-02"}

    def approve(self):
        self.assertEqual(
            self.client.post(
                self.url + "/decision", json={"approve": True}, headers=self.manager
            ).status_code,
            200,
        )

    def test_key_mode_rejects_demo_identity(self):
        keys = {user: secrets.token_hex(32) for user in ROLES}
        app = make_app(str(self.ledger.engine.url), tokens=keys)
        self.addCleanup(app.state.ledger.engine.dispose)
        client = TestClient(app, base_url="http://localhost")
        self.assertEqual(
            client.get("/api/workspace", headers=self.worker).status_code, 401
        )
        self.assertEqual(
            client.get(
                "/api/workspace", headers={"Authorization": "Bearer " + keys["FIN-17"]}
            ).json()["role"],
            "employee",
        )

    def test_roles_and_owner(self):
        self.assertEqual(
            self.client.post(
                self.url + "/decision", json={"approve": True}, headers=self.worker
            ).status_code,
            403,
        )
        self.assertEqual(
            self.client.get(self.url + "/events", headers=self.manager).status_code, 403
        )
        self.approve()
        other = {"Authorization": "Bearer FIN-18"}
        self.assertEqual(
            self.client.get("/api/workspace", headers=other).json()["documents"], []
        )
        self.assertEqual(
            self.client.post(self.url + "/transfer", headers=other).status_code, 403
        )
        self.assertEqual(self.ledger.evidence(self.key)[-1]["reason"], "wrong_owner")
        self.assertEqual(
            self.client.post(self.url + "/transfer", headers=self.worker).content,
            b"synthetic",
        )

    def test_identical_request_and_conflicting_nonce(self):
        for purpose, status in [("monthly", 200), ("other", 409)]:
            response = self.client.post(
                "/api/requests",
                headers=self.worker,
                json=dict(doc=self.doc, version=1, purpose=purpose, nonce="abc-12345"),
            )
            self.assertEqual(response.status_code, status)
        self.assertEqual(len(self.ledger.evidence(self.key)), 2)

    def test_version_invalidates_approval(self):
        self.approve()
        self.ledger.publish("FIN-17", "test.csv", b"updated", self.doc, 1)
        self.assertEqual(
            self.client.post(self.url + "/transfer", headers=self.worker).status_code,
            403,
        )
        self.assertEqual(
            self.ledger.evidence(self.key)[-2]["kind"], "approval.invalidated"
        )

    def test_expired(self):
        self.approve()
        with self.ledger.write() as db:
            db.execute(update(requests).values(expires=1))
        self.assertEqual(
            self.client.post(self.url + "/transfer", headers=self.worker).status_code,
            403,
        )
        self.assertEqual(self.ledger.evidence(self.key)[-1]["reason"], "expired")

    def test_integrity_mismatch(self):
        self.approve()
        with self.ledger.write() as db:
            db.execute(update(files).values(body=b"changed"))
        self.assertEqual(
            self.client.post(self.url + "/transfer", headers=self.worker).status_code,
            403,
        )
        self.assertEqual(
            self.ledger.evidence(self.key)[-1]["reason"], "integrity_error"
        )

    def assert_single(self, app, key):
        client = TestClient(app, base_url="http://localhost")
        with ThreadPoolExecutor(max_workers=4) as pool:
            statuses = list(
                pool.map(
                    lambda _: (
                        client.post(
                            f"/api/requests/{key}/transfer", headers=self.worker
                        ).status_code
                    ),
                    range(4),
                )
            )
        self.assertEqual(sorted(statuses), [200, 403, 403, 403])
        rows = app.state.ledger.evidence(key)
        self.assertEqual(sum(e["kind"] == "transfer.started" for e in rows), 1)
        self.assertEqual(assistant.suggest(rows, None)["outcome"], "transfer.completed")

    def test_contention(self):
        self.approve()
        self.assert_single(self.app, self.key)

    @unittest.skipUnless(
        os.getenv("TEST_POSTGRES_URL"), "requires dedicated PostgreSQL test service"
    )
    def test_pg_contention(self):
        app = make_app(os.environ["TEST_POSTGRES_URL"], demo=True)
        ledger = app.state.ledger
        self.addCleanup(ledger.engine.dispose)
        doc = ledger.publish("FIN-17", "test.csv", b"demo")["doc"]
        key = ledger.request("FIN-17", doc, 1, "monthly", secrets.token_hex(16))["id"]
        ledger.decide("MGR-02", key, True)
        self.assert_single(app, key)

    def test_recovery_never_infers_completion(self):
        self.approve()
        self.ledger.reserve("FIN-17", self.key)
        self.ledger.recover()
        self.assertEqual(self.ledger.evidence(self.key)[-1]["kind"], "transfer.unknown")

    def test_transport_error(self):
        self.approve()
        name, data = self.ledger.reserve("FIN-17", self.key)

        async def broken(message):
            if message["type"] == "http.response.body":
                raise OSError()

        with self.assertRaises(OSError):
            asyncio.run(
                Delivery(self.ledger, "FIN-17", self.key, name, data)({}, None, broken)
            )
        last = self.ledger.evidence(self.key)[-1]
        self.assertEqual((last["kind"], last["bytes"]), ("transfer.interrupted", 0))

    def test_llm_rejects_wrong_task_or_citation(self):
        self.approve()
        self.client.post(self.url + "/transfer", headers=self.worker)
        rows = self.ledger.evidence(self.key)
        last = rows[-1]["id"]
        with patch("httpx.Client.post") as post:
            for task, event, mode in [
                ("endpoint", last, "verified"),
                ("reconcile", last, "rejected"),
                ("endpoint", last + 1, "rejected"),
            ]:
                draft = dict(event=event, task=task, question="是否已核對？")
                post.return_value.json.return_value = {
                    "message": {"content": json.dumps(draft)}
                }
                self.assertEqual(assistant.suggest(rows, "model")["mode"], mode)
                payload = str(post.call_args.kwargs["json"])
                for value in ["FIN-17", "monthly", "synthetic", "test.csv"]:
                    self.assertNotIn(value, payload)
            post.side_effect = httpx.ConnectError("offline")
            self.assertEqual(assistant.suggest(rows, "model")["mode"], "offline")
