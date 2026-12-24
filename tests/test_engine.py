"""The engine reads files. It must never be able to reach the database, storage or the old platform."""

import subprocess
import sys
import unittest


class Isolation(unittest.TestCase):
    def test_engine_has_no_database_or_storage_dependency(self):
        code = (
            "import sys, engine.inspection, engine.dlp, engine.preview, engine.media;"
            "print(' '.join(sys.modules))"
        )
        loaded = subprocess.check_output([sys.executable, "-c", code], text=True)
        names = {name.split(".")[0] for name in loaded.split()}
        self.assertFalse({"sqlalchemy", "psycopg", "boto3", "enterprise"} & names)


if __name__ == "__main__":
    unittest.main()
