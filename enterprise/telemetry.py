"""Low-cardinality HTTP timings, worker health and optional OTLP traces."""

import os
import time

from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor
from prometheus_client import CollectorRegistry, Gauge, Histogram, generate_latest
from sqlalchemy import func, select, text

from .ledger import jobs


class Telemetry:
    def __init__(self, ledger, dispatch):
        self.ledger = ledger
        self.dispatch = dispatch
        self.registry = CollectorRegistry()
        self.duration = Histogram(
            "tracecase_http_seconds",
            "Gateway response duration",
            ["route", "method", "status"],
            registry=self.registry,
        )
        self.depth = Gauge(
            "tracecase_jobs", "Jobs by state", ["state"], registry=self.registry
        )
        self.provider = TracerProvider(
            resource=Resource.create({"service.name": "tracecase"})
        )
        endpoint = os.getenv("TRACECASE_OTLP")
        if endpoint:
            from opentelemetry.exporter.otlp.proto.http.trace_exporter import (
                OTLPSpanExporter,
            )

            self.provider.add_span_processor(
                BatchSpanProcessor(OTLPSpanExporter(endpoint=endpoint, timeout=3))
            )
        self.tracer = self.provider.get_tracer("gateway")

    def health(self):
        try:
            with self.ledger.engine.connect() as db:
                db.execute(text("SELECT 1"))
                counts = dict(
                    db.execute(
                        select(jobs.c.state, func.count()).group_by(jobs.c.state)
                    ).all()
                )
            for state in (
                "review",
                "queued",
                "running",
                "failed",
                "completed",
                "cancelled",
            ):
                self.depth.labels(state).set(counts.get(state, 0))
            redis_ok = not self.dispatch or bool(self.dispatch.client.ping())
            return {
                "ok": redis_ok,
                "queue": "redis" if self.dispatch else "local",
                "jobs": counts,
            }
        except Exception:
            return {"ok": False, "queue": "unavailable", "jobs": {}}

    def metrics(self):
        self.health()
        return generate_latest(self.registry)


class Observe:
    def __init__(self, app, telemetry):
        self.app = app
        self.t = telemetry

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http" or not scope["path"].startswith("/api/"):
            return await self.app(scope, receive, send)
        status = 500
        start = time.monotonic()

        async def capture(message):
            nonlocal status
            if message["type"] == "http.response.start":
                status = message["status"]
            await send(message)

        with self.t.tracer.start_as_current_span(
            "gateway", record_exception=False, set_status_on_exception=False
        ) as span:
            try:
                await self.app(scope, receive, capture)
            finally:
                route = getattr(scope.get("route"), "path", "unmatched")
                method = (
                    scope["method"] if scope["method"] in ("GET", "POST") else "other"
                )
                span.update_name(method + " " + route)
                span.set_attribute("http.response.status_code", status)
                self.t.duration.labels(route, method, status).observe(
                    time.monotonic() - start
                )
