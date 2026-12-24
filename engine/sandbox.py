"""Work on untrusted PDFs in a child process with hard limits. Files go in and come out through one private folder."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile

SECONDS = 100
MEMORY = 1024**3


def run(kind, args, files):
    """The result, and every file the child wrote."""
    with tempfile.TemporaryDirectory() as folder:
        inside, outside = Path(folder, "in"), Path(folder, "out")
        inside.mkdir()
        outside.mkdir()
        for name, body in files.items():
            (inside / name).write_bytes(body)
        done = subprocess.run(
            [sys.executable, "-m", "engine.sandbox", kind, folder],
            input=json.dumps(args).encode(),
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=SECONDS + 20,
            check=True,
        )
        return json.loads(done.stdout), {
            p.name: p.read_bytes() for p in outside.iterdir()
        }


if __name__ == "__main__":
    import resource

    resource.setrlimit(resource.RLIMIT_CPU, (SECONDS, SECONDS + 1))
    if sys.platform == "linux":
        resource.setrlimit(resource.RLIMIT_AS, (MEMORY, MEMORY))
    from . import extend, render, seal, verify

    kind, folder = sys.argv[1:]
    work = dict(
        render=render.run,
        seal=seal.run,
        verify=verify.run,
        verifypersonal=verify.personal,
        extend=extend.run,
    )[kind]
    result = work(json.load(sys.stdin), Path(folder, "in"), Path(folder, "out"))
    print(json.dumps(result))
