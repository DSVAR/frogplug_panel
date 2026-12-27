from types import SimpleNamespace
import unittest
from unittest.mock import patch

import hy2_switch as switch


class SwitchTests(unittest.TestCase):
    @patch.object(switch.sp, "run")
    def test_only_new_flows_and_replay_is_safe(self, run):
        run.side_effect = lambda cmd, **kw: SimpleNamespace(returncode=int("-C" in cmd))
        switch.steering(True, True)
        rules = [args[0][0] for args in run.call_args_list if "-I" in args[0][0]]
        self.assertEqual(len(rules), 2)
        for rule, chain in zip(rules, ("OUTPUT", "PREROUTING")):
            self.assertIn(chain, rule)
            self.assertIn("-p udp --dport 18443 -m addrtype --dst-type LOCAL -m conntrack --ctstate NEW",
                          " ".join(rule))
            self.assertEqual(rule[-4:], ["-j", "DNAT", "--to-destination", ":19443"])
        run.reset_mock()
        run.side_effect = lambda *a, **kw: SimpleNamespace(returncode=0)
        switch.steering(True, True)
        self.assertEqual(run.call_count, 2)
        self.assertTrue(all("-C" in args[0][0] for args in run.call_args_list))

    @patch.object(switch.sp, "run")
    def test_drain_removes_only_managed_nat_rules(self, run):
        run.return_value.returncode = 0
        with patch.object(switch.sys, "argv", ["hy2_switch.py", "drain"]):
            switch.main()
        commands = [args[0][0] for args in run.call_args_list]
        self.assertEqual(len(commands), 4)
        self.assertEqual(sum("-D" in cmd for cmd in commands), 2)
        for cmd in commands:
            self.assertIn("nat", cmd)
            self.assertIn("--comment", cmd)
            self.assertNotIn("-F", cmd)

    @patch.object(switch, "rule")
    def test_filters_keep_private_port_private(self, rule):
        switch.filters()
        deny, allow = rule.call_args_list
        self.assertEqual(deny.args[1], "INPUT")
        self.assertIn("! --ctorigdstport 18443 -j DROP", " ".join(deny.args[3]))
        self.assertEqual(allow.args[1], "ufw-user-input")
        self.assertIn("--ctorigdstport 18443 -j ACCEPT", " ".join(allow.args[3]))

    @patch.object(switch, "steering")
    @patch.object(switch, "filters")
    @patch.object(switch, "healthy", side_effect=[True, False, False, StopIteration])
    @patch.object(switch.time, "sleep")
    def test_withdraw_both_rules_after_two_failures(self, sleep, healthy, filters, steer):
        with patch.object(switch.sys, "argv", ["hy2_switch.py"]), patch.object(switch.Path, "exists", return_value=True):
            with self.assertRaises(StopIteration):
                switch.main()
        filters.assert_called_once_with()
        self.assertEqual([c.args for c in steer.call_args_list], [(True, True), (False, False)])
