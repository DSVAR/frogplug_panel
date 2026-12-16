"""Migrate restricted SSH carriers to a forced inert session (OpenSSH TCP_NODELAY).

Exit: prepare-exit, enable-live, rollback-exit.
MAIN: prepare-main NODE_ID, rollback-main NODE_ID.
No Xray/container restart. Existing sockets can be tuned in place after testing;
future service connections request a session whose only allowed command is sleep.
Rollback MAIN units before rollback-exit. Preserve other SSH configuration changes.
"""
import ctypes
import json
import os
import pathlib
import re
import socket
import subprocess
import sys

USER = 'frogplug-cascade'
BACKUP = pathlib.Path('/root/frogplug-cascade-latency-20261213')
MARKER = '# FrogPlug restricted cascade account'

def run(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout

def save_once(path, text):
    if path.exists():
        return path.read_text()
    with path.open('x') as stream:
        stream.write(text)
    path.chmod(0o600)
    return text

def exit_config(before):
    head, sep, block = before.partition(MARKER)
    assert sep and block.count('Match ') == 1 and f'Match User {USER}' in block
    assert 'PermitOpen 127.0.0.1:443' in block
    assert 'PasswordAuthentication no' in block and 'PermitTTY no' in block
    assert block.count('ForceCommand /usr/sbin/nologin') == 1
    return head + sep + block.replace('ForceCommand /usr/sbin/nologin',
                                      'ForceCommand /usr/bin/sleep infinity')

def unit_config(before):
    assert before.count('ExecStart=/usr/bin/ssh -NT -L ') == 1
    lines = before.replace('ExecStart=/usr/bin/ssh -NT -L ', 'ExecStart=/usr/bin/ssh -T -L ').splitlines()
    lines = [line + ' frogplug-cascade-hold' if line.startswith('ExecStart=') else line for line in lines]
    return '\n'.join(lines) + '\n'

def tune_live(value):
    # Only the dedicated account's already-authenticated SSH sockets from MAIN.
    # pidfd_getfd duplicates the descriptor without ptrace or code injection.
    assert sys.platform == 'linux' and os.uname().machine == 'x86_64'
    libc = ctypes.CDLL(None, use_errno=True)
    listing = run('ss', '-tnp', 'sport = :22', 'dst', '78.17.98.73')
    changed = set()
    for line in listing.splitlines()[1:]:
        for pid_text, fd_text in re.findall(r'pid=(\d+),fd=(\d+)', line):
            pid, fd = int(pid_text), int(fd_text)
            command = pathlib.Path(f'/proc/{pid}/cmdline').read_bytes()
            if b'sshd:' not in command or USER.encode() not in command:
                continue
            pidfd = os.pidfd_open(pid)
            try:
                duplicate = libc.syscall(438, pidfd, fd, 0)  # Linux x86_64
                if duplicate < 0:
                    raise OSError(ctypes.get_errno(), 'pidfd_getfd failed')
                with socket.socket(fileno=duplicate) as sock:
                    peer = sock.getpeername()
                    if peer[0] != '78.17.98.73' or peer in changed:
                        continue
                    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, value)
                    assert sock.getsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY) == value
                    changed.add(peer)
                    print('CARRIER_TCP_NODELAY', value, 'peer_port', peer[1], flush=True)
            finally:
                os.close(pidfd)
            break
    if not changed:
        raise RuntimeError('No verified carrier socket found')

def main():
    assert os.geteuid() == 0
    BACKUP.mkdir(mode=0o700, exist_ok=True)
    mode = sys.argv[1]
    if mode in ('prepare-exit', 'rollback-exit'):
        import pwd
        path = pathlib.Path('/etc/ssh/sshd_config')
        account = pwd.getpwnam(USER)
        assert account.pw_dir == '/var/lib/frogplug-cascade'
        key = pathlib.Path(account.pw_dir, '.ssh/authorized_keys').read_text()
        assert 'from="78.17.98.73",restrict,port-forwarding,permitopen="127.0.0.1:443"' in key
        if mode == 'prepare-exit':
            assert account.pw_shell in ('/usr/sbin/nologin', '/bin/sh')
            before = save_once(BACKUP / 'sshd_config.before', path.read_text())
            original_shell = save_once(BACKUP / 'shell.before', account.pw_shell)
        else:
            before = (BACKUP / 'sshd_config.before').read_text()
            original_shell = (BACKUP / 'shell.before').read_text()
        after = exit_config(before)
        assert path.read_text() in (before, after), 'SSH config changed; refusing overwrite'
        target = after if mode == 'prepare-exit' else before
        shell = '/bin/sh' if mode == 'prepare-exit' else original_shell
        previous = path.read_text()
        try:
            path.write_text(target)
            run('/usr/sbin/sshd', '-t')
            effective = run('/usr/sbin/sshd', '-T', '-C', f'user={USER},host=main,addr=78.17.98.73')
            expected = 'forcecommand /usr/bin/sleep infinity' if mode == 'prepare-exit' else 'forcecommand /usr/sbin/nologin'
            assert expected in effective
            for entry in ('permitopen 127.0.0.1:443', 'permitlisten none',
                          'allowtcpforwarding local', 'passwordauthentication no',
                          'kbdinteractiveauthentication no', 'permittty no',
                          'x11forwarding no', 'allowagentforwarding no'):
                assert entry in effective, entry
            run('usermod', '-s', shell, USER)
            run('systemctl', 'reload', 'ssh')
        except Exception:
            path.write_text(previous)
            run('usermod', '-s', account.pw_shell, USER)
            run('/usr/sbin/sshd', '-t')
            run('systemctl', 'reload', 'ssh')
            raise
        print('EXIT_SESSION_POLICY', mode, 'forced-command-only; forwarding remains loopback443')
        if mode == 'rollback-exit':
            tune_live(0)
    elif mode in ('prepare-main', 'rollback-main'):
        node = int(sys.argv[2]); assert node in (3, 4)
        path = pathlib.Path(f'/etc/systemd/system/frogplug-cascade-{node}.service')
        backup = BACKUP / path.name
        before = save_once(backup, path.read_text()) if mode == 'prepare-main' else backup.read_text()
        after = unit_config(before)
        assert path.read_text() in (before, after), 'Unit changed; refusing overwrite'
        path.write_text(after if mode == 'prepare-main' else before)
        try:
            run('systemd-analyze', 'verify', str(path))
            run('systemctl', 'daemon-reload')
        except Exception:
            path.write_text(before)
            run('systemctl', 'daemon-reload')
            raise
        print('MAIN_UNIT_PREPARED', node, 'no service restart')
    elif mode == 'enable-live':
        tune_live(1)
    else:
        raise ValueError('Unknown mode')

if __name__ == '__main__':
    main()
