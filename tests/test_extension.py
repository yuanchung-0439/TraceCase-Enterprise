import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient
from sqlalchemy import select

from benchmarks.provider import Issuer
from enterprise.backup import backup, restore
from enterprise.ledger import Rejected, grants, jobs, requests
from enterprise.retrieval import index
from enterprise.server import make_app


class Extensions(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.path = self.root / "db"
        self.key = Ed25519PrivateKey.generate()
        self.app = make_app(
            "sqlite:///" + str(self.path), demo=True, key=self.key, embedding="test"
        )
        self.db = self.app.state.ledger
        self.addCleanup(self.db.engine.dispose)
        self.client = TestClient(self.app, base_url="http://localhost")
        self.owner = {"Authorization": "Bearer FIN-17"}
        self.peer = {"Authorization": "Bearer FIN-18"}
        self.db.publish("FIN-17", "data.txt", "庫存盤點\n日期待填".encode())
        self.url = "/api/documents/1/1/index"
        self.scheduler = self.app.state.scheduler

    def test_index_permissions_and_invalidation(self):
        self.db.grant("FIN-17", 1, 1, "FIN-18", True)
        for user, status in [(self.peer, 403), (self.owner, 200)]:
            self.assertEqual(
                self.client.post(
                    self.url, headers=user, json={"action": "keyword"}
                ).status_code,
                status,
            )

        def hits(actor):
            return self.client.post(
                "/api/search",
                headers=actor,
                json=dict(scope="keyword", question="庫存盤點"),
            ).json()["hits"]

        self.assertEqual(hits(self.peer), [])
        self.assertEqual(hits(self.owner)[0]["part"], 1)
        self.assertNotIn("日期待填", str(hits(self.owner)))
        self.db.publish("FIN-17", "data.txt", b"changed", 1, 1)
        self.assertFalse(hits(self.owner))
        with self.db.engine.connect() as db:
            self.assertIsNone(db.scalar(select(index.c.doc)))

    def test_semantic_fails_closed_and_delete(self):
        with patch("enterprise.retrieval.embed", return_value=[b"\x00\x00\x80\x3f"]):
            self.client.post(
                self.url, headers=self.owner, json=dict(action="semantic")
            ).raise_for_status()
            result = self.client.post(
                "/api/search",
                headers=self.owner,
                json=dict(scope="semantic", question="盤存"),
            ).json()
            self.assertEqual(result["hits"][0]["score"], 1)
        with patch("enterprise.retrieval.embed", side_effect=Rejected("offline", 503)):
            self.assertEqual(
                self.client.post(
                    self.url, headers=self.owner, json=dict(action="semantic")
                ).status_code,
                503,
            )
        self.assertEqual(
            self.db.view("FIN-17", "employee")["documents"][0]["index"], "test"
        )
        self.client.post(
            self.url, headers=self.owner, json=dict(action="remove")
        ).raise_for_status()
        self.assertNotIn("index", self.db.view("FIN-17", "employee")["documents"][0])

    def test_series_commits_only_over_expected_version(self):
        now = int(time.time())
        self.scheduler.schedule(
            "FIN-17", 1, 1, "日期待填", "更新日 {{date}}", now, "weekly", 3
        )
        with patch(
            "enterprise.jobs.transform",
            side_effect=lambda text, find, replacement: text.replace(
                find, replacement
            ).encode(),
        ) as edit:
            self.assertTrue(self.scheduler.tick())
            self.assertFalse(self.scheduler.tick())
            pending = self.scheduler.list("FIN-17")[0]
            self.assertEqual(
                (pending["due"], pending["remaining"], pending["version"]),
                (now + 604800, 2, 2),
            )
            self.db.publish("FIN-17", "data.txt", b"new", 1, 2)
            with patch("enterprise.jobs.time.time", return_value=now + 604801):
                self.scheduler.tick()
            self.assertEqual(edit.call_count, 1)
        self.assertEqual(self.scheduler.list("FIN-17")[0]["state"], "failed")

    def test_three_daily_runs_roll_dates_and_stop(self):
        now = int(time.time())
        self.scheduler.schedule(
            "FIN-17", 1, 1, "日期待填", "更新日 {{date}}", now, "daily", 3
        )
        with patch(
            "enterprise.jobs.transform",
            side_effect=lambda text, find, replacement: text.replace(
                find, replacement
            ).encode(),
        ) as edit:
            for i in range(3):
                with patch("enterprise.jobs.time.time", return_value=now + i * 86400):
                    self.assertTrue(self.scheduler.tick())
                    self.assertFalse(self.scheduler.tick())
                self.assertEqual(edit.call_count, i + 1)
            self.assertEqual(
                edit.call_args_list[1].args[1], edit.call_args_list[0].args[2]
            )
            self.assertEqual(
                edit.call_args_list[2].args[1], edit.call_args_list[1].args[2]
            )
        self.assertEqual(
            [r["state"] for r in self.scheduler.list("FIN-17")], ["completed"] * 3
        )
        self.assertEqual(
            self.db.view("FIN-17", "employee")["documents"][0]["version"], 4
        )

    def test_recurring_template_rechecks_approval_each_version(self):
        flow = dict(
            name="日期更新",
            level="L2",
            match="review",
            otherwise="run",
            steps=[dict(op="replace", find="日期待填", value="更新日 {{date}}")],
        )
        key = self.client.post("/api/flows", headers=self.owner, json=flow).json()["id"]
        run = self.client.post(
            f"/api/flows/{key}/1/1",
            headers=self.owner,
            json=dict(repeat="weekly", runs=2),
        ).json()
        self.assertEqual(run["state"], "review")
        manager = {"Authorization": "Bearer MGR-02"}
        self.assertEqual(
            self.client.post(
                f"/api/inbox/{run['id']}", headers=manager, json={"approve": True}
            ).status_code,
            200,
        )
        with patch(
            "enterprise.jobs.transform",
            side_effect=lambda text, find, value: text.replace(find, value).encode(),
        ):
            self.assertTrue(self.scheduler.tick())
        pending = self.scheduler.list("FIN-17")[0]
        self.assertEqual(
            (pending["state"], pending["version"], pending["remaining"]),
            ("review", 2, 1),
        )

    def test_multiple_passages_and_owner_isolation(self):
        self.db.publish("FIN-17", "report.txt", ("a " * 800 + "倉儲成本").encode())
        result = self.client.post(
            "/api/documents/2/1/index", headers=self.owner, json={"action": "keyword"}
        )
        self.assertEqual(result.json()["parts"], 2)
        result = self.client.post(
            "/api/search",
            headers=self.owner,
            json=dict(scope="keyword", question="倉儲成本"),
        )
        self.assertEqual(result.json()["hits"][0]["part"], 2)

    def test_cancellation_and_bad_template(self):
        with self.assertRaises(Rejected):
            self.scheduler.schedule("FIN-17", 1, 1, "日期待填", "new", None, "daily", 2)
        entry = self.scheduler.schedule(
            "FIN-17", 1, 1, "日期待填", "{{date}}", None, "daily", 2
        )
        self.scheduler.cancel("FIN-17", entry["id"])
        self.assertFalse(self.scheduler.tick())

    def test_sso_scope_replay_logout_and_wrong_nonce(self):
        provider = Issuer(self.root)
        app = make_app("sqlite:///" + str(self.path), directory=provider.directory)
        self.addCleanup(app.state.ledger.engine.dispose)
        client = TestClient(app, base_url="http://localhost", follow_redirects=False)

        def callback(params):
            return client.get("/api/sso/callback", params=params)

        with patch("httpx.HTTPTransport.handle_request", side_effect=provider.respond):
            params = provider.start(client)
            self.assertEqual(callback(dict(params, state="bad")).status_code, 401)
            self.assertEqual(callback(params).status_code, 401)
            for claims in (
                {"nonce": "bad"},
                {"aud": "other"},
                {"sub": "unknown"},
                {"azp": "other"},
                {"exp": 1},
            ):
                provider.override = claims
                self.assertEqual(callback(provider.start(client)).status_code, 401)
            provider.override = {}
            params = provider.start(client)
            response = callback(params)
            self.assertEqual(response.status_code, 303)
            self.assertIn("HttpOnly", response.headers["set-cookie"])
            self.assertEqual(callback(params).status_code, 401)
            self.assertEqual(client.get("/api/workspace").json()["user"], "FIN-17")
            self.assertEqual(client.post("/api/sso/logout", json={}).status_code, 403)
            client.post(
                "/api/sso/logout", headers={"X-TraceCase": "1"}, json={}
            ).raise_for_status()
            self.assertEqual(client.get("/api/workspace").status_code, 401)

    def test_restore_verification_and_quarantine(self):
        self.db.grant("FIN-17", 1, 1, "FIN-18", True)
        rid = self.db.request("FIN-17", 1, 1, "month", "nonce-555")["id"]
        self.db.decide("MGR-02", rid, True)
        self.scheduler.schedule("FIN-17", 1, 1, "日期待填", "updated", None)
        source = self.root / "copy"
        destination = self.root / "recovered"
        backup(self.path, source, self.key)
        with self.assertRaises(InvalidSignature):
            restore(source, destination, Ed25519PrivateKey.generate().public_key())
        restore(source, destination, self.key.public_key())
        with self.assertRaises(FileExistsError):
            restore(source, destination, self.key.public_key())
        app = make_app("sqlite:///" + str(destination), demo=True, key=self.key)
        self.addCleanup(app.state.ledger.engine.dispose)
        with app.state.ledger.engine.connect() as db:
            self.assertEqual(db.scalar(select(requests.c.status)), "invalidated")
            self.assertEqual(db.scalar(select(jobs.c.state)), "cancelled")
            self.assertIsNone(db.scalar(select(grants.c.doc)))
        with (source / "snapshot.db").open("ab") as f:
            f.write(b"bad")
        with self.assertRaises(ValueError):
            restore(source, self.root / "rejected", self.key.public_key())
        self.assertFalse((self.root / "rejected").exists())
