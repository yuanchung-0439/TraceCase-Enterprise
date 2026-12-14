"""Rolling account baselines and a bounded, version-scoped evidence graph."""

from collections import defaultdict
from datetime import datetime, timedelta, timezone
from functools import lru_cache
from threading import Lock
from sqlalchemy import select
from .ledger import events, docs, files, alerts, scans, Rejected

training = Lock()


@lru_cache(maxsize=16)
def fit(history):
    import numpy as np
    from sklearn.ensemble import IsolationForest
    from sklearn.neural_network import MLPRegressor
    from sklearn.preprocessing import StandardScaler
    from sklearn.pipeline import make_pipeline
    from sklearn.compose import TransformedTargetRegressor

    x = np.log1p(history)
    forest = IsolationForest(
        n_estimators=64, max_samples=min(len(history), 256), random_state=41, n_jobs=1
    ).fit(x)
    encoder = TransformedTargetRegressor(
        regressor=make_pipeline(
            StandardScaler(),
            MLPRegressor(
                hidden_layer_sizes=(3,),
                activation="tanh",
                solver="lbfgs",
                max_iter=500,
                random_state=41,
                alpha=0.2,
            ),
        ),
        transformer=StandardScaler(),
    ).fit(x, x)
    errors = np.mean((encoder.predict(x) - x) ** 2, axis=1)
    return forest, encoder, max(0.1, float(np.quantile(errors, 0.95)))


def score(history, vector):
    if len(history) < 14 or len(set(history)) < 4:
        return {"mode": "baseline", "samples": len(history), "bonus": 0}
    import numpy as np

    with training:
        forest, encoder, limit = fit(tuple(history[-2048:]))
    x = np.log1p([vector])
    isolation = float(-forest.decision_function(x)[0])
    error = float(np.mean((encoder.predict(x) - x) ** 2))
    return dict(
        mode="ml",
        samples=min(2048, len(history)),
        isolation=round(isolation, 4),
        error=round(error, 4),
        limit=round(limit, 4),
        bonus=15 * int(isolation > 0) + 15 * int(error > limit),
    )


def behavior(ledger):
    now = datetime.now(timezone.utc)
    stats = defaultdict(lambda: [0, 0, 0, 0, set(), []])
    with ledger.engine.connect() as db:
        rows = db.execute(
            select(events)
            .where(
                events.c.at >= (now - timedelta(days=29)).isoformat(),
                events.c.kind.in_(["transfer.completed", "access.denied"]),
            )
            .order_by(events.c.id)
        ).mappings()
        for e in rows:
            at = datetime.fromisoformat(e.at)
            age = int((now - at).total_seconds() // 86400)
            if not 0 <= age <= 28:
                continue
            item = stats[e.actor, age]
            completed = e.kind == "transfer.completed"
            item[int(not completed)] += 1
            if completed:
                item[2] += e.bytes or 0
                item[3] += int(not 8 <= (at.hour + 8) % 24 < 19)
                item[4].add(e.doc)
            item[5].append(e.id)

    def vector(row):
        return (*row[:4], len(row[4]))

    history = [vector(stats[k]) for k in sorted(stats, key=lambda k: -k[1]) if k[1]]
    from .catalog import audit

    denied_units = defaultdict(int)
    if ledger.units:
        with ledger.engine.connect() as db:
            denied = list(
                db.execute(
                    select(audit.c.actor, audit.c.target).where(
                        audit.c.status == 403,
                        audit.c.at >= (now - timedelta(days=1)).isoformat(),
                        audit.c.target.like("doc=%"),
                    )
                )
            )
            ids = {int(target.split()[0][4:]) for _, target in denied}
            owners = dict(
                db.execute(
                    select(docs.c.id, docs.c.owner).where(docs.c.id.in_(ids))
                ).all()
            )
            for actor, target in denied:
                owner = owners.get(int(target.split()[0][4:]))
                if (
                    actor in ledger.units
                    and owner in ledger.units
                    and ledger.units[actor] != ledger.units[owner]
                ):
                    denied_units[actor] += 1
    results = []
    for name in sorted({k[0] for k in stats if k[1] < 8} | set(denied_units)):
        row = stats[name, 0]
        downloads, denied, size, night, distinct = vector(row)
        baseline = sum(stats[name, i][0] for i in range(1, 8)) / 7
        signals = (
            score(history, vector(row))
            if downloads + denied
            else dict(mode="inactive", samples=len(history), bonus=0)
        )
        points = (
            15 * denied
            + round(10 * max(0, downloads - max(2, baseline * 2)))
            + min(15, night * 5)
            + min(30, 10 * denied_units[name])
            + signals["bonus"]
        )
        results.append(
            dict(
                actor=name,
                downloads=downloads,
                denied=denied,
                bytes=size,
                night=night,
                distinct=distinct,
                cross_unit=denied_units[name],
                baseline=round(baseline, 2),
                score=min(100, points),
                evidence=row[5][-10:],
                signals=signals,
            )
        )
    return sorted(results, key=lambda x: -x["score"])


def graph(ledger, doc, version):
    with ledger.engine.connect() as db:
        file = (
            db.execute(
                select(docs.c.owner, files.c.digest, scans.c.result)
                .join_from(files, docs, files.c.doc == docs.c.id)
                .join(
                    scans,
                    (scans.c.doc == files.c.doc) & (scans.c.version == files.c.version),
                )
                .where(files.c.doc == doc, files.c.version == version)
            )
            .mappings()
            .first()
        )
        if not file:
            raise Rejected("找不到文件版本", 404)
        rows = (
            db.execute(
                select(events, alerts.c.rule)
                .outerjoin(alerts, alerts.c.id == events.c.id)
                .where(events.c.doc == doc, events.c.version == version)
                .order_by(events.c.id.desc())
                .limit(201)
            )
            .mappings()
            .all()
        )
    root = f"D{doc}v{version}"
    nodes = {root: dict(id=root, kind="version", label=f"DOC-{doc} v{version}")}
    edges = []

    def link(src, kind, key, label, relation):
        target = f"{kind}-{key}"
        nodes[target] = dict(id=target, kind=kind, label=label)
        edges.append(dict(source=src, target=target, relation=relation))
        return target

    link(root, "actor", file.owner, file.owner, "owner")
    link(root, "level", 0, file.result["level"], "classification")
    for row in rows[:200]:
        event = link(root, "event", row.id, f"E{row.id} · {row.kind}", "event")
        nodes[event].update(at=row.at, bytes=row.bytes)
        link(event, "actor", row.actor, row.actor, "actor")
        if row.ticket:
            link(event, "ticket", row.ticket, f"申請 #{row.ticket}", "ticket")
        if row.rule:
            link(event, "alert", row.id, row.rule, "alert")
        if row.kind in ("security.held", "security.released"):
            link(event, "hold", row.reason, "隔離單 #" + str(row.reason), "hold")
    return dict(
        root=root,
        digest=file.digest,
        nodes=list(nodes.values()),
        edges=edges,
        truncated=len(rows) > 200,
    )
