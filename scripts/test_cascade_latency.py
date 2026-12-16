import pathlib
import runpy
import unittest

HERE = pathlib.Path(__file__).parent
MODULE = runpy.run_path(str(HERE / 'cascade-latency.py'))
EXIT = '''Port 22
PermitRootLogin prohibit-password
# FrogPlug restricted cascade account
Match User frogplug-cascade
    AllowTcpForwarding local
    PermitOpen 127.0.0.1:443
    PermitListen none
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    PermitTTY no
    X11Forwarding no
    AllowAgentForwarding no
    ForceCommand /usr/sbin/nologin
'''
UNIT = '''[Service]
User=frogplug-cascade
ExecStart=/usr/bin/ssh -NT -L 127.0.0.1:31343:127.0.0.1:443 -o StrictHostKeyChecking=yes frogplug-cascade@45.147.227.177
Restart=always
RestartSec=3
'''

class MigrationTests(unittest.TestCase):
    def test_exit_changes_only_forced_command(self):
        after = MODULE['exit_config'](EXIT)
        self.assertEqual(after.replace('/usr/bin/sleep infinity', '/usr/sbin/nologin'), EXIT)

    def test_exit_preserves_forwarding_boundary(self):
        after = MODULE['exit_config'](EXIT)
        for line in ('PermitOpen 127.0.0.1:443', 'PermitListen none', 'PermitTTY no',
                     'PasswordAuthentication no', 'AllowTcpForwarding local',
                     'KbdInteractiveAuthentication no', 'X11Forwarding no',
                     'AllowAgentForwarding no', 'PermitRootLogin prohibit-password'):
            self.assertIn(line, after)

    def test_exit_rejects_another_match_block(self):
        with self.assertRaises(AssertionError):
            MODULE['exit_config'](EXIT + 'Match User someone-else\n')

    def test_exit_rejects_missing_marker(self):
        with self.assertRaises(AssertionError):
            MODULE['exit_config'](EXIT.replace('# FrogPlug restricted cascade account', '# changed'))

    def test_exit_rejects_unexpected_forced_command(self):
        with self.assertRaises(AssertionError):
            MODULE['exit_config'](EXIT.replace('/usr/sbin/nologin', '/bin/sh'))

    def test_unit_requests_inert_session_without_pty(self):
        after = MODULE['unit_config'](UNIT)
        self.assertIn('/usr/bin/ssh -T -L ', after)
        self.assertIn('@45.147.227.177 frogplug-cascade-hold\n', after)
        self.assertNotIn(' -NT ', after)

    def test_unit_preserves_forward_host_keys_and_restart(self):
        after = MODULE['unit_config'](UNIT)
        self.assertEqual(after.replace('/usr/bin/ssh -T -L ', '/usr/bin/ssh -NT -L ')
                         .replace(' frogplug-cascade-hold\n', '\n'), UNIT)

    def test_unit_rejects_unknown_start_command(self):
        with self.assertRaises(AssertionError):
            MODULE['unit_config'](UNIT.replace('/usr/bin/ssh', '/custom/ssh'))

    def test_scripts_parse(self):
        for name in ('cascade-ssh.py', 'cascade-latency.py'):
            compile((HERE / name).read_text(), name, 'exec')

if __name__ == '__main__':
    unittest.main()
