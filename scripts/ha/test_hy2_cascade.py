import copy
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import hy2_cascade as hy


class CascadeTests(unittest.TestCase):
    def setUp(self):
        self.src = {
            "inbounds": [{"tag": "api", "port": 10808}],
            "outbounds": [{"tag": "direct", "protocol": "freedom"},
                          {"tag": "node-a", "protocol": "vless"},
                          {"tag": "node-b", "protocol": "vless"},
                          {"tag": "block", "protocol": "blackhole"}],
            "routing": {"rules": [
                {"inboundTag": ["api"], "outboundTag": "api"},
                {"ip": ["geoip:private"], "outboundTag": "block"},
                {"user": ["direct1"], "outboundTag": "direct"},
                {"domain": ["domain:example.org"], "outboundTag": "direct"},
                {"inboundTag": ["vless-tls", "vless-xhttp"], "user": ["u1", "u3"],
                 "balancerTag": "balancer-exit-prefer-a"}],
                "balancers": [{"tag": "balancer-exit-prefer-a", "selector": ["node-a"],
                               "fallbackTag": "node-b"}]},
            "burstObservatory": {"subjectSelector": ["node-a"]}}

    def render(self, users=None):
        return hy.build(self.src, {"u1": "1:test"} if users is None else users, 18443, {})

    def test_isolated_listener_and_ordered_rules(self):
        before = copy.deepcopy(self.src)
        doc = self.render()
        self.assertEqual(self.src, before)
        self.assertEqual(len(doc["inbounds"]), 1)
        inbound = doc["inbounds"][0]
        self.assertEqual(inbound["settings"]["clients"], [{"email": "u1", "auth": "1:test"}])
        self.assertEqual(inbound["streamSettings"]["security"], "tls")
        self.assertEqual(doc["outbounds"][0]["protocol"], "blackhole")
        rules = doc["routing"]["rules"]
        self.assertEqual(len(rules), 4)
        self.assertEqual(rules[0]["outboundTag"], "block")
        self.assertEqual(rules[1]["domain"], ["domain:example.org"])
        self.assertEqual(rules[2]["user"], ["u1"])
        self.assertEqual(rules[2]["inboundTag"], [inbound["tag"]])
        self.assertEqual(rules[3]["outboundTag"], "block")

    def test_no_unknown_or_mismatched_identity(self):
        for users in ({}, {"u2": "2:test"}, {"u1": "2:test"}, {"u1": "1:"}):
            with self.assertRaises(ValueError):
                self.render(users)

    def test_no_direct_fallback_or_conditional_only_route(self):
        self.src["routing"]["rules"][-1]["port"] = "443"
        with self.assertRaises(ValueError):
            self.render()
        del self.src["routing"]["rules"][-1]["port"]
        self.src["routing"]["balancers"][0]["fallbackTag"] = "direct"
        with self.assertRaises(ValueError):
            self.render()

    def test_management_is_local_and_stats_enabled(self):
        doc = self.render()
        self.assertEqual(doc["api"]["listen"], "127.0.0.1:10086")
        self.assertEqual(set(doc["api"]["services"]), {"StatsService", "HandlerService", "RoutingService"})
        self.assertTrue(doc["policy"]["levels"]["0"]["statsUserDownlink"])
        self.assertTrue(doc["policy"]["levels"]["0"]["statsUserUplink"])

    def test_user_change_keeps_listener(self):
        first = json.dumps(self.render()).encode()
        second = json.dumps(self.render({"u1":"1:test", "u3":"3:b"})).encode()
        with patch.object(hy, "source_active", return_value=True), \
                patch.object(hy, "Traffic"), patch.object(hy, "ready"), \
                patch.object(hy, "snapshot", side_effect=[first, first, second]), \
                patch.object(hy, "api", side_effect=[b"{}", b"Added 1 user(s)", b'{"count":2}']) as api, \
                patch.object(hy.socket, "socket"), patch.object(hy.subprocess, "Popen") as start, \
                patch.object(hy.time, "sleep", side_effect=[None, None, KeyboardInterrupt]):
            start.return_value.poll.return_value = None
            with self.assertRaises(KeyboardInterrupt):
                hy.supervise(18443)
            self.assertEqual(start.call_count, 1)
            self.assertEqual([c.args[0] for c in api.call_args_list], ["adrules", "adu", "inboundusercount"])
            self.assertEqual(start.return_value.terminate.call_count, 1)  # final cleanup only

    def test_rekey_on_old_cli_and_revocation_order(self):
        with patch.object(hy, "api", side_effect=[
                b"Removed 1 user(s)", b"unsupported inbound type\nAdded 0 user(s)", b'{"count":1}']) as api, \
                patch.object(hy, "add_hysteria_user") as add:
            self.assertTrue(hy.update_users(self.render(), self.render({"u1":"1:next"})))
            self.assertEqual([c.args[0] for c in api.call_args_list], ["rmu", "adu", "inboundusercount"])
            add.assert_called_once_with({"email":"u1", "auth":"1:next"})

    def test_cannot_reuse_wrong_certificate_or_ignore_partial_removal(self):
        cfg = self.render()
        other = self.render()
        other["inbounds"][0]["streamSettings"]["tlsSettings"]["certificates"] = [{"key":["changed"]}]
        with patch.object(hy, "api", return_value=b"Removed 0 user(s)") as api:
            self.assertFalse(hy.update_users(cfg, other))
            api.assert_not_called()
            with self.assertRaises(RuntimeError):
                hy.update_users(cfg, self.render({"u1":"1:new"}))
            self.assertEqual(api.call_count, 1)

    def test_retired_sessions_never_match_reinstated_user(self):
        state = hy.Identities()
        original = state.materialize(self.render({"u1":"1:a", "u3":"3:b"}))
        removed = state.materialize(self.render({"u3":"3:b"}))
        self.assertEqual(removed["routing"]["rules"][0]["user"], ["u1"])
        restored = state.materialize(self.render({"u1":"1:a", "u3":"3:b"}))
        self.assertIn("u1", hy.clients(original))
        self.assertNotIn("u1", hy.clients(restored))
        self.assertIn("u3", hy.clients(restored))
        self.assertEqual(restored["routing"]["rules"][0]["outboundTag"], "block")
        route = next(r for r in restored["routing"]["rules"] if "balancerTag" in r)
        self.assertEqual(set(route["user"]), set(hy.clients(restored)))
        self.assertEqual(restored, state.materialize(self.render({"u1":"1:a", "u3":"3:b"})))

    def test_rotated_identity_is_accounted_under_original_user(self):
        sample = json.dumps({"stat": [
            {"name":"user>>>u1>>>traffic>>>uplink","value":70},
            {"name":"user>>>u1-hy-0123456789abcdef>>>traffic>>>uplink","value":40}]}).encode()
        with tempfile.TemporaryDirectory() as tmp, patch.object(hy, "api", return_value=sample):
            traffic = hy.Traffic(Path(tmp) / "traffic.json")
            traffic.sample()
            traffic.sample()
            self.assertEqual(traffic.users, {"u1":{"Up":110,"Down":0}})

    def test_non_reset_ledger_is_monotone_and_atomic(self):
        def stats(up, down):
            return json.dumps({"stat":[
                {"name":"user>>>u1>>>traffic>>>uplink", "value":str(up)},
                {"name":"user>>>u1>>>traffic>>>downlink", "value":down},
                {"name":"user>>>node3>>>traffic>>>downlink", "value":1024}]}).encode()

        with tempfile.TemporaryDirectory() as tmp, patch.object(hy, "api", side_effect=[
                stats(10,100), stats(10,100), stats(20,150), stats(30,180), stats(5,20)]) as api:
            path = Path(tmp) / "traffic.json"
            initial = hy.Traffic(path)
            initial.sample()
            initial.sample()
            self.assertEqual(initial.users, {"u1":{"Up":10,"Down":100}})
            with patch.object(hy.os, "replace", side_effect=OSError):
                initial.collect()
            self.assertEqual(hy.Traffic(path).users, initial.users)
            initial.sample()
            restarted = hy.Traffic(path)
            restarted.sample()
            self.assertEqual(initial.epoch, restarted.epoch)
            self.assertEqual(restarted.users, {"u1":{"Up":35,"Down":200}})
            self.assertEqual(list(Path(tmp).iterdir()), [path])
            self.assertTrue(all("-reset" not in c.args for c in api.call_args_list))


if __name__ == "__main__":
    unittest.main()
