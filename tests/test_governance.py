import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch, MagicMock
from concurrent.futures import ThreadPoolExecutor
from fastapi.testclient import TestClient
from sqlalchemy import select
from enterprise import analytics, governance
from engine import dlp, fileguard
from enterprise.ledger import Rejected, requests, index
from enterprise.sso import BrowserLogin
from enterprise.server import make_app


class Governance(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.app = make_app("sqlite:///" + folder.name + "/db", demo=True)
        self.db = self.app.state.ledger
        self.addCleanup(self.db.engine.dispose)
        self.client = TestClient(self.app, base_url="http://localhost")
        self.addCleanup(self.client.close)

    def api(self, path, payload=None, actor="SOC-04", status=200):
        r = self.client.request(
            "GET" if payload is None else "POST",
            "/api/" + path,
            json=payload,
            headers={"Authorization": "Bearer " + actor},
        )
        self.assertEqual(r.status_code, status, r.text)
        return r.json()

    def test_production(self):
        import json

        oidc = json.loads(next(Path("examples").glob("oidc*.json")).read_text())["oidc"]
        with patch.dict(
            os.environ,
            TRACECASE_MODE="production",
            TRACECASE_ORIGIN="https://docs.example.org",
        ):
            with self.assertRaises(ValueError):
                make_app("sqlite://", demo=True)
            with self.assertRaises(ValueError):
                BrowserLogin(oidc)
            oidc["redirect_uri"] = "https://docs.example.org/api/sso/callback"
            browser = BrowserLogin(oidc)
            request = MagicMock(headers={"host": "docs.example.org"})
            self.assertIn("Secure", browser.start(request).headers["set-cookie"])

    def test_independent_review_rescan_and_graph(self):
        self.db.publish("FIN-17", "notes.txt", "內部計畫 天際線".encode())
        self.api("documents/1/1/index", {"action": "keyword"}, "FIN-17")
        self.db.request("FIN-17", 1, 1, "monthly", "synthetic")
        self.db.decide("MGR-02", 1, True)
        path = "security/policies"
        spec = {"terms": ["天際線"], "public_prefix": "公開-"}
        self.api(path, actor="FIN-17", status=403)
        self.api(path, {"base": 0, "spec": spec})
        self.api(path, {"base": 0, "spec": spec}, status=409)
        self.assertEqual(self.api(path)["revision"], 0)
        self.api(path + "/1/decision", {"approve": True}, status=403)
        self.api(path + "/1/decision", {"approve": True}, "AUD-01")
        self.api(path + "/1/decision", {"approve": True}, "AUD-01", 409)
        self.api(path, {"base": 0, "spec": {}}, status=409)
        with self.db.engine.connect() as db:
            self.assertEqual(db.scalar(select(requests.c.status)), "invalidated")
            self.assertIsNone(db.scalar(select(index.c.doc)))
        self.api("search", {"question": "天際線"}, "FIN-17", 403)
        r = self.api("security/rescan/1/1", {})
        self.assertEqual((r["level"], r["held"]), ("L5", True))
        self.api("security/graph/1/1", actor="AUD-01", status=403)
        g = self.api("security/graph/1/1")
        self.assertTrue(
            {"version", "actor", "ticket", "event", "alert", "hold"}
            <= {n["kind"] for n in g["nodes"]}
        )
        self.assertNotIn("天際線", str(g))
        self.assertNotIn("天際線", str(self.api("security")))
        self.db.publish("FIN-17", "公開-公告.txt", b"calendar")
        self.assertEqual(self.api("security/rescan/2/1", {})["level"], "L1")
        self.api(path, {"base": 1, "spec": {}})
        self.api(path + "/2/decision", {"approve": True}, "AUD-01")
        self.assertEqual(self.api(path)["spec"]["terms"], [])

    def test_one_time_unit_exception(self):
        self.db.units = {"FIN-17": "finance", "MGR-02": "finance"}
        self.api(
            "security/policies", dict(base=0, spec={"restricted_units": ["finance"]})
        )
        self.api("security/policies/1/decision", {"approve": True}, "AUD-01")
        self.db.publish("FIN-17", "unit.txt", b"sample")
        self.db.request("FIN-17", 1, 1, "monthly", "finance-1")
        self.db.decide("MGR-02", 1, True)
        with self.assertRaises(Rejected):
            self.db.reserve("FIN-17", 1)
        self.assertEqual(len(self.api("security/policies")["exceptions"]), 1)
        self.api("security/exceptions/1/decision", {"approve": True}, "SOC-04", 403)
        self.api("security/exceptions/1/decision", {"approve": True}, "AUD-01")
        self.assertEqual(self.db.reserve("FIN-17", 1)[1], b"sample")
        with self.assertRaises(Rejected):
            self.db.reserve("FIN-17", 1)

    def test_cross_unit_and_disagreement(self):
        from guard.fusion import decision

        self.assertEqual(decision({"zh": 0.95, "deberta": 0.1}, 0.9), (False, True))
        self.assertEqual(decision({"zh": 0.95, "deberta": 0.5}, 0.9), (True, False))
        self.db.units = {"FIN-17": "finance", "FIN-18": "sales"}
        self.db.publish("FIN-17", "unit.txt", b"example")
        self.api("documents/1/1/preview", {}, "FIN-18", 403)
        self.assertEqual(self.api("behavior")[0]["cross_unit"], 1)

    def test_race(self):
        proposal = governance.Proposal(base=0, spec={})

        def submit(i):
            try:
                return governance.propose(self.db, str(i), proposal)["state"]
            except Rejected:
                return "conflict"

        with ThreadPoolExecutor(4) as pool:
            self.assertEqual(list(pool.map(submit, range(4))).count("pending"), 1)

    def test_trial_no_raw_values(self):
        for sample, kind in [
            ("信用卡 4111 1111 1111 1111", "信用卡"),
            ("健保卡號 123456789012", "健保卡號"),
            ("病歷號 MR12345678", "病歷號"),
            ("統編 04595257", "統一編號"),
            ("地址：新北市板橋區中山路1號", "台灣地址"),
        ]:
            r = self.api("security/trial", dict(sample=sample, spec={}))
            self.assertIn(kind, r["fields"])
            self.assertEqual(r["action"], "sanitize")
            self.assertNotIn(sample, str(r))
        self.assertFalse(dlp.valid("信用卡", "4111111111111112"))
        self.assertTrue(dlp.sensitive("密鑰: aB9gHcDsQiU28Vxp4Fm7Tt"))
        self.assertTrue(dlp.sensitive("postgresql://demo:placeholder@localhost/db"))

    def test_classifier_decision_and_unavailable(self):
        with patch.dict(os.environ, TRACECASE_GUARD_SOCKET="/nonexistent/tc-test"):
            self.api("search", {"question": "report"}, "FIN-17", 503)
            with patch(
                "engine.dlp.service",
                return_value=dict(
                    spans=[], scores={"zh": 0.78}, block=False, reviewed=True
                ),
            ) as svc:
                self.api(
                    "security/trial",
                    dict(sample="sample@example.org", spec={"threshold": 0.80}),
                )
                self.assertNotIn("@", svc.call_args.args[1]["masked"])
                self.assertEqual(
                    self.api(
                        "security/trial",
                        dict(sample="example", spec={"threshold": 0.70}),
                    )["action"],
                    "block",
                )
            with patch("engine.dlp.service", return_value={"block": False}):
                self.api("search", {"question": "report"}, "FIN-17", 503)

    def test_type_mismatch_clamd_and_fail_closed(self):
        with self.assertRaises(Rejected):
            self.db.publish("FIN-17", "report.txt", b"%PDF-1.7\nexample")
        with patch.dict(os.environ, TRACECASE_CLAMD_SOCKET="/nonexistent/clamd"):
            with self.assertRaises(Rejected) as exc:
                self.db.publish("FIN-17", "report.txt", b"text")
            self.assertEqual(exc.exception.status, 503)
            with patch("engine.fileguard.socket.socket") as mock:
                sock = mock.return_value.__enter__.return_value
                sock.recv.side_effect = [
                    b"stream:",
                    b" OK\0",
                    b"stream: fixture FOUND\0",
                    b"stream: ERROR\0",
                ]
                self.assertEqual(fileguard.antivirus(b"test"), "clean")
                with self.assertRaises(Rejected):
                    self.db.publish("FIN-17", "test.txt", b"text")
                with self.assertRaises(OSError):
                    fileguard.antivirus(b"text")

    def test_anomaly_and_cold_start(self):
        self.assertEqual(analytics.score([], [1, 0, 2, 0, 1])["mode"], "baseline")
        history = [(i % 5 + 1, i % 2, 100 + i, 0, 1) for i in range(48)]
        signals = analytics.score(history, (70, 33, 90123456, 42, 65))
        self.assertEqual(signals["mode"], "ml")
        self.assertGreater(signals["error"], signals["limit"])
