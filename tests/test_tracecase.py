import tempfile
import unittest
from copy import deepcopy
from pathlib import Path

from tracecase import store
from tracecase.flow import execute, DEFAULT
from tracecase.ingest import parse, timestamp


class CaseTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        file = Path(tmp.name) / "db"
        store.initialize(file)
        self.db = store.connect(file)
        self.addCleanup(self.db.close)
        self.events = store.events(self.db, 1)

    def test_three_sources_chronology_and_pivot(self):
        self.assertEqual(len(self.events), 13)
        self.assertEqual(
            [e["at"] for e in self.events], sorted(e["at"] for e in self.events)
        )
        result = execute(DEFAULT, self.events)
        self.assertEqual([len(result[str(i)]) for i in range(1, 6)], [13, 6, 3, 1, 9])
        hits = [e for e in self.events if e["id"] in result["5"]]
        self.assertEqual({e["user"] for e in hits}, {"LAB\\lin"})
        self.assertEqual(len({e["sid"] for e in hits}), 3)
        self.assertEqual([e["kind"] for e in hits if e["code"] == "4663"], ["access"])

    def test_union_and_cycle(self):
        graph = deepcopy(DEFAULT)
        graph[3]["op"] = "union"
        self.assertEqual(len(execute(graph, self.events)["4"]), 8)
        graph[1]["parents"] = [5]
        with self.assertRaisesRegex(ValueError, "循環"):
            execute(graph, self.events)

    def test_reject_invalid_connections(self):
        for parents in ([], [1, 1], [0], [1, 3]):
            graph = deepcopy(DEFAULT)
            graph[1]["parents"] = parents
            with self.assertRaises(ValueError):
                execute(graph, self.events)

    def test_context_inclusive_and_account_scoped(self):
        source = dict(
            at="2025-01-01T00:00:00Z", host="host", user="a", kind="modify", id=1
        )
        events = [
            source,
            dict(source, at="2025-01-01T00:02:00Z", id=2, kind="access"),
            dict(source, id=3, user="b", kind="access"),
            dict(source, id=4, host="other", kind="access"),
        ]
        result = execute(
            [DEFAULT[0], DEFAULT[2], dict(DEFAULT[4], parents=[3])], events
        )
        self.assertEqual(result["5"], [1, 2])

    def test_snapshot_not_rewritten_by_new_evidence(self):
        before = store.history(self.db, 1, 1)
        store.ingest(
            self.db, 1, "extra.csv", b"at,host,kind\n2025-01-01T00:00Z,H,login"
        )
        self.assertEqual(store.history(self.db, 1, 1), before)
        self.assertEqual(len(store.events(self.db, 1)), 14)

    def test_isolation_and_note(self):
        other = store.create(self.db, "second")
        self.assertEqual(store.events(self.db, other), [])
        with self.assertRaises(ValueError):
            store.note(self.db, other, 1, "wrong")
        with self.assertRaises(ValueError):
            store.history(self.db, other, 1)
        store.note(self.db, 1, 1, "保留原始紀錄")
        self.assertEqual(store.snapshot(self.db, 1)["notes"][0]["eid"], 1)

    def test_duplicate_and_hash_verification(self):
        raw = (store.ROOT / "examples/files.csv").read_bytes()
        with self.assertRaises(ValueError):
            store.ingest(self.db, 1, "copy.csv", raw)
        self.assertTrue(all(item["ok"] for item in store.verify(self.db, 1)))
        self.db.execute("update sources set data=? where id=1", (b"modified",))
        self.assertFalse(store.verify(self.db, 1)[0]["ok"])

    def test_invalid_file_does_not_import_partial_rows(self):
        for name, raw in [
            ("a.csv", b"at,host,kind\n2025-01-01T00:00Z,H,login\nbad,H,login"),
            ("a.jsonl", b"null"),
            ("a.xml", b"<!DOCTYPE Events><Events/>"),
            ("a.evtx", b"EVTX"),
        ]:
            with self.assertRaises(ValueError):
                store.ingest(self.db, 1, name, raw)
        self.assertEqual(len(store.events(self.db, 1)), 13)

    def test_offsets_and_unsupported_events(self):
        self.assertEqual(
            timestamp("2025-01-01T08:00+08:00"), timestamp("2025-01-01T00:00Z")
        )
        with self.assertRaises(ValueError):
            timestamp("2025-01-01T08:00")
        raw = (
            (store.ROOT / "examples/security.xml")
            .read_bytes()
            .replace(b"4663", b"9999")
        )
        rows, ignored = parse("test.xml", raw)
        self.assertEqual((len(rows), ignored), (2, 1))
