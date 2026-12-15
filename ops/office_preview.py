"""Networkless Office renderer. Only the private Unix socket accepts input."""

import os
from pathlib import Path
import shutil
import signal
import socketserver
import subprocess
import tempfile
import threading
from http.server import BaseHTTPRequestHandler

SOCKET = Path("/run/preview/office.sock")
FORMATS = {"docx", "xlsx", "pptx", "doc", "xls", "ppt", "odt", "ods", "odp", "rtf"}
SLOT = threading.BoundedSemaphore()
PROFILE = b"""<?xml version="1.0" encoding="UTF-8"?>
<oor:items xmlns:oor="http://openoffice.org/2001/registry">
 <item oor:path="/org.openoffice.Office.Common/Security/Scripting">
  <prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop>
  <prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop>
 </item>
</oor:items>"""


def convert(body, extension):
    with tempfile.TemporaryDirectory(dir="/tmp") as folder:
        home = Path(folder)
        profile = home / "profile"
        (profile / "user").mkdir(parents=True)
        (profile / "user/registrymodifications.xcu").write_bytes(PROFILE)
        source = home / ("document." + extension)
        source.write_bytes(body)
        proc = subprocess.Popen(
            [
                "soffice",
                "-env:UserInstallation=" + profile.as_uri(),
                "--headless",
                "--nologo",
                "--norestore",
                "--nodefault",
                "--nofirststartwizard",
                "--convert-to",
                "pdf",
                "--outdir",
                folder,
                str(source),
            ],
            cwd=folder,
            env=dict(
                HOME=folder,
                TMPDIR=folder,
                PATH="/usr/bin:/bin",
                LANG="C.UTF-8",
                SAL_USE_VCLPLUGIN="svp",
            ),
            start_new_session=True,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        try:
            if proc.wait(timeout=22):
                raise ValueError()
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid, signal.SIGKILL)
            proc.wait()
            raise ValueError() from None
        output = home / "document.pdf"
        if (
            output.is_symlink()
            or not output.is_file()
            or output.stat().st_size > 32 * 1024**2
        ):
            raise ValueError()
        pdf = output.read_bytes()
        if not pdf.startswith(b"%PDF-"):
            raise ValueError()
        return pdf


class Handler(BaseHTTPRequestHandler):
    timeout = 10

    def log_message(self, *_):
        pass

    def reply(self, code, body=b""):
        self.send_response(code)
        self.send_header("Content-Type", "application/pdf" if body else "text/plain")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)

    def do_GET(self):
        self.reply(204 if self.path == "/ready" and shutil.which("soffice") else 404)

    def do_POST(self):
        ext = self.path.removeprefix("/convert/")
        if ext not in FORMATS or self.path != "/convert/" + ext:
            return self.reply(404)
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            return self.reply(400)
        if not 0 < length <= 8 * 1024**2:
            return self.reply(413)
        if not SLOT.acquire(timeout=8):
            return self.reply(503)
        try:
            body = self.rfile.read(length)
            if len(body) != length:
                return self.reply(400)
            pdf = convert(body, ext)
        except (OSError, ValueError):
            return self.reply(422)
        finally:
            SLOT.release()
        self.reply(200, pdf)


if __name__ == "__main__":
    os.umask(0o077)
    SOCKET.unlink(missing_ok=True)
    with socketserver.ThreadingUnixStreamServer(str(SOCKET), Handler) as server:
        server.serve_forever()
