"""A time-stamping service (RFC 3161) for trying things out. It uses the clock of this machine."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import subprocess
import tempfile

KEYS = Path(os.getenv("TSA_KEYS", "/keys"))
CONFIG = """[tsa]
default_tsa = one
[one]
serial = {folder}/serial
crypto_device = builtin
signer_cert = {keys}/tsa.pem
signer_key = {keys}/tsa.key
signer_digest = sha256
default_policy = 1.2.3.4.1
digests = sha256
ess_cert_id_alg = sha256
"""


class Handler(BaseHTTPRequestHandler):
    timeout = 10

    def do_GET(self):
        self.answer(200, b"ok", "text/plain")

    def do_POST(self):
        size = int(self.headers.get("Content-Length") or 0)
        if not 0 < size <= 4096:
            return self.answer(413, b"", "text/plain")
        with tempfile.TemporaryDirectory() as folder:
            query, config = Path(folder, "query"), Path(folder, "config")
            query.write_bytes(self.rfile.read(size))
            config.write_text(CONFIG.format(folder=folder, keys=KEYS))
            Path(folder, "serial").write_text(os.urandom(8).hex().upper() + "\n")
            done = subprocess.run(
                [os.getenv("OPENSSL", "openssl"), "ts", "-reply"]
                + ["-config", config, "-queryfile", query],
                capture_output=True,
                timeout=10,
            )
        if done.returncode:
            return self.answer(400, b"", "text/plain")
        self.answer(200, done.stdout, "application/timestamp-reply")

    def answer(self, status, body, kind):
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(
        (os.getenv("TSA_HOST", "0.0.0.0"), int(os.getenv("TSA_PORT", "8318"))), Handler
    ).serve_forever()
