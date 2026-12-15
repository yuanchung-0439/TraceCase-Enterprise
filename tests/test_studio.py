import os
import tempfile
import unittest
import time
from fastapi.testclient import TestClient
from enterprise.server import make_app
from enterprise.workflow_graph import linear


class StudioTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.app = make_app("sqlite:///" + temp.name + "/db", demo=True)
        self.ledger = self.app.state.ledger
        self.addCleanup(self.ledger.engine.dispose)
        self.tick = self.app.state.scheduler.tick
        self.c = TestClient(self.app, base_url="http://localhost/api/studio/")
        self.login("FIN-17")
        self.doc = self.ledger.publish("FIN-17", "report.txt", b"test")["doc"]
        self.target = dict(doc=self.doc, version=1)

    def login(self, name):
        self.c.headers.update({"Authorization": "Bearer " + name})

    def post(self, route, body, status=200):
        r = self.c.post(route, json=body)
        self.assertEqual(r.status_code, status, r.text)
        return r.json()

    def graph(self, *steps):
        return linear("新流程", steps).model_dump()

    def save(self, graph, share=False):
        return "versions/" + str(
            self.post("versions", dict(graph=graph, share=share))["id"]
        )

    def run_job(self, path):
        return self.post(path + "/start", dict(targets=[self.target]))["jobs"][0]

    def runs(self):
        r = self.c.get("runs")
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()

    def vote(self, user, key, status=200):
        self.login(user)
        waiting = self.runs()[0]["waiting"]
        data = dict(
            action="approve", node=waiting["node"], fingerprint=waiting["fingerprint"]
        )
        self.post(f"runs/{key}/action", data, status)
        return data

    def test_joint(self):
        route = self.save(self.graph("manual", "joint", "stats", "report"))
        job = self.run_job(route)
        self.tick()
        self.assertEqual(self.runs()[0]["state"], "review", self.runs())
        self.vote("FIN-17", job, 403)
        self.login("FIN-18")
        self.assertFalse(self.runs())
        data = self.vote("MGR-02", job)
        self.tick()
        self.assertFalse(self.runs())
        self.post(f"runs/{job}/action", data, 403)
        self.vote("SOC-04", job)
        self.tick()
        self.login("FIN-17")
        run = self.runs()[0]
        self.assertEqual(run["state"], "completed", run)
        self.assertEqual(len(run["votes"]), 2)
        self.assertIn("signature", self.c.get(f"runs/{job}/report").json())

    def test_publish(self):
        route = self.save(self.graph("manual", "uppercase", "publish"))
        r = self.post(route + "/preview", self.target)
        self.assertEqual(r["terminal"], "publish")
        self.run_job(route)
        self.tick()
        run = self.runs()[0]
        self.assertEqual(run["state"], "completed", run)
        with self.ledger.engine.connect() as db:
            self.assertEqual(self.ledger.read_version(db, self.doc, 2)[0], b"TEST")

    def test_parallel(self):
        graph = self.graph(
            "manual", "parallel", "stats", "hash", "merge", "risk", "report", "stop"
        )
        graph["edges"] = [
            dict(source=f"n{i}", target=f"n{j}", port=p)
            for i, j, p in [
                (0, 1, "next"),
                (1, 2, "next"),
                (1, 3, "next"),
                (2, 4, "next"),
                (3, 4, "next"),
                (4, 5, "next"),
                (5, 6, "yes"),
                (5, 7, "no"),
            ]
        ]
        self.assertIn(["n2", "n3"], self.post("check", graph)["waves"])
        r = self.post(self.save(graph) + "/preview", self.target)
        self.assertEqual(r["terminal"], "stop")
        self.assertIn("skipped", [s["status"] for s in r["timeline"]])
        graph["edges"].append(dict(source="n7", target="n0"))
        self.post("check", graph, 422)

    def test_binding(self):
        path = self.save(self.graph("upload", "dlp", "report"), True)
        self.login("FIN-18")
        self.post(path + "/start", dict(targets=[self.target]), 403)
        self.login("MGR-02")
        self.post(path + "/decision", dict(approve=True))
        self.login("FIN-18")
        self.post(path + "/binding", dict(approve=True))
        self.post(path + "/start", dict(targets=[self.target]), 403)
        self.ledger.publish("FIN-18", "new.txt", b"abc")
        self.tick()
        self.assertEqual(self.runs()[0]["state"], "completed", self.runs())
        self.post(path + "/binding", dict(approve=False))

    def test_pause(self):
        path = self.save(self.graph("manual", "stats", "report"))
        job = self.post(
            path + "/start", dict(targets=[self.target], due=int(time.time()) + 600)
        )["jobs"][0]
        for action, state in [
            ("pause", "review"),
            ("resume", "queued"),
            ("cancel", "cancelled"),
        ]:
            self.assertEqual(
                self.post(f"runs/{job}/action", dict(action=action))["state"], state
            )
        self.assertFalse(self.tick())

    def test_analyst_gate_and_delivery(self):
        from unittest.mock import patch
        import httpx
        from enterprise.workflow_delivery import send_one
        from enterprise.ledger import deliveries
        from sqlalchemy import update

        graph = self.graph("manual", "webhook")
        graph["nodes"][-1]["arg"] = "OPS"
        self.post("check", graph, 403)
        graph = self.graph("manual", "analyst", "webhook")
        graph["nodes"][-1]["arg"] = "OPS"
        route = self.save(graph)
        with patch.dict(
            "os.environ", {"TRACECASE_CONNECTOR_OPS": "https://notify.invalid/event"}
        ):
            job = self.run_job(route)
            self.tick()
            self.assertFalse(send_one(self.ledger.engine))
            self.vote("SOC-04", job)
            self.tick()
            self.login("FIN-17")
            self.assertEqual(self.runs()[0]["delivery"], "pending")
            with patch("enterprise.workflow_delivery.httpx.Client") as http:
                post = http.return_value.__enter__.return_value.stream
                post.side_effect = httpx.ConnectTimeout("timeout")
                self.assertTrue(send_one(self.ledger.engine))
                self.assertFalse(send_one(self.ledger.engine))
                self.assertEqual(
                    post.call_args.kwargs["json"],
                    dict(
                        event="workflow.completed",
                        document=self.doc,
                        version=1,
                        job=job,
                    ),
                )
                with self.ledger.write() as db:
                    db.execute(update(deliveries).values(due=0))
                post.side_effect = None
                self.assertTrue(send_one(self.ledger.engine))
                self.assertEqual(self.runs()[0]["delivery"], "sent")
                self.assertFalse(send_one(self.ledger.engine))
                with self.ledger.write() as db:
                    db.execute(update(deliveries).values(due=0, state="pending"))
                with patch.dict("os.environ", {"TRACECASE_CONNECTOR_OPS": ""}):
                    self.assertTrue(send_one(self.ledger.engine))
                self.assertEqual(self.runs()[0]["delivery"], "cancelled")
                self.assertEqual(post.call_count, 2)

    def test_catalog_and_admission(self):
        from collections import Counter

        defs = self.c.get("catalog").json()["registry"]
        self.assertEqual(len(defs), 96)
        self.assertEqual(
            set(Counter(d["category"] for d in defs.values()).values()), {8}
        )
        self.post("check", self.graph("manual", "arbitrary", "report"), 422)
        self.post("check", self.graph("manual", "isolate"), 403)
        graph = self.graph("manual", "stats", "report")
        graph["nodes"][1]["arg"] = "unexpected"
        self.post("check", graph, 422)
        graph = self.post("plan", dict(question="檢查個資，要求主管覆核"))["graph"]
        self.assertEqual(graph["nodes"][-1]["kind"], "report")
        self.post("check", graph)

    def test_trace_evidence(self):
        path = self.save(
            self.graph(
                "manual",
                "metadata",
                "folderinfo",
                "access",
                "versions",
                "indexinfo",
                "integrity",
                "lineage",
                "snapshot",
                "report",
            )
        )
        self.run_job(path)
        self.tick()
        job = self.runs()[0]
        self.assertEqual(job["state"], "completed", job)
        self.assertEqual(job["timeline"][4]["details"]["count"], 1)
        self.assertNotIn("test", str(job["timeline"]))

    def test_policy_change_blocks_approved_job(self):
        from enterprise import governance

        job = self.run_job(self.save(self.graph("manual", "manager", "lock")))
        self.tick()
        self.vote("MGR-02", job)
        change = governance.propose(
            self.ledger,
            "SOC-04",
            governance.Proposal(base=0, spec=governance.Rules(burst=4)),
        )
        governance.decide(self.ledger, "AUD-01", change["id"], True)
        self.tick()
        self.login("FIN-17")
        self.assertEqual(self.runs()[0]["state"], "failed")

    def test_revocation_and_old_approval_api(self):
        from enterprise import policies
        from enterprise.ledger import Rejected
        from unittest.mock import patch

        job = self.run_job(self.save(self.graph("manual", "manager", "lock")))
        self.tick()
        roles = self.app.state.scheduler.roles
        with self.assertRaises(Rejected):
            policies.decide(self.ledger, "MGR-02", roles, job, True)
        data = self.vote("FIN-17", job, 403)
        self.login("MGR-02")
        self.post(f"runs/{job}/action", {**data, "fingerprint": "stale"}, 409)
        self.vote("MGR-02", job)
        with patch.dict(roles, {"MGR-02": "employee"}):
            self.tick()
        self.login("FIN-17")
        self.assertEqual(self.runs()[0]["state"], "failed")

    def test_atomic_batch_and_delay(self):
        route = self.save(self.graph("manual", "report"))
        self.post(route + "/start", dict(targets=[self.target, self.target]), 409)
        self.assertFalse(self.runs())
        graph = self.graph("manual", "delay", "report")
        graph["nodes"][1]["arg"] = "120"
        self.run_job(self.save(graph))
        self.tick()
        self.assertEqual(self.runs()[0]["state"], "queued")
        self.assertFalse(self.tick())

    def test_csv(self):
        doc = self.ledger.publish(
            "FIN-17", "cost.csv", b"name,amount\nfee,300\nvat,15"
        )["doc"]
        graph = self.graph(
            "manual", "profile", "sum", "total", "manager", "report", "stop"
        )
        graph["nodes"][2]["arg"] = "amount"
        graph["nodes"][3]["arg"] = "315"
        graph["edges"][3]["port"] = "yes"
        graph["edges"][-1] = dict(source="n3", target="n6", port="no")
        r = self.post(self.save(graph) + "/preview", dict(doc=doc, version=1))
        self.assertEqual(r["terminal"], "report")
        self.assertEqual(r["timeline"][3]["details"]["port"], "yes")

    @unittest.skipUnless(os.getenv("TEST_POSTGRES_URL"), "dedicated PostgreSQL")
    def test_postgres_joint(self):
        self.app = make_app(os.environ["TEST_POSTGRES_URL"], demo=True)
        self.ledger = self.app.state.ledger
        self.addCleanup(self.ledger.engine.dispose)
        self.tick = self.app.state.scheduler.tick
        self.c = TestClient(self.app, base_url="http://localhost/api/studio/")
        self.login("FIN-17")
        self.doc = self.ledger.publish("FIN-17", "workflow-pg.txt", b"test")["doc"]
        self.target = dict(doc=self.doc, version=1)
        self.test_joint()

    def test_reject_personal_parameters(self):
        graph = self.graph("manual", "append", "report")
        graph["nodes"][1]["arg"] = "staff@example.com"
        self.post("check", graph, 403)

    def test_invalidate_after_file_changes(self):
        job = self.run_job(self.save(self.graph("manual", "manager", "lock")))
        self.tick()
        self.vote("MGR-02", job)
        self.ledger.publish("FIN-17", "report.txt", b"changed", self.doc, 1)
        self.tick()
        self.login("FIN-17")
        self.assertIn(self.runs()[0]["state"], ["cancelled", "failed"])

    def test_isolation(self):
        from enterprise.security import active

        job = self.run_job(self.save(self.graph("manual", "analyst", "isolate")))
        self.tick()
        self.vote("SOC-04", job)
        self.tick()
        self.login("FIN-17")
        self.assertEqual(self.runs()[0]["state"], "completed")
        with self.ledger.engine.connect() as db:
            self.assertTrue(active(db, self.doc))

    def test_expense_example(self):
        import json
        from pathlib import Path

        path = self.save(json.loads(Path("examples/expense-workflow.json").read_text()))
        for amount, gate in [(9800, "joint"), (800, "manager")]:
            doc = self.ledger.publish(
                "FIN-17",
                f"expense-{gate}.csv",
                f"item,amount\nhotel,{amount}\ntaxi,500".encode(),
            )["doc"]
            r = self.post(path + "/preview", dict(doc=doc, version=1))
            self.assertEqual(
                [t["kind"] for t in r["timeline"] if t["status"] == "requires_review"],
                [gate],
            )
            self.assertEqual(r["terminal"], "report")
