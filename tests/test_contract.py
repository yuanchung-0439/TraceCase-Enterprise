import json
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
