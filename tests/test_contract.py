import json
import re
import unittest
from pathlib import Path

from enterprise.contract import ENDPOINTS, contract


class Contract(unittest.TestCase):
    def test_published_contract_matches_routes(self):
        spec = contract()
        self.assertEqual(spec, json.loads(Path("docs/openapi.json").read_text()))
        entries = [
            op["operationId"] for path in spec["paths"].values() for op in path.values()
        ]
        self.assertCountEqual(entries, ENDPOINTS)
        for path, operations in spec["paths"].items():
            for op in operations.values():
                params = op.get("parameters", [])
                self.assertCountEqual(
                    re.findall(r"{([^}]+)}", path),
                    [p["name"] for p in params if p["in"] == "path" and p["required"]],
                    path,
                )
                if path.startswith("/api/admin/"):
                    self.assertEqual(op["security"], [{"passwordJWT": []}])
