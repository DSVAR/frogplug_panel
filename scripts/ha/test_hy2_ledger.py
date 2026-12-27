import datetime as dt
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest

import hy2_ledger as ledger


class LedgerTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.executescript("""
        CREATE TABLE Nodes (Id INTEGER PRIMARY KEY, LastSeenAt);
        INSERT INTO Nodes VALUES (1,'2026-12-27 20:38:35.0000000');
        CREATE TABLE ClientUsers (Id INTEGER PRIMARY KEY,Name,UsedUploadBytes,UsedDownloadBytes,LastActivityAt);
        INSERT INTO ClientUsers VALUES (12,'fp-health',20,30,NULL),(2,'regular',300,450,NULL);
        CREATE TABLE Settings (Key TEXT PRIMARY KEY,Value TEXT);
        CREATE TABLE UserTrafficDaily (UserId,Date,UpBytes,DownBytes,UNIQUE(UserId,Date));
        CREATE TABLE NodeTrafficDaily (NodeId,Date,UpBytes,DownBytes,UNIQUE(NodeId,Date));
        CREATE TABLE TrafficHourly (Date TEXT PRIMARY KEY,UpBytes,DownBytes);
        """)
        self.now = dt.datetime(2026, 12, 27, 20, 38, 48)
        self.epoch = "a"*32
        self.records = {12: (3, 5), 2: (17, 100), 99: (9, 9)}

    def apply(self, **kw):
        return ledger.import_once(self.db, (self.epoch, self.records), self.now, **kw)

    def test_scoped_import_then_full_replay(self):
        self.assertEqual(self.apply(service_only=True), (1, 3, 5))
        self.assertEqual(self.apply(), (1, 17, 100))
        self.assertEqual(self.apply(), (0, 0, 0))
        self.records[2] = (22, 111)
        self.assertEqual(self.apply(), (1, 5, 11))
        self.assertEqual(self.db.execute("SELECT UsedUploadBytes,UsedDownloadBytes FROM ClientUsers "
                                         "WHERE Id=2").fetchone(), (322, 561))
        for table in ("UserTrafficDaily", "TrafficHourly", "NodeTrafficDaily"):
            self.assertEqual(self.db.execute(f"SELECT sum(UpBytes),sum(DownBytes) FROM {table}").fetchone(),
                             (25, 116))
        key = f"Hy2Traffic:1:{self.epoch}:u2"
        self.assertEqual(self.db.execute("SELECT Value FROM Settings WHERE Key=?", (key,)).fetchone(),
                         ("22,111",))

    def test_stale_snapshot_rolls_back_whole_batch(self):
        self.apply()
        self.records.update({12: (7, 9), 2: (16, 200)})
        with self.assertRaises(ValueError):
            self.apply()
        self.records[2] = (17, 100)
        self.assertEqual(self.apply(), (1, 4, 4))

    def test_snapshot_after_epoch_change(self):
        self.apply()
        self.epoch = "b"*32
        self.records = {2: (1, 3)}
        self.assertEqual(self.apply(), (1, 1, 3))
        self.assertEqual(self.apply(), (0, 0, 0))

    def test_outside_poll_window(self):
        for second in (36, 68):
            self.now = dt.datetime(2026, 12, 27, 20, 38) + dt.timedelta(seconds=second)
            self.assertIsNone(self.apply())
        self.assertFalse(self.db.in_transaction)
        self.assertEqual(self.db.execute("SELECT count(*) FROM Settings").fetchone(), (0,))

    def test_malformed_record_rejected(self):
        with tempfile.TemporaryDirectory() as td:
            p = Path(td)/"test.json"
            for name, val in (("u01", 3), ("u0", 3), ("u2", False), ("u2", -1), ("u2", 2**60)):
                p.write_text(json.dumps({"Epoch": self.epoch, "Users": {name: {"Up": val, "Down": 1}}}))
                with self.assertRaises(ValueError):
                    ledger.read_ledger(p)
