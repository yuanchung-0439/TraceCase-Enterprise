"""Versioned workflows. Job ownership, approvals and publication use the ledger's locks."""

import hashlib
import time
from typing import Literal

from pydantic import BaseModel, Field
from sqlalchemy import delete, select, update

from . import governance, inspection, policies, retrieval, security
from .ledger import (
    Rejected,
    document,
    files,
    filing,
    jobs,
    record,
    runs,
    deliveries,
    workflows,
    bindings_flow,
    scans,
    grants,
    requests,
    tags,
    index,
)
from .workflow_graph import Graph, REGISTRY, compile_graph, digest, require
from .workflow_ops import evaluate
from .workflow_graph import screen_parameters


class Save(BaseModel, extra="forbid"):
    graph: Graph
    parent: int | None = Field(default=None, gt=0)
    share: bool = False


class Target(BaseModel, extra="forbid"):
    doc: int = Field(gt=0)
    version: int = Field(gt=0)


class Start(BaseModel, extra="forbid"):
    targets: list[Target] = Field(min_length=1, max_length=100)
    due: int | None = Field(default=None, ge=0)


class Action(BaseModel, extra="forbid"):
    action: Literal["approve", "reject", "pause", "resume", "cancel"]
    node: str = Field(default="", max_length=48)
    fingerprint: str = Field(default="", max_length=64)


def now():
    return int(time.time())


def unit(ledger, name):
    return ledger.units.get(name) if ledger.units is not None else "default"


def can_review(flow, user, role, group):
    return (
        flow.state == "submitted"
        and flow.owner != user
        and ((role == "manager" and flow.unit == group) or role == "reviewer")
    )


def visible(flow, user, role, group):
    return (
        flow.owner == user
        or can_review(flow, user, role, group)
        or (flow.state == "shared" and flow.unit == group)
    )


def load(db, key):
    row = db.execute(select(workflows).where(workflows.c.id == key)).mappings().first()
    require(row and digest(row.spec) == row.digest, "找不到有效流程版本", 404)
    return row


def usable(flow, actor, group):
    return flow.unit == group and (flow.owner == actor or flow.state == "shared")


def trigger(db, actor, doc, version, event, folder=""):
    key = db.scalar(
        select(bindings_flow.c.flow).where(
            bindings_flow.c.actor == actor,
            bindings_flow.c.event == event,
            bindings_flow.c.folder == folder,
        )
    )
    if key:
        flow = load(db, key)
        queue(db, flow, actor, doc, version, now(), automatic=True)


def queue(db, flow, actor, doc, version, due, automatic=False):
    row = document(db, doc, editing=not automatic)
    require(row.owner == actor, "僅能執行自己的文件", 403)
    require(row.version == version, "文件版本已變更", 409)
    if db.scalar(
        select(jobs.c.id).where(
            jobs.c.doc == doc,
            jobs.c.version == version,
            jobs.c.state.in_(["queued", "review", "running"]),
        )
    ):
        if automatic:
            record(db, actor, "workflow.skipped", doc, version, reason="busy")
            return
        raise Rejected("此文件已有進行中的工作")
    revision = governance.current(db)[0]
    source = db.scalar(
        select(files.c.digest).where(files.c.doc == doc, files.c.version == version)
    )
    job = db.execute(
        jobs.insert().values(
            actor=actor,
            doc=doc,
            version=version,
            due=due,
            state="queued",
            params=dict(workflow=flow.id, delays={}),
        )
    ).inserted_primary_key[0]
    db.execute(
        runs.insert().values(
            job=job,
            flow=flow.id,
            revision=revision,
            source=source,
            timeline=[],
            votes=[],
            waiting={},
            created=now(),
        )
    )
    record(db, actor, "workflow.queued", doc, version, reason=str(job))
    return job


def eligible(ledger, user, roles, owner, waiting):
    role = roles.get(user)
    return (
        roles.get(owner) == "employee"
        and owner != user
        and role in waiting.get("roles", [])
        and (not waiting.get("assigned") or waiting["assigned"] == user)
        and (role != "manager" or unit(ledger, user) == unit(ledger, owner))
    )


def valid_votes(ledger, roles, actor, votes):
    for vote in votes:
        require(
            roles.get(vote["actor"]) == vote["role"]
            and eligible(
                ledger, vote["actor"], roles, actor, dict(roles=[vote["role"]])
            ),
            "覆核權限已變更",
            403,
        )


def job_view(row):
    return {
        k: row[k]
        for k in (
            "job",
            "flow",
            "name",
            "actor",
            "doc",
            "version",
            "due",
            "state",
            "result",
            "started",
            "finished",
            "source",
            "revision",
            "created",
            "waiting",
            "votes",
            "timeline",
            "digest",
            "delivery",
        )
    }


def history():
    return select(
        runs,
        jobs.c.actor,
        jobs.c.doc,
        jobs.c.version,
        jobs.c.due,
        jobs.c.state,
        jobs.c.result,
        jobs.c.started,
        jobs.c.finished,
        workflows.c.spec,
        workflows.c.digest,
        deliveries.c.state.label("delivery"),
        workflows.c.spec["name"].as_string().label("name"),
    ).select_from(
        runs.join(jobs)
        .join(workflows)
        .outerjoin(deliveries, deliveries.c.job == runs.c.job)
    )


class Studio:
    def __init__(self, ledger, roles, model=None, embedding=None):
        self.ledger = ledger
        self.roles = roles
        self.model = model
        self.embedding = embedding

    def listing(self, user):
        group = unit(self.ledger, user)
        role = self.roles[user]
        with self.ledger.engine.connect() as db:
            versions = db.execute(
                select(workflows)
                .where(
                    (workflows.c.owner == user)
                    | ((workflows.c.state == "shared") & (workflows.c.unit == group))
                    | (
                        workflows.c.state == "submitted"
                        if role in ("manager", "reviewer")
                        else False
                    )
                )
                .order_by(workflows.c.id.desc())
            ).mappings()
            result = [
                dict(r, canReview=can_review(r, user, role, group))
                for r in versions
                if visible(r, user, role, group)
            ]
            bound = list(
                db.scalars(
                    select(bindings_flow.c.flow).where(bindings_flow.c.actor == user)
                )
            )
        return dict(registry=REGISTRY, versions=result, bindings=bound)

    def save(self, user, payload):
        compile_graph(payload.graph, screen=True)
        spec = payload.graph.model_dump()
        group = unit(self.ledger, user)
        with self.ledger.write() as db:
            if payload.parent:
                parent = load(db, payload.parent)
                require(usable(parent, user, group), "無權引用此版本", 403)
            for node in payload.graph.nodes:
                if node.kind == "subflow":
                    require(not payload.share, "含私人子流程的版本不能分享")
                    self.macro(db, user, node.arg)
                if node.kind == "assigned":
                    require(
                        self.roles.get(node.arg) == "manager"
                        and unit(self.ledger, node.arg) == group,
                        "請選擇同部門主管",
                    )
            key = db.execute(
                workflows.insert().values(
                    owner=user,
                    unit=group,
                    parent=payload.parent,
                    spec=spec,
                    digest=digest(spec),
                    created=now(),
                    state="submitted" if payload.share else "private",
                )
            ).inserted_primary_key[0]
        return dict(id=key, digest=digest(spec))

    def macro(self, db, user, key):
        spec = db.scalar(
            select(policies.policies.c.spec).where(
                policies.policies.c.id == int(key), policies.policies.c.owner == user
            )
        )
        require(spec, "找不到本人文字範本", 404)
        return spec.get("steps") or [
            dict(op="replace", find=spec["find"], value=spec["replacement"])
        ]

    def review(self, user, key, approve):
        with self.ledger.write() as db:
            flow = load(db, key)
            require(
                can_review(flow, user, self.roles[user], unit(self.ledger, user)),
                "無權審核流程",
                403,
            )
            state = "shared" if approve else "rejected"
            result = db.execute(
                update(workflows)
                .where(workflows.c.id == key, workflows.c.state == "submitted")
                .values(state=state, reviewer=user)
            )
            require(result.rowcount, "流程已處理", 409)
        return dict(state=state)

    def bind(self, user, key, enable):
        with self.ledger.write() as db:
            flow = load(db, key)
            require(usable(flow, user, unit(self.ledger, user)), "不可使用此流程", 403)
            spec = Graph.model_validate(flow.spec)
            source = next(
                n for n in spec.nodes if REGISTRY[n.kind]["family"] == "source"
            )
            require(source.kind != "manual", "需選擇事件觸發器")
            t = bindings_flow
            where = (
                t.c.actor == user,
                t.c.event == source.kind,
                t.c.folder == source.arg,
            )
            active = db.scalar(select(t.c.flow).where(*where))
            if enable:
                require(not active, "此事件已有流程，請先解除綁定", 409)
                db.execute(
                    t.insert().values(
                        actor=user, flow=key, event=source.kind, folder=source.arg
                    )
                )
            else:
                require(active == key, "綁定已變更", 409)
                db.execute(delete(t).where(*where))
        return dict(enabled=enable)

    def launch(self, user, key, data):
        due = data.due if data.due is not None else now()
        require(now() - 60 <= due <= now() + 90 * 86400, "請設定 90 天內的排程")
        with self.ledger.write() as db:
            flow = load(db, key)
            require(usable(flow, user, unit(self.ledger, user)), "不可使用此流程", 403)
            ids = [
                queue(db, flow, user, x.doc, x.version, due)
                for x in sorted(data.targets, key=lambda x: x.doc)
            ]
        return dict(jobs=ids, due=due)

    def trace(self, user, key=None):
        role = self.roles[user]
        out = []
        with self.ledger.engine.connect() as db:
            query = history().order_by(runs.c.job.desc())
            if key:
                query = query.where(runs.c.job == key)
            elif role == "employee":
                query = query.where(jobs.c.actor == user).limit(100)
            else:
                query = query.where(jobs.c.state == "review")
            for row in db.execute(query).mappings():
                review = row.state == "review" and eligible(
                    self.ledger, user, self.roles, row.actor, row.waiting
                )
                if (
                    row.actor != user
                    and not review
                    and not (key and role in ("analyst", "reviewer"))
                ):
                    continue
                data = job_view(row)
                if row.state != "review":
                    data["waiting"] = {}
                data["canReview"] = review
                if review:
                    data["spec"] = row.spec
                out.append(data)
        if key:
            require(out, "無權檢視工作", 403)
            return out[0]
        return out

    def action(self, user, key, data):
        with self.ledger.write() as db:
            item = db.execute(select(jobs).where(jobs.c.id == key)).mappings().first()
            require(item, "工作不存在", 404)
            a = data.action
            if a in ("approve", "resume"):
                row = document(db, item.doc, editing=True)
                require(
                    row.version == item.version and row.owner == item.actor,
                    "文件已變更",
                    409,
                )
            item = (
                db.execute(select(jobs).where(jobs.c.id == key).with_for_update())
                .mappings()
                .one()
            )
            run = db.execute(select(runs).where(runs.c.job == key)).mappings().first()
            require(
                run and item.state in ("queued", "review", "running"),
                "工作已經結束",
                409,
            )
            waiting = run.waiting
            votes = list(run.votes)
            if a in ("approve", "reject"):
                require(
                    item.state == "review"
                    and eligible(self.ledger, user, self.roles, item.actor, waiting),
                    "無權處理此關卡",
                    403,
                )
                require(
                    data.node == waiting["node"]
                    and data.fingerprint == waiting["fingerprint"],
                    "簽核關卡已變更",
                    409,
                )
                require(
                    not any(
                        v["actor"] == user
                        and v["node"] == data.node
                        and v["fingerprint"] == data.fingerprint
                        for v in votes
                    ),
                    "已處理",
                    409,
                )
                votes.append(
                    dict(
                        actor=user,
                        role=self.roles[user],
                        node=data.node,
                        fingerprint=data.fingerprint,
                        action=a,
                        at=now(),
                    )
                )
                state = "queued" if a == "approve" else "cancelled"
            else:
                require(user == item.actor, "非工作建立者", 403)
                if a == "pause":
                    require(item.state == "queued", "僅可暫停排隊中的工作", 409)
                    state = "review"
                elif a == "resume":
                    require(
                        item.state == "review" and waiting.get("paused"),
                        "工作未暫停",
                        409,
                    )
                    state = "queued"
                else:
                    state = "cancelled"
            db.execute(
                update(runs)
                .where(runs.c.job == key)
                .values(votes=votes, waiting={"paused": True} if a == "pause" else {})
            )
            values = dict(state=state)
            if state == "cancelled":
                values.update(
                    params={},
                    result="已退回" if a == "reject" else "已取消",
                    finished=now(),
                )
            db.execute(update(jobs).where(jobs.c.id == key).values(**values))
            record(db, user, "workflow." + a, item.doc, item.version, reason=str(key))
        return dict(state=state)

    def context(self, user, key, doc, version, job=None):
        with self.ledger.write() as db:
            flow = load(db, key)
            group = unit(self.ledger, user)
            require(
                self.roles.get(user) == "employee" and usable(flow, user, group),
                "不可執行此流程",
                403,
            )
            row = document(db, doc, editing=True)
            require(row.owner == user, "僅限文件擁有者", 403)
            require(row.version == version, "文件已升版", 409)
            spec = Graph.model_validate(flow.spec)
            body, error = self.ledger.read_version(db, doc, version)
            require(not error, "原始檔案核對失敗")
            scan = db.scalar(
                select(scans.c.result).where(
                    scans.c.doc == doc, scans.c.version == version
                )
            )
            revision, policy = governance.current(db)
            require(
                scan and scan.get("revision", 0) == revision,
                "防護策略已更新，請先複檢",
                409,
            )
            macros = {
                n.arg: self.macro(db, user, n.arg)
                for n in spec.nodes
                if n.kind == "subflow"
            }
            for key_id in macros:
                _, route = policies.policy_route(db, user, int(key_id), doc, version)
                require(route == "run", "此子流程需使用原範本的主管簽核程序", 403)
            for n in spec.nodes:
                if n.kind == "webhook":
                    from .workflow_delivery import endpoint

                    endpoint(n.arg)
            votes = []
            source = hashlib.sha256(body).hexdigest()
            if job:
                run = (
                    db.execute(select(runs).where(runs.c.job == job.id))
                    .mappings()
                    .one()
                )
                require(
                    run.source == source
                    and run.revision == revision
                    and run.flow == flow.id,
                    "權限或來源已變更",
                    409,
                )
                votes = run.votes
                valid_votes(self.ledger, self.roles, user, votes)
        ext = row.name.rsplit(".", 1)[-1].lower()
        if ext in ("txt", "csv"):
            require(len(body) <= 262144, "文字文件超過 256 KiB")
            try:
                original = body.decode("utf-8")
            except UnicodeDecodeError:
                raise Rejected("文字流程僅支援 UTF-8", 422) from None
        else:
            original = inspection.inspect(row.name, body, extract=True).get("text")
            require(original, "文件無法完整解析或超過 48,000 字")
        for steps in macros.values():
            for step in steps:
                security.check_edit(step.get("find"), step.get("value"), policy=policy)
        screen_parameters(spec, policy)
        return spec, dict(
            unit=group,
            ledger=self.ledger,
            source=source,
            revision=revision,
            body=body,
            doc=doc,
            version=version,
            name=row.name,
            ext=ext,
            scan=scan,
            policy=policy,
            macros=macros,
            original=original,
            parsed=True,
            preview=job is None,
            votes=votes,
            delays=job.params.get("delays", {}) if job else {},
            model=self.model,
            embedding=self.embedding,
        )

    def preview(self, user, key, target):
        spec, ctx = self.context(user, key, target.doc, target.version)
        trace = []
        _, (sink, frame) = evaluate(spec, ctx, trace)
        excerpt = security.checked(frame.text, "preview", policy=ctx["policy"])[:800]
        with self.ledger.write() as db:
            require(
                governance.current(db, True)[0] == ctx["revision"], "策略已更新", 409
            )
            current = document(db, target.doc, editing=True)
            require(
                current.version == target.version and current.owner == user,
                "文件版本已變更",
                409,
            )
            require(
                usable(load(db, key), user, unit(self.ledger, user)),
                "流程授權變更",
                403,
            )
            record(
                db,
                user,
                "workflow.preview",
                target.doc,
                target.version,
                reason=str(key),
            )
        return dict(
            timeline=trace,
            terminal=sink.kind,
            size=len(frame.text.encode()),
            excerpt=excerpt,
        )

    def execute(self, row, claim, directory):
        trace = []
        try:
            spec, ctx = self.context(
                row.actor, row.params["workflow"], row.doc, row.version, row
            )
            wait, output = evaluate(spec, ctx, trace)
            prepared = None
            if output and output[0].kind in ("index", "vector"):
                prepared = prepare_index(ctx, output[0].kind)
            if directory:
                directory.sync()
            valid_votes(self.ledger, self.roles, row.actor, ctx["votes"])
            require(self.roles.get(row.actor) == "employee", "執行權限已撤銷", 403)
            with self.ledger.write() as db:
                require(
                    governance.current(db, True)[0] == ctx["revision"],
                    "防護策略已變更",
                    409,
                )
                require(
                    usable(
                        load(db, row.params["workflow"]),
                        row.actor,
                        unit(self.ledger, row.actor),
                    ),
                    "流程授權變更",
                    403,
                )
                doc = document(db, row.doc, editing=True)
                require(
                    doc.version == row.version and doc.owner == row.actor,
                    "文件版本已變更",
                    409,
                )
                active = (
                    db.execute(
                        select(jobs).where(jobs.c.id == row.id).with_for_update()
                    )
                    .mappings()
                    .one()
                )
                require(
                    active.state == "running" and active.params.get("claim") == claim,
                    "工作租約失效",
                    409,
                )
                waiting = {}
                if wait:
                    params = {**active.params, "attempt": 0}
                    if wait["status"] == "waiting":
                        waiting = dict(node=wait["id"], **wait["details"])
                        values = dict(state="review", params=params)
                    else:
                        due = wait["details"]["until"]
                        params["delays"] = {**params["delays"], wait["id"]: due}
                        values = dict(state="queued", params=params, due=due)
                    db.execute(update(jobs).where(jobs.c.id == row.id).values(**values))
                    record(
                        db,
                        row.actor,
                        "workflow." + wait["status"],
                        row.doc,
                        row.version,
                        reason=str(row.id),
                    )
                elif output[0].kind != "publish":
                    finish(db, row, output[0], ctx, prepared)
                db.execute(
                    update(runs)
                    .where(runs.c.job == row.id)
                    .values(timeline=trace, waiting=waiting)
                )
            if output and output[0].kind == "publish":
                self.ledger.publish(
                    row.actor,
                    ctx["name"],
                    output[1].text.encode(),
                    row.doc,
                    row.version,
                    job=row.id,
                    claim=claim,
                    expected_revision=ctx["revision"],
                )
        except Rejected as exc:
            with self.ledger.write() as db:
                current = (
                    db.execute(
                        select(jobs).where(jobs.c.id == row.id).with_for_update()
                    )
                    .mappings()
                    .one()
                )
                if current.state == "running" and current.params.get("claim") == claim:
                    if trace and trace[-1]["status"] == "done":
                        trace[-1].update(status="failed", error=str(exc))
                    db.execute(
                        update(runs).where(runs.c.job == row.id).values(timeline=trace)
                    )
            raise


def prepare_index(ctx, k):
    model = ctx["embedding"] if k == "vector" else None
    require(k != "vector" or model, "需配置嵌入模型", 503)
    safe = security.checked(ctx["original"], "retrieval", policy=ctx["policy"])
    require(len(safe) <= 48000, "文件過長")
    parts = [safe[i : i + 900] for i in range(0, max(1, len(safe) - 100), 800)]
    vectors = retrieval.embed(model, parts) if model else [b""] * len(parts)
    return [
        dict(
            doc=ctx["doc"],
            version=ctx["version"],
            part=i + 1,
            terms=retrieval.tokens(part),
            model=model or "",
            vector=vectors[i],
        )
        for i, part in enumerate(parts)
    ]


def finish(db, row, node, ctx, prepared):
    doc = row.doc
    k = node.kind
    status = "cancelled" if k == "stop" else "completed"
    db.execute(
        update(jobs)
        .where(jobs.c.id == row.id)
        .values(
            params={},
            state=status,
            result=node.arg if k == "notify" else REGISTRY[k]["label"],
            finished=now(),
        )
    )
    if k == "untag":
        db.execute(delete(tags).where(tags.c.doc == doc))
    elif k == "unindex":
        db.execute(delete(index).where(index.c.doc == doc))
    elif k == "webhook":
        from .workflow_delivery import endpoint

        db.execute(
            deliveries.insert().values(
                job=row.id,
                channel=node.arg,
                destination=digest(endpoint(node.arg)),
                state="pending",
                attempt=0,
                due=now(),
            )
        )
    elif k == "tag":
        db.execute(delete(tags).where(tags.c.doc == doc))
        db.execute(tags.insert().values(doc=doc, labels=node.arg))
    elif k in ("move", "archive", "lock"):
        current = db.scalar(select(filing.c.folder).where(filing.c.doc == doc))
        db.execute(delete(filing).where(filing.c.doc == doc))
        db.execute(
            filing.insert().values(
                doc=doc,
                folder=node.arg or current or "",
                locked=k != "move",
                trashed=False,
            )
        )
    elif k == "revoke":
        db.execute(delete(grants).where(grants.c.doc == doc))
        for ticket in db.scalars(
            update(requests)
            .where(
                requests.c.doc == doc,
                requests.c.owner != row.actor,
                requests.c.status.in_(["pending", "approved"]),
            )
            .values(status="invalidated")
            .returning(requests.c.id)
        ):
            record(
                db,
                row.actor,
                "approval.invalidated",
                doc,
                row.version,
                ticket,
                reason="workflow",
            )
    elif k == "isolate":
        analyst = ctx["analyst"]
        security.contain(db, analyst, doc, row.version, "classification")
    elif k in ("index", "vector"):
        db.execute(delete(index).where(index.c.doc == doc))
        db.execute(index.insert(), prepared)
    record(db, row.actor, "workflow." + k, doc, row.version, reason=str(row.id))
