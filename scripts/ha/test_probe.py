import contextlib
import io
from pathlib import Path
import runpy
import unittest
from unittest.mock import patch, Mock
from urllib.parse import urlsplit


mod = runpy.run_path(str(Path(__file__).with_name("probe")))


class ProbeTests(unittest.TestCase):
    def setUp(self):
        prefix = "vless://key@entry.test:"
        query = "?security=tls&sni=entry.test&fp=chrome&alpn=h2&type="
        self.tls = urlsplit(prefix + "16905" + query + "tcp")
        self.x = urlsplit(prefix + "443" + query + "xhttp&mode=auto&path=%2Fa")
        self.xm = urlsplit(self.x.geturl() + "&extra=%7B%22xmux%22%3A%7B%22maxConnections%22%3A1%7D%7D")
        self.hy = urlsplit("hysteria2://7:key@entry.test:18443/?sni=entry.test&pinSHA256=pin")

    def read(self, hy):
        return mod["advertised"]([self.tls, self.x, hy], [self.tls, self.xm],
                                 7, "key", "entry.test", "192.0.2.1", "pin")

    def test_published_mode_and_balance_pool(self):
        hy, tls, x, xm = self.read(self.hy)
        self.assertEqual(hy, ("entry.test", 18443))
        self.assertEqual(tls[1], 16905)
        self.assertEqual(x[2]["xhttpSettings"], {"path": "/a", "mode": "auto"})
        self.assertEqual(xm[2]["xhttpSettings"]["extra"]["xmux"]["maxConnections"], 1)

    def test_wrong_port_and_identity(self):
        check = mod["check_hysteria_port"]
        self.assertTrue(check(18443, 8443, 18443))
        self.assertFalse(check(8443, 8443, 18443))
        self.assertFalse(check(8443, 8443, 8443))
        for value in ("entry.test", "key", "pinSHA256=pin"):
            with self.assertRaises(ValueError):
                self.read(urlsplit(self.hy.geturl().replace(value, "other")))

    def test_independent_results_for_two_listeners(self):
        success = [Mock(returncode=0, stdout=s) for s in ("200 65536 0.1 0.2", "204 0 0.1 0.1")]
        failed = [Mock(returncode=28, stdout="000 0 0 9")] * 2
        for old, new in [(success, failed), (failed, success)]:
            with patch.object(mod["socket"], "create_connection"), \
                    patch.object(mod["sp"], "run", side_effect=old+new), \
                    contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(mod["probe"](("hy2-legacy", 1)), old == success)
                self.assertEqual(mod["probe"](("hy2-cascade", 2)), new == success)
