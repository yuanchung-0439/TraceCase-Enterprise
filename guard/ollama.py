"""Fixed local Ollama origins for native and Docker Desktop deployments."""

import os


def endpoint(path):
    host = os.getenv("TRACECASE_OLLAMA_HOST", "127.0.0.1")
    if host not in {"127.0.0.1", "host.docker.internal"} or path not in {
        "chat",
        "embed",
        "tags",
    }:
        raise ValueError("僅允許使用本機 Ollama")
    return f"http://{host}:11434/api/{path}"
