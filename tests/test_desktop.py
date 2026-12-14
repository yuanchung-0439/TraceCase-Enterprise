"""Check local launcher readiness and operator-only credential output."""

import io
import unittest
from unittest.mock import patch

from enterprise import desktop


class Launcher(unittest.TestCase):
    def setUp(self):
        self.keys = {name: "test-key-" + name for name in desktop.ACCOUNTS}

    def test_login_requires_interactive_terminal(self):
        with (
            patch("sys.stdin.isatty", return_value=False),
            self.assertRaises(RuntimeError),
        ):
            desktop.show_login(self.keys)

    def test_only_selected_key_is_shown(self):
        with (
            patch("sys.stdout", new_callable=io.StringIO) as output,
            patch("sys.stdout.isatty", return_value=True),
            patch("sys.stdin.isatty", return_value=True),
            patch("builtins.input", side_effect=["0", "4", ""]),
        ):
            desktop.show_login(self.keys)
        for name, token in self.keys.items():
            self.assertEqual(token in output.getvalue(), name == "SOC-04")

    def test_health_requires_redis_and_bucket(self):
        with (
            patch("enterprise.desktop.build_opener") as opener,
            patch("enterprise.desktop.Bucket") as bucket,
            patch.dict("os.environ", TRACECASE_BUCKET="test"),
        ):
            response = opener.return_value.open.return_value.__enter__.return_value
            for body in ['{"ok":false,"queue":"redis"}', '{"ok":true,"queue":"local"}']:
                response.read.return_value = body
                with self.assertRaises(RuntimeError):
                    desktop.check(self.keys)
            bucket.assert_not_called()
            response.read.return_value = '{"ok":true,"queue":"redis"}'
            desktop.check(self.keys)
            bucket.assert_called_once_with("test")
