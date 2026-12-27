"""Temporary MAIN-only bridge for a panel predating TrafficStats.Hysteria.

One ledger writer, one importer. Pause the timer before enabling native polling.
The same per-node, per-epoch checkpoint is consumed by NodeMonitor.
"""
import argparse
import datetime as dt
import json
from pathlib import Path
import re
import sqlite3

NODE = 1
LEDGER = Path("/etc/frogplug-node/hysteria/cascade-traffic.json")
DATABASE = Path("/run/fp-hy2-panel/frogplug.db")


def read_ledger(path):
    if path.stat().st_size > 8 * 1024 * 1024:
        raise ValueError("Invalid snapshot size")
    data = json.loads(path.read_bytes())
    epoch, records = data["Epoch"], data["Users"]
    if not re.fullmatch("[0-9a-f]{32}", epoch) or not isinstance(records, dict):
        raise ValueError("Invalid ledger")
    result = {}
    for name, usage in records.items():
        if not re.fullmatch("u[1-9][0-9]{0,9}", name):
            raise ValueError("Invalid name")
        totals = usage["Up"], usage["Down"]
        if not all(type(v) is int and 0 <= v < 2**60 for v in totals):
            raise ValueError("Invalid count")
        result[int(name[1:])] = totals
    return epoch, result


def import_once(db, ledger, now, *, service_only=False, gate=True):
    """Take a short writer lock after a completed panel poll. No pending network I/O."""
    epoch, records = ledger
    totals = [0, 0, 0]
    day = now.strftime("%Y-%m-%d 00:00:00")
    hour = now.strftime("%Y-%m-%d %H:00:00")
    stamp = now.strftime("%Y-%m-%d %H:%M:%S.%f")
    with db:
        db.execute("BEGIN IMMEDIATE")
        seen, = db.execute("SELECT LastSeenAt FROM Nodes WHERE Id=?", (NODE,)).fetchone()
        if gate and not 3 <= (now - dt.datetime.fromisoformat(seen)).total_seconds() <= 32:
            return None
        for uid, (up, down) in records.items():
            user = db.execute("SELECT Name='fp-health', UsedUploadBytes, UsedDownloadBytes "
                              "FROM ClientUsers WHERE Id=?", (uid,)).fetchone()
            if user is None or (service_only and not user[0]):
                continue
            key = f"Hy2Traffic:{NODE}:{epoch}:u{uid}"
            existing = db.execute("SELECT Value FROM Settings WHERE Key=?", (key,)).fetchone()
            prev_up, prev_down = map(int, existing[0].split(",")) if existing else (0, 0)
            if prev_up < 0 or prev_down < 0 or up < prev_up or down < prev_down:
                raise ValueError("Non-monotone ledger")
            du, dd = up - prev_up, down - prev_down
            if not (du or dd):
                continue
            if user[1] + du >= 2**63 or user[2] + dd >= 2**63:
                raise OverflowError()
            db.execute("UPDATE ClientUsers SET UsedUploadBytes=UsedUploadBytes+?,"
                       "UsedDownloadBytes=UsedDownloadBytes+?,"
                       "LastActivityAt=CASE WHEN LastActivityAt IS NULL OR LastActivityAt<? "
                       "THEN ? ELSE LastActivityAt END WHERE Id=?", (du, dd, stamp, stamp, uid))
            db.execute("INSERT INTO UserTrafficDaily (UserId,Date,UpBytes,DownBytes) VALUES (?,?,?,?) "
                       "ON CONFLICT(UserId,Date) DO UPDATE SET UpBytes=UpBytes+excluded.UpBytes,"
                       "DownBytes=DownBytes+excluded.DownBytes", (uid, day, du, dd))
            db.execute("INSERT INTO Settings (Key,Value) VALUES (?,?) "
                       "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", (key, f"{up},{down}"))
            totals[0] += 1
            totals[1] += du
            totals[2] += dd
        if totals[0]:
            db.execute("INSERT INTO NodeTrafficDaily (NodeId,Date,UpBytes,DownBytes) VALUES (?,?,?,?) "
                       "ON CONFLICT(NodeId,Date) DO UPDATE SET UpBytes=UpBytes+excluded.UpBytes,"
                       "DownBytes=DownBytes+excluded.DownBytes", (NODE, day, *totals[1:]))
            db.execute("INSERT INTO TrafficHourly (Date,UpBytes,DownBytes) VALUES (?,?,?) "
                       "ON CONFLICT(Date) DO UPDATE SET UpBytes=UpBytes+excluded.UpBytes,"
                       "DownBytes=DownBytes+excluded.DownBytes", (hour, *totals[1:]))
    return tuple(totals)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--service-only", action="store_true")
    parser.add_argument("--copy-test", action="store_true")
    args = parser.parse_args()
    ledger = read_ledger(LEDGER)
    mode = "ro" if args.copy_test else "rw"
    source = sqlite3.connect(f"file:{DATABASE}?mode={mode}", uri=True, timeout=1)
    db = source
    if args.copy_test:
        db = sqlite3.connect(":memory:")
        source.backup(db)
        source.close()
    db.execute("PRAGMA foreign_keys=ON")
    db.execute("PRAGMA trusted_schema=OFF")
    now = dt.datetime.now(dt.timezone.utc).replace(tzinfo=None)
    if args.copy_test:
        before = db.execute("SELECT sum(UsedUploadBytes),sum(UsedDownloadBytes) FROM ClientUsers").fetchone()
    result = import_once(db, ledger, now, service_only=args.service_only, gate=not args.copy_test)
    if args.copy_test:
        after = db.execute("SELECT sum(UsedUploadBytes),sum(UsedDownloadBytes) FROM ClientUsers").fetchone()
        if (after[0]-before[0], after[1]-before[1]) != result[1:]:
            raise RuntimeError("Counter mismatch")
        if import_once(db, ledger, now, service_only=args.service_only, gate=False) != (0, 0, 0):
            raise RuntimeError("Replay mismatch")
        if db.execute("PRAGMA quick_check").fetchone() != ("ok",):
            raise RuntimeError("Integrity check failed")
        print("Memory copy, totals, integrity and replay verified")
    if result is not None:
        print("Hysteria checkpoint rows=%d up=%d down=%d" % result)
    db.close()


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        raise SystemExit(f"Ledger import failed ({type(error).__name__})") from None
