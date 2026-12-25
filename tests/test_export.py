"""The old platform can stop accepting changes and hand everything over, or say what it could not."""

import hashlib
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient
from sqlalchemy import delete, insert, select, update

from enterprise import export, seal, vault
from enterprise.ledger import accounts, bindings, files, scans
from enterprise.server import make_app


class Export(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.key = Ed25519PrivateKey.generate()
        self.url = "sqlite:///" + str(self.root / "old.db")
        self.app = make_app(self.url, key=self.key)
        self.engine = self.app.state.ledger.engine
        self.addCleanup(self.engine.dispose)
        self.pw = secrets.token_urlsafe(20)
        self.admin = self.client()
        self.post(self.admin, "auth/setup", dict(username="owner", password=self.pw))
        self.login(self.admin, "owner")
        self.post(self.admin, "admin/departments", dict(code="eng", label="研發部"))
        self.alice, self.bob = (self.add(n, "employee") for n in ("alice", "bob"))
        self.boss = self.add("boss", "manager")

    def client(self):
        c = TestClient(
            self.app, base_url="http://localhost/api/", headers={"X-TraceCase": "1"}
        )
        self.addCleanup(c.close)
        return c

    def post(self, c, path, data, status=200):
        r = c.post(
            path, **({"content": data} if isinstance(data, bytes) else {"json": data})
        )
        self.assertEqual(r.status_code, status, (path, r.text[:180]))
        return r.json()

    def login(self, c, name):
        self.post(c, "auth/login", dict(username=name, password=self.pw))

    def add(self, name, role):
        self.post(
            self.admin,
            "admin/members",
            dict(name=name, label=name, role=role, unit="eng", password=self.pw),
        )
        c = self.client()
        self.login(c, name)
        return c

    def upload(self, c, name, body, extra=""):
        return self.post(c, f"documents?name={name}&grade=L1" + extra, body)["doc"]

    def run_export(self, **more):
        out = self.root / secrets.token_hex(4)
        code = export.run(self.url, out, self.key, **more)
        return code, out

    def lines(self, out, name):
        return [json.loads(x) for x in (out / name).read_text().splitlines()]

    def test_every_version_arrives_and_the_old_database_is_untouched(self):
        plan = self.upload(self.alice, "plan.txt", b"first plan")
        self.upload(self.alice, "plan.txt", b"second plan", f"&doc={plan}&base=1")
        self.post(
            self.alice, f"documents/{plan}/2/grant", dict(recipient="boss", enable=True)
        )
        gone = self.upload(self.alice, "gone.txt", b"old notes")
        self.post(
            self.alice,
            "library",
            dict(ids=[gone], action="trash"),
        )
        secret = self.upload(self.bob, "secret.txt", b"secret notes")
        held = self.upload(self.bob, "held.txt", b"odd notes")
        with self.engine.begin() as db:
            db.execute(
                update(scans)
                .where(scans.c.doc == secret)
                .values(
                    result=dict(
                        db.scalar(select(scans.c.result).where(scans.c.doc == secret)),
                        level="L5",
                    )
                )
            )
            from enterprise.security import holds

            db.execute(
                insert(holds).values(
                    doc=held, version=1, reason="x", actor="soc", at="2026-12-01"
                )
            )
        self.engine.dispose()
        before = hashlib.sha256((self.root / "old.db").read_bytes()).hexdigest()
        code, out = self.run_export()
        self.assertEqual(
            hashlib.sha256((self.root / "old.db").read_bytes()).hexdigest(), before
        )
        self.assertEqual(code, 0)
        found = {d["name"]: d for d in self.lines(out, "documents.jsonl")}
        self.assertEqual(set(found), {"plan.txt", "gone.txt"})
        self.assertEqual([v["number"] for v in found["plan.txt"]["versions"]], [1, 2])
        self.assertEqual(found["plan.txt"]["readers"], ["alice", "boss"])
        self.assertTrue(found["gone.txt"]["trashed"])
        for d in found.values():
            for v in d["versions"]:
                body = (out / "files" / v["sha256"]).read_bytes()
                self.assertEqual(hashlib.sha256(body).hexdigest(), v["sha256"])
                self.assertEqual(len(body), v["size"])
        self.assertEqual(
            {s["name"]: s["why"] for s in self.lines(out, "skipped.jsonl")},
            {"secret.txt": "L5", "held.txt": "held"},
        )
        people = {p["login"]: p for p in self.lines(out, "people.jsonl")}
        self.assertEqual(people["boss"]["role"], "manager")
        self.assertIsNone(people["boss"]["subject"])
        self.assertNotIn(self.pw, (out / "people.jsonl").read_text())
        self.assertNotIn("digest", people["boss"])
        self.assertIn(dict(code="eng", name="研發部"), self.lines(out, "departments.jsonl"))
        kinds = {e["log"] for e in self.lines(out, "events.jsonl")}
        self.assertEqual(kinds, {"documents", "organization"})

    def test_the_package_is_signed_and_names_every_file(self):
        self.upload(self.alice, "plan.txt", b"first plan")
        _, out = self.run_export()
        manifest = seal.verify(
            json.loads((out / "manifest.json").read_text()), self.key.public_key()
        )
        self.assertEqual(manifest["schema"], "tracecase-export/1")
        listed = {p.name for p in out.iterdir() if p.is_file()} - {"manifest.json"}
        self.assertEqual(set(manifest["files"]), listed)
        for name, digest in manifest["files"].items():
            self.assertEqual(
                hashlib.sha256((out / name).read_bytes()).hexdigest(), digest
            )
        self.assertEqual(
            (out / "signing.pub").read_bytes(), self.key.public_key().public_bytes_raw()
        )
        with self.assertRaises(InvalidSignature):
            seal.verify(
                json.loads((out / "manifest.json").read_text()),
                Ed25519PrivateKey.generate().public_key(),
            )

    def test_a_large_file_in_parts_is_put_together(self):
        doc = self.upload(self.alice, "plan.txt", b"first plan")
        body = secrets.token_bytes(vault.PART * 2 + 5)
        with self.engine.begin() as db:
            for part in range(3):
                piece = body[part * vault.PART : (part + 1) * vault.PART]
                db.execute(
                    insert(vault.blocks).values(
                        batch="blocks:ab",
                        part=part,
                        zone="L1",
                        size=len(piece),
                        digest=hashlib.sha256(piece).hexdigest(),
                        body=piece,
                    )
                )
            db.execute(
                update(files)
                .where(files.c.doc == doc)
                .values(
                    size=len(body), digest=hashlib.sha256(body).hexdigest(), body=b""
                )
            )
            db.execute(
                update(scans).where(scans.c.doc == doc).values(object_key="blocks:ab")
            )
        code, out = self.run_export()
        self.assertEqual(code, 0)
        name = self.lines(out, "documents.jsonl")[0]["versions"][0]["sha256"]
        self.assertEqual((out / "files" / name).read_bytes(), body)
        with self.engine.begin() as db:
            db.execute(delete(vault.blocks).where(vault.blocks.c.part == 1))
        code, out = self.run_export()
        self.assertEqual(code, 1)
        self.assertEqual(self.lines(out, "documents.jsonl"), [])
        self.assertEqual(self.lines(out, "skipped.jsonl")[0]["why"], "unreadable")

    def test_company_sign_in_keeps_its_identity(self):
        issuer, sub = "https://idp.example.test", "u-1"
        subject = hashlib.sha256(json.dumps([issuer, sub]).encode()).hexdigest()
        with self.engine.begin() as db:
            db.execute(delete(accounts))
            db.execute(
                insert(bindings).values(
                    account="alice", subject=subject, role="employee", unit="eng"
                )
            )
        with self.assertRaisesRegex(ValueError, "企業目錄"):
            self.run_export()
        listing = self.root / "accounts.json"
        entry = dict(id="alice", role="employee", unit="eng")
        listing.write_text(json.dumps(dict(issuer=issuer, accounts={sub: entry})))
        _, out = self.run_export(directory=listing)
        self.assertEqual(
            self.lines(out, "people.jsonl")[0]["subject"], dict(issuer=issuer, sub=sub)
        )

    def test_an_owner_without_an_account_still_has_a_name(self):
        self.upload(self.alice, "plan.txt", b"first plan")
        with self.engine.begin() as db:
            db.execute(delete(accounts).where(accounts.c.name == "alice"))
        _, out = self.run_export()
        self.assertEqual(self.lines(out, "documents.jsonl")[0]["owner"], "alice")
        people = {p["login"]: p for p in self.lines(out, "people.jsonl")}
        self.assertEqual(
            {k: people["alice"][k] for k in ("active", "unit", "role", "subject")},
            dict(active=False, unit=None, role=None, subject=None),
        )

    def test_read_only_refuses_changes(self):
        self.upload(self.alice, "plan.txt", b"first plan")
        with patch.dict(os.environ, TRACECASE_READ_ONLY="1"):
            r = self.alice.post("documents?name=new.txt&grade=L1", content=b"more")
            self.assertEqual(r.status_code, 503)
            self.assertIn("唯讀", r.json()["detail"])
            self.post(self.alice, "auth/logout", {})
            self.login(self.alice, "alice")
            self.assertEqual(len(self.alice.get("workspace").json()["documents"]), 1)
            self.assertTrue(self.alice.get("config").json()["readOnly"])
        self.upload(self.alice, "new.txt", b"more")

    def test_read_only_starts_no_background_work(self):
        with patch.dict(os.environ, TRACECASE_READ_ONLY="1"):
            app = make_app(self.url, key=self.key)
            self.addCleanup(app.state.ledger.engine.dispose)
            with patch.object(app.state.scheduler, "recover") as recover:
                with TestClient(app, base_url="http://localhost"):
                    pass
            recover.assert_not_called()

    def test_command_line(self):
        self.upload(self.alice, "plan.txt", b"first plan")
        (self.root / "k").write_bytes(self.key.private_bytes_raw())
        out = self.root / "package"
        run = lambda: subprocess.run(  # noqa: E731
            [sys.executable, "-m", "enterprise.export", out, "--key", self.root / "k"],
            env={**os.environ, "TRACECASE_DATABASE_URL": self.url},
            capture_output=True,
            text=True,
        )
        done = run()
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("唯讀", done.stderr)
        # The new platform is given this digest by hand, so nobody can swap the package on the way.
        self.assertIn(
            hashlib.sha256((out / "manifest.json").read_bytes()).hexdigest(), done.stdout
        )
        again = run()
        self.assertNotEqual(again.returncode, 0)
        self.assertIn("已存在", again.stderr)


if __name__ == "__main__":
    unittest.main()
