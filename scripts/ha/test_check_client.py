import importlib.util
from pathlib import Path
import unittest
from types import SimpleNamespace
from unittest.mock import patch


spec = importlib.util.spec_from_file_location("check_client", Path(__file__).with_name("check-client.py"))
client = importlib.util.module_from_spec(spec)
spec.loader.exec_module(client)
VPN = "network{7} Transports: WIFI|VPN Uids: <{0-9999, 10001-99999}> OwnerUid: 10000 UnderlyingNetworks: [5]"
PACKAGE = "package:app.hiddify.com uid:10000"
ARGS = SimpleNamespace(adb="adb", rounds=1, instagram=False)


class AndroidTests(unittest.TestCase):
    def test_owner_coverage_and_network(self):
        self.assertEqual(client.vpn_identity(VPN, "10000"), ("7", "5", "WIFI|VPN"))
        self.assertFalse(client.vpn_covers_shell(VPN, "1000"))
        self.assertFalse(client.vpn_covers_shell(VPN.replace("0-9999,", "0-1999,"), "10000"))
        self.assertFalse(client.vpn_covers_shell(VPN.replace("[5]", "null"), "10000"))

    def test_drop_request_across_network_change(self):
        for changed in (VPN.replace("[5]", "[6]"), VPN.replace("{7}", "{8}"), ""):
            with patch.object(client.subprocess, "check_output", side_effect=[PACKAGE, VPN, VPN, "body", changed]):
                with self.assertRaisesRegex(SystemExit, "during request"):
                    next(client.android(ARGS))

    def test_metrics_and_partial_download(self):
        for rc in (0, 28):
            replies = [PACKAGE, VPN]
            for code, size, error in [(0, 0, 35), (401, 12, 0), (204, 0, 0), (200, 65536, rc)]:
                replies.extend([VPN, f"\nFP {code} 0 0 0 0 0.5 {size} {error}", VPN])
            with patch.object(client.subprocess, "check_output", side_effect=replies):
                rows = list(client.android(ARGS))
            self.assertEqual(rows[0]["curl_error"], "tls")
            if rc:
                self.assertEqual(rows[-1]["curl_error"], "timeout")
                self.assertNotIn("download_mbps_including_setup", rows[-1])
            else:
                self.assertEqual(rows[-1]["download_mbps_including_setup"], 1.049)

    def test_optional_homepage_discards_body(self):
        args = SimpleNamespace(adb="adb", rounds=1, instagram=True)
        replies = [PACKAGE, VPN] + [VPN, "\nFP 200 0 0 0 0 0.5 100 0", VPN] * 5
        with patch.object(client.subprocess, "check_output", side_effect=replies) as shell:
            row = list(client.android(args))[-1]
        self.assertEqual((row["test"], row["stage"]), ("instagram", "ok"))
        command = shell.call_args_list[-2].args[0][-1]
        self.assertIn("-o /dev/null", command)
        self.assertIn("https://www.instagram.com/", command)


if __name__ == "__main__":
    unittest.main()
