import secrets
import tempfile
import unittest
import time
from unittest.mock import patch
from fastapi.testclient import TestClient
from sqlalchemy import select
from enterprise.ledger import accounts, jobs, Rejected
from enterprise.passwords import COOKIE, manage
from enterprise.server import make_app
from enterprise.jobs import simulate, pipeline


class PasswordFlows(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.app = make_app("sqlite:///" + temp.name + "/db")
        self.ledger = self.app.state.ledger
        self.addCleanup(self.ledger.engine.dispose)
        self.pw = secrets.token_urlsafe(24)
        self.credentials = dict(username="alice", password=self.pw)
        manage(self.ledger, "alice", role="employee", unit="finance", password=self.pw)
        self.c = TestClient(
            self.app, base_url="http://localhost/api/", headers={"X-TraceCase": "1"}
        )

    def login(self):
        response = self.c.post("auth/login", json=self.credentials)
        self.assertEqual(response.status_code, 200, response.text)
        self.assertIn("HttpOnly", response.headers["set-cookie"])
        self.assertNotIn(self.pw, response.text)
        return self.c.cookies[COOKIE]

    def test_provision_department_without_replacing_existing_password(self):
        from enterprise.desktop import new_member

        with (
            patch(
                "builtins.input",
                side_effect=["HR-12", "hr", "2", "alice", "finance", "1"],
            ),
            patch("enterprise.desktop.prompt", return_value=secrets.token_urlsafe(24)),
            patch("builtins.print"),
        ):
            new_member(self.ledger)
            with self.assertRaises(ValueError):
                new_member(self.ledger)
        self.login()
        with self.ledger.engine.connect() as db:
            row = db.execute(select(accounts).where(accounts.c.name == "HR-12")).one()
            self.assertEqual((row.role, row.unit), ("manager", "hr"))

    def test_login_lifecycle(self):
        self.assertTrue(self.c.get("config").json()["password"])
        old = self.login()
        self.assertEqual(self.c.get("workspace").json()["role"], "employee")
        self.assertEqual(self.c.get("security/policies").status_code, 403)
        self.assertEqual(
            self.c.post(
                "search", headers={"X-TraceCase": "0"}, json={"question": "test"}
            ).status_code,
            403,
        )
        self.assertTrue(self.c.post("auth/logout").is_success)
        self.c.headers["Cookie"] = COOKIE + "=" + old
        self.assertEqual(self.c.get("workspace").status_code, 401)
        del self.c.headers["Cookie"]
        old = self.login()
        self.login()
        self.assertTrue(
            self.c.post(
                "auth/password", json=dict(current=self.pw, password=self.pw + "1")
            ).is_success
        )
        self.c.headers["Cookie"] = COOKIE + "=" + old
        self.assertEqual(self.c.get("workspace").status_code, 401)
        del self.c.headers["Cookie"]
        self.assertEqual(
            self.c.post("auth/login", json=self.credentials).status_code, 401
        )
        self.credentials["password"] += "1"
        self.login()
        manage(self.ledger, "alice", disable=True)
        self.assertEqual(self.c.get("workspace").status_code, 401)
        with self.ledger.engine.connect() as db:
            self.assertNotIn(self.pw, str(db.execute(select(accounts)).all()))

    def test_legacy_archive_restores_without_passwords(self):
        from enterprise import archive, backup
        from enterprise.ledger import Ledger
        from pathlib import Path
        from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            key = Ed25519PrivateKey.generate()
            old = Ledger("sqlite:///" + str(root / "old.db"))
            old.publish("FIN-17", "manual.txt", b"shared manual")
            accounts.drop(old.engine)
            old.engine.dispose()
            backup.backup(root / "old.db", root / "snapshot", key)
            new = Ledger("sqlite:///" + str(root / "new.db"))
            self.addCleanup(new.engine.dispose)
            archive.recover(root / "snapshot", new.engine, None, key.public_key())
            with new.engine.connect() as db:
                self.assertIsNone(db.scalar(select(accounts.c.name)))
                self.assertEqual(new.read_version(db, 1, 1)[0], b"shared manual")

    def test_disabling_account_cancels_work(self):
        self.login()
        self.ledger.publish("alice", "worker.txt", b"draft")
        payload = dict(find="draft", replacement="final", due=int(time.time()) + 60)
        self.assertEqual(
            self.c.post("documents/1/1/edits", json=payload).status_code, 202
        )
        manage(self.ledger, "alice", disable=True)
        with self.ledger.engine.connect() as db:
            self.assertEqual(db.scalar(select(jobs.c.state)), "cancelled")
        with self.assertRaises(ValueError):
            manage(self.ledger, "alice", password=self.pw, role="manager")
        self.assertEqual(self.c.get("workspace").status_code, 401)

    def test_invalid_session_and_throttle(self):
        token = self.login()
        self.c.headers["Cookie"] = COOKIE + "=" + token[:-6] + "abcdef"
        self.assertEqual(self.c.get("workspace").status_code, 401)
        del self.c.headers["Cookie"]
        with patch("enterprise.passwords.time.time", return_value=time.time() + 2000):
            self.assertEqual(self.c.get("workspace").status_code, 401)
        for _ in range(5):
            self.assertEqual(
                self.c.post(
                    "auth/login", json=dict(username="alice", password="wrong")
                ).status_code,
                401,
            )
        self.assertEqual(
            self.c.post("auth/login", json=self.credentials).status_code, 429
        )

    def test_steps_and_publication(self):
        self.login()
        self.ledger.publish("alice", "report.txt", b"   draft report   ")
        steps = [
            dict(op="trim"),
            dict(op="replace", find="draft", value="final"),
            dict(op="uppercase"),
            dict(op="append", value="finance"),
        ]
        flow = dict(
            name="publish", level="L4", match="review", otherwise="run", steps=steps
        )
        for invalid in [
            [],
            steps * 3,
            [dict(op="code")],
            [dict(op="trim", url="local")],
        ]:
            self.assertEqual(
                self.c.post("flows", json=dict(flow, steps=invalid)).status_code, 422
            )
        key = self.c.post("flows", json=flow).json()["id"]
        path = f"flows/{key}/1/1"
        plan = self.c.post(path + "/preview").json()
        self.assertEqual(len(plan["changes"]), 4)
        self.assertNotIn("draft", str(plan))
        job = self.c.post(path, json={"due": int(time.time()) + 60}).json()
        self.assertFalse(self.app.state.scheduler.tick())
        self.assertTrue(self.c.post(f"edits/{job['id']}/cancel").is_success)
        self.assertEqual(self.c.post(path).json()["state"], "queued")
        self.assertTrue(self.app.state.scheduler.tick())
        with self.ledger.engine.connect() as db:
            self.assertEqual(
                self.ledger.read_version(db, 1, 2)[0], b"FINAL REPORT\nfinance"
            )
            self.assertEqual(
                db.scalar(select(jobs.c.params).where(jobs.c.state == "completed")), {}
            )
        self.assertEqual(self.c.post(path + "/preview").status_code, 409)

    def test_order_overflow_and_output_check(self):
        with self.assertRaises(Rejected):
            simulate("a" * 2000, [dict(op="replace", find="a", value="x" * 200)])
        with self.assertRaises(Rejected):
            simulate(
                "draft",
                [dict(op="uppercase"), dict(op="replace", find="draft", value="done")],
            )
        with patch("enterprise.jobs.subprocess.run") as run:
            run.return_value.stdout = '"unexpected"'
            with self.assertRaises(Rejected):
                pipeline("ABC", [dict(op="lowercase")])
