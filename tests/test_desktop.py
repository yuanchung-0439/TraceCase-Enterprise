"""Check local launcher readiness and operator-only credential output."""

import io
import os
import shutil
import subprocess
import tempfile
from pathlib import Path
import unittest
from unittest.mock import patch

from enterprise import desktop


class Launcher(unittest.TestCase):
    @unittest.skipUnless(shutil.which("sh") and os.name == "posix", "POSIX staging")
    def test_staged_build_contains_gateway_imports(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            for name in (
                "Dockerfile",
                ".dockerignore",
                "compose.yaml",
                "requirements.txt",
            ):
                shutil.copy(name, root / name)
            for name in ("engine", "enterprise", "web", "guard", "ops", "scripts"):
                shutil.copytree(
                    name, root / name, ignore=shutil.ignore_patterns("__pycache__")
                )
            docker = root / "docker"
            docker.write_text("""#!/bin/sh
set -eu
test -s guard/fusion.py
test -f guard/__init__.py
test -s enterprise/static/governance.mjs
test -s engine/dlp.py
test ! -d data
""")
            docker.chmod(0o700)
            subprocess.run(
                ["sh", "scripts/stack.sh", "config"],
                cwd=root,
                env={**os.environ, "PATH": folder + ":" + os.environ["PATH"]},
                check=True,
            )

    def test_login_requires_interactive_terminal(self):
        with (
            patch("sys.stdin.isatty", return_value=False),
            self.assertRaises(RuntimeError),
        ):
            desktop.show_login()

    def test_password_set_for_selected_account_only(self):
        with (
            patch("sys.stdout", new_callable=io.StringIO) as output,
            patch("sys.stdout.isatty", return_value=True),
            patch("sys.stdin.isatty", return_value=True),
            patch("builtins.input", side_effect=["0", "4", ""]),
            patch("enterprise.desktop.operator_ledger", return_value="ledger"),
            patch("enterprise.desktop.prompt", return_value="not-printed-here"),
            patch("enterprise.desktop.manage") as manage,
        ):
            desktop.show_login()
        manage.assert_called_once_with(
            "ledger",
            "SOC-04",
            password="not-printed-here",
            role="analyst",
            unit="finance",
        )
        self.assertNotIn("not-printed-here", output.getvalue())

    def test_health_requires_redis_and_bucket(self):
        with (
            patch("enterprise.desktop.build_opener") as opener,
            patch("enterprise.desktop.create_engine"),
            patch("enterprise.desktop.Redis.from_url") as redis,
            patch("enterprise.desktop.Bucket") as bucket,
            patch.dict(
                "os.environ",
                TRACECASE_DATABASE_URL="db",
                TRACECASE_REDIS="redis",
                TRACECASE_BUCKET="test",
            ),
        ):
            response = opener.return_value.open.return_value.__enter__.return_value
            response.read.return_value = '{"password":true}'
            ping = redis.return_value.__enter__.return_value.ping
            ping.return_value = False
            with self.assertRaises(RuntimeError):
                desktop.check()
            bucket.assert_not_called()
            ping.return_value = True
            desktop.check()
            bucket.assert_called_once_with("test")
