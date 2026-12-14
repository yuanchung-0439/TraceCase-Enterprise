import json
import tempfile
import time
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
from sqlalchemy import select, update

from enterprise.ledger import jobs
from enterprise.server import make_app


def auth(name):
    return {"Authorization": "Bearer " + name}


class Catalog(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        app = make_app("sqlite:///" + tmp.name + "/test.db", demo=True, model="model")
        self.scheduler = app.state.scheduler
        self.db = app.state.ledger
        self.addCleanup(self.db.engine.dispose)
        self.client = TestClient(app, base_url="http://localhost")
        self.db.publish("FIN-17", "secret.csv", b"salary,department\n5000,Finance")
        self.path = "/api/documents/1/1/"
        self.owner = auth("FIN-17")
        self.peer = auth("FIN-18")
        self.edit = dict(find="Finance", replacement="Accounts")

    def test_permissions_rechecked_after_model_and_audit_redacted(self):
        response = self.client.post(
            self.path + "tags", headers=self.owner, json={"labels": "專案銀河"}
        )
        self.assertEqual(response.status_code, 200)
        hit = self.client.post(
            "/api/search",
            headers=self.owner,
            json={"question": "銀河", "use_model": False},
        ).json()
        self.assertEqual(hit["hits"][0]["name"], "secret.csv")
        self.db.grant("FIN-17", 1, 1, "FIN-18", True)
        with patch("httpx.Client.post") as post:

            def answer(*args, **kwargs):
                self.db.grant("FIN-17", 1, 1, "FIN-18", False)
                data = dict(group="payroll", term="", ext="csv", level="")
                return {"message": {"content": json.dumps(data)}}

            post.return_value.json.side_effect = answer
            from enterprise.catalog import search

            self.assertFalse(search(self.db, "FIN-18", "薪資檔案", "model")["hits"])
            self.assertNotIn("secret.csv", str(post.call_args))
        self.assertEqual(
            self.client.post(
                self.path + "edits", headers=self.peer, json=self.edit
            ).status_code,
            403,
        )
        self.assertEqual(
            self.client.get("/api/audit", headers=self.owner).status_code, 403
        )
        logs = self.client.get("/api/audit?denied=true", headers=auth("SOC-04")).json()
        self.assertTrue(
            any(r["status"] == 403 and r["actor"] == "FIN-18" for r in logs)
        )
        self.assertNotIn("Finance", str(logs))
        self.assertNotIn("銀河", str(logs))

    def test_cancel_and_startup_reconciliation(self):
        key = self.client.post(
            self.path + "edits",
            headers=self.owner,
            json=dict(**self.edit, due=int(time.time()) + 600),
        ).json()["id"]
        self.assertFalse(self.scheduler.tick())
        self.assertFalse(self.scheduler.list("FIN-18"))
        self.assertEqual(
            self.client.post(
                self.path + "edits", headers=self.owner, json=self.edit
            ).status_code,
            409,
        )
        self.assertEqual(
            self.client.post(f"/api/edits/{key}/cancel", headers=self.peer).status_code,
            409,
        )
        self.scheduler.cancel("FIN-17", key)
        self.assertEqual(self.scheduler.list("FIN-17")[0]["state"], "cancelled")
        self.client.post(self.path + "edits", headers=self.owner, json=self.edit)
        with self.db.write() as db:
            db.execute(
                update(jobs).where(jobs.c.state == "queued").values(state="running")
            )
        self.scheduler.recover()
        self.assertEqual(self.scheduler.list("FIN-17")[0]["state"], "failed")

    def test_job_revalidates_version_and_inspection(self):
        def concurrent_edit(*a, **kw):
            self.db.publish("FIN-17", "secret.csv", b"v2", 1, 1)
            return b"edited"

        self.client.post(self.path + "edits", headers=self.owner, json=self.edit)
        with patch("enterprise.jobs.transform", side_effect=concurrent_edit):
            self.assertTrue(self.scheduler.tick())
        self.assertEqual(self.scheduler.list("FIN-17")[0]["state"], "failed")
        self.scheduler.schedule("FIN-17", 1, 2, "v2", "hello", None)
        with patch(
            "enterprise.jobs.transform", return_value=b"-----BEGIN PRIVATE KEY-----"
        ):
            self.scheduler.tick()
        self.assertEqual(self.scheduler.list("FIN-17")[0]["state"], "failed")
        self.assertEqual(
            self.db.view("FIN-17", "employee")["documents"][0]["version"], 2
        )

    def test_job_publishes_once_and_drops_parameters(self):
        self.db.grant("FIN-17", 1, 1, "FIN-18", True)
        self.client.post(self.path + "edits", headers=self.owner, json=self.edit)
        with patch("enterprise.jobs.transform", return_value=b"updated"):
            self.assertTrue(self.scheduler.tick())
            self.assertFalse(self.scheduler.tick())
        result = self.scheduler.list("FIN-17")[0]
        self.assertEqual(result["state"], "completed")
        self.assertNotIn("params", result)
        with self.db.engine.connect() as db:
            self.assertEqual(db.scalar(select(jobs.c.params)), {})
        self.assertFalse(self.db.view("FIN-18", "employee")["documents"])
