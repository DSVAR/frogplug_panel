import gzip
import importlib.util
import json
import pathlib
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('metrics', pathlib.Path(__file__).with_name('cascade-metrics.py'))
metrics = importlib.util.module_from_spec(spec)
spec.loader.exec_module(metrics)


class MetricsTests(unittest.TestCase):
    def test_keep_diagnostic_counters_only(self):
        counters = {'TcpExt': {'TCPTimeouts': 5, 'TCPRcvQDrop': 3, 'Unrelated': 9},
                    'IpExt': {'InCsumErrors': 2, 'Other': 8}, 'MPTcpExt': {'Other': 4}}
        selected = metrics.relevant_netstat(counters)
        self.assertEqual(selected, {'TcpExt': {'TCPTimeouts': 5, 'TCPRcvQDrop': 3}, 'IpExt': {'InCsumErrors': 2}})
        self.assertIn('Unrelated', counters['TcpExt'])

    def test_socket_identity_and_empty(self):
        row = metrics.socket_records('0 12 78.17.98.73:12345 45.147.227.177:22 sk:abcd bbr rtt:44/2 bytes_retrans:12')[0]
        self.assertEqual(row['socket_cookie'], 'abcd')
        self.assertEqual(row['peer'], '45.147.227.177:22')
        self.assertEqual(metrics.socket_records(None), [])

    def test_gzip_append(self):
        with tempfile.TemporaryDirectory() as name:
            root = pathlib.Path(name)
            metrics.append_record(root, {'n': 1}, 1797248400)
            metrics.append_record(root, {'n': 2}, 1797248410)
            with gzip.open(next(root.iterdir()), 'rt') as stream:
                self.assertEqual([json.loads(s)['n'] for s in stream], [1, 2])

    def test_age_size_and_unrelated_preserved(self):
        with tempfile.TemporaryDirectory() as name:
            root = pathlib.Path(name)
            unrelated = root / 'keep.txt'; unrelated.write_text('keep')
            old = root / 'metrics-20261210T1000Z.jsonl.gz'; old.write_bytes(b'old')
            older = root / 'metrics-20261214T1000Z.jsonl.gz'; older.write_bytes(b'12345')
            recent = root / 'metrics-20261214T1100Z.jsonl.gz'; recent.write_bytes(b'12345')
            metrics.prune(root, 1797248400, max_bytes=5)
            self.assertFalse(old.exists())
            self.assertFalse(older.exists())
            self.assertTrue(recent.exists())
            self.assertEqual(unrelated.read_text(), 'keep')

    def test_symlink_not_removed(self):
        with tempfile.TemporaryDirectory() as name:
            root = pathlib.Path(name)
            target = root / 'keep'; target.write_text('keep')
            link = root / 'metrics-20200101T0000Z.jsonl.gz'; link.symlink_to(target)
            metrics.prune(root, 1797248400, max_bytes=0)
            self.assertTrue(link.is_symlink())
            self.assertEqual(target.read_text(), 'keep')


if __name__ == '__main__':
    unittest.main()
