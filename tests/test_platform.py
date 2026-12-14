import os
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch, MagicMock

from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient
from sqlalchemy import select, update

from enterprise import archive, retrieval
from enterprise.answers import Inquiry, answer, pick
from enterprise.identity import Directory
from enterprise.ledger import Rejected, docs, filing, jobs, record, Ledger
from enterprise.server import make_app
from enterprise.worker import Dispatcher


class Platform(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.tmp = Path(folder.name)
        app = make_app("sqlite:///" + str(self.tmp / "test.db"), demo=True)
        self.api = TestClient(app, base_url="http://localhost")
        self.addCleanup(self.api.close)
        self.db = app.state.ledger
        self.addCleanup(self.db.engine.dispose)
        self.worker = app.state.scheduler
        self.alice = "FIN-17"
        self.bob = "FIN-18"
        self.manager = "MGR-02"
        self.db.publish(self.alice, "policy.txt", b"salary new 123456\nrate")

    def post(self, path, user=None, status=200, **params):
        response = self.api.post(
            "/api/" + path,
            headers={"Authorization": "Bearer " + (user or self.alice)},
            json=params,
        )
        self.assertEqual(response.status_code, status, response.text)
        return response.json()

    def flow(self, match="review"):
        return self.post(
            "flows",
            name="approve",
            level="L4",
            match=match,
            otherwise="deny",
            find="new",
            replacement="old",
        )["id"]

    def test_folder_rollback_compare_and_edit_lock(self):
        self.db.publish(self.bob, "other.txt", b"other")
        self.post("library", ids=[1, 2], action="move", folder="office", status=403)
        with self.db.engine.connect() as db:
            self.assertIsNone(db.scalar(select(filing.c.doc)))
        self.post("library", ids=[1], action="move", folder="a/../x", status=422)
        self.post("library", ids=[1], action="lock")
        with self.assertRaises(Rejected):
            self.db.publish(self.alice, "policy.txt", b"changed", 1, 1)
        self.post("library", ids=[1], action="unlock")
        self.db.publish(self.alice, "policy.txt", b"updated\nrate", 1, 1)
        url = "/api/documents/1/compare?left=1&right=2"
        for name, code in [(self.alice, 200), (self.bob, 403)]:
            result = self.api.get(url, headers={"Authorization": "Bearer " + name})
            self.assertEqual(result.status_code, code)
            self.assertNotIn("updated", result.text)
            if code == 200:
                self.assertEqual(result.json()["lines"], [1])

    def test_recycle_invalidates_pending_work_and_grants(self):
        self.db.grant(self.alice, 1, 1, self.bob, True)
        self.db.request(self.bob, 1, 1, "test", "request")
        self.db.decide(self.manager, 1, True)
        retrieval.build(self.db, self.alice, 1, 1, None)
        self.post(f"flows/{self.flow()}/1/1")
        self.post("library", ids=[1], action="trash")
        self.assertEqual(self.db.view(self.alice, "employee")["documents"], [])
        self.post("library", ids=[1], action="restore")
        self.assertEqual(self.db.view(self.bob, "employee")["documents"], [])
        self.assertEqual(self.worker.list(self.alice)[0]["state"], "cancelled")
        self.assertEqual(self.post("answers", question="salary")["citations"], [])
        with self.assertRaises(Rejected):
            self.db.reserve(self.bob, 1)

    def test_citation_ownership_masking_and_stale_index(self):
        for doc in [1, 2]:
            if doc == 2:
                self.db.publish(self.alice, "second.txt", b"salary policy")
            retrieval.build(self.db, self.alice, doc, 1, None)
        self.db.grant(self.alice, 1, 1, self.bob, True)
        self.assertFalse(self.post("answers", self.bob, question="salary")["citations"])
        result = self.post("answers", mode="summary", question="salary", ids=[1, 2])
        self.assertEqual({c["doc"] for c in result["citations"]}, {1, 2})
        self.assertNotIn("123456", str(result))

        def remove(*args):
            retrieval.build(self.db, self.alice, 1, 1, None, remove=True)
            return [0], "ollama"

        with (
            patch("enterprise.answers.pick", side_effect=remove),
            self.assertRaises(Rejected),
        ):
            answer(self.db, self.alice, Inquiry(question="salary"), "model", None)

    def test_untrusted_model_response(self):
        with patch("enterprise.answers.httpx.Client") as client:
            result = client.return_value.__enter__.return_value.post.return_value
            for bad in ['{"citations":[99]}', '{"citations":[true]}', "not-json"]:
                result.json.return_value = {"message": {"content": bad}}
                self.assertEqual(
                    pick("model", "q", "ask", ["quote"]), ([0], "fallback")
                )

    def test_delegated_approval_checks_on_every_decision(self):
        self.post(f"flows/{self.flow('deny')}/1/1", status=403)
        key = self.flow()
        self.post(f"flows/{key}/1/1", self.bob, status=403)
        self.post(f"flows/{key}/1/1")
        self.post("delegations", self.manager, agent=self.alice, hours=1)
        self.post("inbox/1", approve=True, status=403)
        self.post("delegations", self.manager, agent=self.bob, hours=1)
        self.post("delegations", self.manager, agent=self.bob, hours=0)
        self.post("inbox/1", self.bob, approve=True, status=403)
        self.post("delegations", self.manager, agent=self.bob, hours=1)
        self.assertEqual(
            self.post("inbox/1", self.bob, approve=True)["state"], "queued"
        )
        self.post("inbox/1", self.manager, approve=True, status=409)

    def test_delegate_cannot_cross_unit_or_use_expired_grant(self):
        self.db.units = {self.manager: "A", self.alice: "A", self.bob: "B"}
        self.post("delegations", self.manager, agent=self.bob, hours=1, status=403)
        self.db.units[self.bob] = "A"
        self.post("delegations", self.manager, agent=self.bob, hours=1)
        self.post(f"flows/{self.flow()}/1/1")
        with patch("enterprise.policies.time.time", return_value=10**10):
            self.post("inbox/1", self.bob, approve=True, status=403)

    def test_dispatch_rejects_stale_publication(self):
        self.worker.schedule(self.alice, 1, 1, "new", "old", None)
        dispatch = Dispatcher(self.db, "redis://localhost")
        dispatch.client = MagicMock()

        def interrupt(*args):
            with self.db.write() as db:
                db.execute(update(jobs).values(started=0))
            dispatch.sync()
            with self.db.write() as db:
                db.execute(update(jobs).values(due=0))
            with patch("enterprise.jobs.transform", return_value=b"fresh"):
                self.worker.tick(1)
            return b"stale"

        with patch("enterprise.jobs.transform", side_effect=interrupt):
            self.worker.tick(1)
        with self.db.engine.connect() as db:
            self.assertEqual(db.scalar(select(docs.c.version)), 2)
            self.assertEqual(self.db.read_version(db, 1, 2), (b"fresh", None))
            self.assertEqual(db.scalar(select(jobs.c.state)), "completed")
        self.assertFalse(self.worker.tick(1))

    def test_retry_limit_and_revoked_role(self):
        self.worker.schedule(self.alice, 1, 1, "new", "old", None)
        with patch("enterprise.jobs.transform", side_effect=Rejected("busy", 503)):
            for state in ["queued", "queued", "failed"]:
                with self.db.write() as db:
                    db.execute(update(jobs).values(due=0))
                self.worker.tick(1)
                self.assertEqual(self.worker.list(self.alice)[0]["state"], state)
        self.worker.schedule(self.alice, 1, 1, "new", "old", None)
        self.worker.roles = {}
        self.worker.tick(2)
        self.assertEqual(self.worker.list(self.alice)[0]["state"], "failed")

    def test_risk_evidence_and_metrics_access(self):
        with self.db.write() as db:
            for i in range(12):
                record(db, self.alice, "access.denied", 1, 1)
        auth = {"Authorization": "Bearer SOC-04"}
        risk = self.api.get("/api/behavior", headers=auth).json()[0]
        self.assertEqual((risk["score"], len(risk["evidence"])), (100, 10))
        self.assertEqual(self.api.get("/api/health", headers=auth).json()["ok"], True)
        with patch.dict(os.environ, TRACECASE_METRICS_TOKEN="test-only"):
            self.assertEqual(self.api.get("/metrics", headers=auth).status_code, 403)
            data = self.api.get(
                "/metrics", headers={"Authorization": "Bearer test-only"}
            ).text
            self.assertIn("tracecase_jobs", data)
            self.assertNotIn(self.alice, data)

    def test_recovery_quarantines_reviews_and_refuses_nonempty_destination(self):
        self.post("delegations", self.manager, agent=self.bob, hours=1)
        self.post(f"flows/{self.flow()}/1/1")
        key = Ed25519PrivateKey.generate()
        snap = self.tmp / "snapshot"
        archive.export(self.db.engine, None, snap, key)
        target = Ledger("sqlite:///" + str(self.tmp / "copy.db"))
        self.addCleanup(target.engine.dispose)
        archive.recover(snap, target.engine, None, key.public_key())
        from enterprise.policies import delegates

        with target.engine.connect() as db:
            self.assertEqual(db.scalar(select(jobs.c.state)), "cancelled")
            self.assertIsNone(db.scalar(select(delegates.c.id)))
        with self.assertRaises(ValueError):
            archive.recover(snap, target.engine, None, key.public_key())

    def test_directory_withdrawal_survives_restart_and_rejects_reassignment(self):
        path = self.tmp / "accounts.json"
        cfg = dict(
            issuer="https://local.example",
            audience="api",
            jwks="https://local.example/keys",
            accounts={"subject": dict(id=self.alice, role="employee", unit="finance")},
        )
        path.write_text(json.dumps(cfg))
        directory = Directory(path)
        directory.bind(self.db)
        self.db.grant(self.alice, 1, 1, self.bob, True)
        self.db.request(self.bob, 1, 1, "test", "request")
        self.worker.schedule(self.alice, 1, 1, "new", "old", None)
        account = cfg["accounts"].pop("subject")
        path.write_text(json.dumps(cfg))
        directory.stamp = -1
        directory.sync()
        self.assertNotIn(self.alice, directory.roles)
        state = self.db.view(self.bob, "employee")
        self.assertFalse(state["documents"])
        self.assertEqual(state["requests"][0]["status"], "invalidated")
        self.assertEqual(self.worker.list(self.alice)[0]["state"], "cancelled")
        cfg["accounts"]["unknown"] = account
        path.write_text(json.dumps(cfg))
        with self.assertRaises(ValueError):
            Directory(path).bind(self.db)
