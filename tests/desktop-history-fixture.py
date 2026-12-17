"""Create a disposable two-group fixture for the native desktop history test."""

import json
import runpy
import sqlite3
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from uuid import uuid4

root = Path(__file__).resolve().parents[1]
validation = root / "artifacts" / "validation"
data = (validation / f"desktop-history-{uuid4().hex}").resolve()
data.mkdir()
worker_type = runpy.run_path(str(root / "tests/worker-dispatch-recovery.py"))["Worker"]
worker = worker_type("0.2.42", data)
try:
    state = worker.call("workspace.snapshot")["state"]
    group = state["groups"][0]
    worker.call("groups.save", {"name": "历史对照群", "memberIds": group["memberIds"]})
finally:
    worker.close()

started = datetime(2026, 11, 1, tzinfo=timezone.utc)
with sqlite3.connect(data / "data" / "workspace.db") as connection:
    rows = []
    for index in range(1000):
        key = f"history-{index:04d}"
        stamp = (started + timedelta(minutes=index)).isoformat()
        text = f"隔离历史消息 {index:04d} · 按类别和金额核对 CSV 汇总"
        payload = {"id": key, "groupId": group["id"], "createdUtc": stamp, "kind": "User", "content": text}
        rows.append((key, group["id"], stamp, json.dumps(payload)))
    connection.executemany("INSERT INTO Messages(id,groupId,createdUtc,payload) VALUES(?,?,?,?)", rows)

theme = sys.argv[1] if len(sys.argv) > 1 else "Light"
if theme not in ("Light", "Dark"):
    raise ValueError("Expected Light or Dark")
with sqlite3.connect(data / "data" / "workspace.db") as connection:
    stored, = connection.execute("SELECT value FROM Settings WHERE key='settings'").fetchone()
    settings = json.loads(stored)
    settings.update(theme=theme, reduceMotion=True)
    connection.execute("UPDATE Settings SET value=? WHERE key='settings'", (json.dumps(settings),))
print(data)
