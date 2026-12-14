import hashlib
import json
import sqlite3
from datetime import datetime, timezone
from pathlib import Path

from .flow import DEFAULT, execute
from .ingest import parse

ROOT = Path(__file__).resolve().parents[1]


def now():
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def connect(path):
    db = sqlite3.connect(path, timeout=10)
    db.row_factory = sqlite3.Row
    db.execute("PRAGMA foreign_keys=ON")
    return db


def initialize(path):
    db = connect(path)
    with db:
        db.executescript("""
        CREATE TABLE IF NOT EXISTS cases(id INTEGER PRIMARY KEY, title TEXT, created TEXT);
        CREATE TABLE IF NOT EXISTS sources(id INTEGER PRIMARY KEY, cid INTEGER REFERENCES cases,
            name TEXT, digest TEXT, data BLOB, created TEXT, count INTEGER, skipped INTEGER, UNIQUE(cid,digest));
        CREATE TABLE IF NOT EXISTS events(id INTEGER PRIMARY KEY, sid INTEGER REFERENCES sources, body TEXT);
        CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, eid INTEGER REFERENCES events,
            created TEXT, note TEXT);
        CREATE TABLE IF NOT EXISTS runs(id INTEGER PRIMARY KEY, cid INTEGER REFERENCES cases, created TEXT,
            graph TEXT, result TEXT, sources TEXT);
        CREATE INDEX IF NOT EXISTS event_source ON events(sid);
        """)
        if not db.execute("select 1 from cases").fetchone():
            cid = create(db, "薪資表異動調查 · 模擬案件")
            for name in ("security.xml", "files.csv", "sync.jsonl"):
                ingest(db, cid, name, (ROOT / "examples" / name).read_bytes())
            run(db, cid, DEFAULT)
    db.close()


def text(value, size):
    if (
        not isinstance(value, str)
        or not value.strip()
        or len(value) > size
        or any(0xD800 <= ord(c) <= 0xDFFF for c in value)
    ):
        raise ValueError(f"請輸入 1 至 {size} 字")
    return value.strip()


def create(db, title):
    return db.execute(
        "insert into cases(title,created) values(?,?)", (text(title, 100), now())
    ).lastrowid


def ingest(db, cid, name, data):
    name = text(name, 160)
    rows, skipped = parse(name, data)
    digest = hashlib.sha256(data).hexdigest()
    if db.execute(
        "select 1 from sources where cid=? and digest=?", (cid, digest)
    ).fetchone():
        raise ValueError("此案件已有相同內容，未重複匯入")
    total = db.execute(
        "select coalesce(sum(count),0) from sources where cid=?", (cid,)
    ).fetchone()[0]
    if total + len(rows) > 10000:
        raise ValueError("每案最多 10,000 筆事件")
    sid = db.execute(
        "insert into sources(cid,name,digest,data,created,count,skipped) values(?,?,?,?,?,?,?)",
        (cid, name, digest, data, now(), len(rows), skipped),
    ).lastrowid
    db.executemany(
        "insert into events(sid,body) values(?,?)",
        ((sid, json.dumps(row)) for row in rows),
    )
    return {"digest": digest, "count": len(rows), "skipped": skipped}


def events(db, cid):
    rows = db.execute(
        """select e.id,e.sid,e.body,s.name from events e join sources s
                        on e.sid=s.id where s.cid=? order by e.id""",
        (cid,),
    )
    return sorted(
        [
            dict(json.loads(r["body"]), id=r["id"], sid=r["sid"], source_name=r["name"])
            for r in rows
        ],
        key=lambda e: e["at"],
    )


def note(db, cid, eid, value):
    if not db.execute(
        "select 1 from events e join sources s on e.sid=s.id where s.cid=? and e.id=?",
        (cid, eid),
    ).fetchone():
        raise ValueError("事件不屬於此案")
    db.execute(
        "insert into notes(eid,created,note) values(?,?,?)",
        (eid, now(), text(value, 2000)),
    )


def run(db, cid, nodes):
    result = execute(nodes, events(db, cid))
    sources = [
        r[0]
        for r in db.execute(
            "select digest from sources where cid=? order by id", (cid,)
        )
    ]
    return db.execute(
        "insert into runs(cid,created,graph,result,sources) values(?,?,?,?,?)",
        (cid, now(), json.dumps(nodes), json.dumps(result), json.dumps(sources)),
    ).lastrowid


def snapshot(db, cid):
    def query(sql):
        return [dict(r) for r in db.execute(sql, (cid,))]

    return dict(
        case=query("select * from cases where id=?")[0],
        sources=query(
            "select id,name,digest,created,count,skipped,length(data) bytes from sources where cid=? order by id"
        ),
        events=events(db, cid),
        notes=query("""select n.* from notes n join events e on e.id=n.eid join sources s on e.sid=s.id
                            where s.cid=? order by n.id"""),
        runs=query("select id,created from runs where cid=? order by id desc"),
        template=DEFAULT,
    )


def history(db, cid, rid):
    row = db.execute("select * from runs where cid=? and id=?", (cid, rid)).fetchone()
    if not row:
        raise ValueError("無此流程紀錄")
    return {
        k: json.loads(row[k]) if k in ("graph", "result", "sources") else row[k]
        for k in row.keys()
    }


def verify(db, cid):
    return [
        dict(id=r["id"], ok=hashlib.sha256(r["data"]).hexdigest() == r["digest"])
        for r in db.execute("select id,data,digest from sources where cid=?", (cid,))
    ]
