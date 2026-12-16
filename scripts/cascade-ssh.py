"""Restricted SSH carrier for the existing authenticated VLESS cascade.

Run via trusted root SSH, stdin: prepare (MAIN); authorize PUBLIC_KEY (Exit);
connect NODE_ID IP HOST_ED25519_KEY (MAIN). Starts but does not enable the unit.
Only after end-to-end validation: systemctl enable frogplug-cascade-NODE_ID.
No root SSH keys, passwords, arbitrary commands, remote forwarding or public listeners.
The forced sleep session enables OpenSSH TCP_NODELAY for forwarded traffic.
Existing -N installations: migrate with cascade-latency.py before using this version.
"""
import base64
import ipaddress
import os
import pathlib
import pwd
import shutil
import subprocess
import sys

USER = 'frogplug-cascade'
ROOT = pathlib.Path('/var/lib/frogplug-cascade')


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def account(shell='/usr/sbin/nologin'):
    try:
        info = pwd.getpwnam(USER)
    except KeyError:
        run('useradd', '--system', '--create-home', '--home-dir', str(ROOT),
            '--shell', shell, USER)
        info = pwd.getpwnam(USER)
    assert info.pw_dir == str(ROOT) and info.pw_shell == shell, 'Use cascade-latency.py to migrate existing accounts'
    return info


def save(path, content, info=None):
    if path.exists():
        if path.read_text() != content:
            raise RuntimeError(f'Refusing to overwrite {path}')
        return
    with os.fdopen(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600 if info else 0o644), 'w') as stream:
        stream.write(content)
    if info:
        os.chown(path, info.pw_uid, info.pw_gid)


def public(value):
    if len(base64.b64decode(value, validate=True)) != 51:
        raise ValueError('Expected ed25519 SSH public key')
    return value


mode = sys.argv[1]
info = account('/bin/sh' if mode == 'authorize' else '/usr/sbin/nologin')
if mode == 'prepare':
    key = ROOT / 'id_ed25519'
    if not key.exists():
        run('ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', USER, '-f', str(key))
        os.chown(key, info.pw_uid, info.pw_gid)
    print(key.with_suffix('.pub').read_text().strip())
elif mode == 'authorize':
    key = public(sys.argv[2])
    folder = ROOT / '.ssh'
    folder.mkdir(mode=0o700, exist_ok=True)
    os.chown(folder, info.pw_uid, info.pw_gid)
    save(folder / 'authorized_keys',
         f'from="78.17.98.73",restrict,port-forwarding,permitopen="127.0.0.1:443" ssh-ed25519 {key} {USER}\n', info)
    ssh_config = pathlib.Path('/etc/ssh/sshd_config')
    marker = '# FrogPlug restricted cascade account'
    existing = ssh_config.read_text()
    if marker not in existing:
        backup = ssh_config.with_name('sshd_config.before-fpcascade')
        if backup.exists():
            raise RuntimeError('SSH backup already exists; inspect before modifying')
        shutil.copy2(ssh_config, backup)
        ssh_config.write_text(existing + f'''
{marker}
Match User {USER}
    AllowTcpForwarding local
    PermitOpen 127.0.0.1:443
    PermitListen none
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    PermitTTY no
    X11Forwarding no
    AllowAgentForwarding no
    ForceCommand /usr/bin/sleep infinity
''')
        try:
            run('/usr/sbin/sshd', '-t')
            run('systemctl', 'reload', 'ssh')
        except Exception:
            shutil.copy2(backup, ssh_config)
            raise
    print(pathlib.Path('/etc/ssh/ssh_host_ed25519_key.pub').read_text().strip())
elif mode == 'connect':
    node = int(sys.argv[2])
    assert node in (3, 4), 'Explicitly approved Exit ids only'
    ip = str(ipaddress.IPv4Address(sys.argv[3]))
    host_key = public(sys.argv[4])
    port = 31000 + node * 100 + 43
    known = ROOT / f'known_hosts_{node}'
    save(known, f'{ip} ssh-ed25519 {host_key}\n', info)
    name = f'frogplug-cascade-{node}.service'
    save(pathlib.Path('/etc/systemd/system') / name, f'''[Unit]
Description=FrogPlug restricted cascade carrier to node {node}
After=network-online.target
Wants=network-online.target
StartLimitIntervalSec=0

[Service]
User={USER}
ExecStart=/usr/bin/ssh -T -L 127.0.0.1:{port}:127.0.0.1:443 -i {ROOT}/id_ed25519 -o IdentitiesOnly=yes -o BatchMode=yes -o ExitOnForwardFailure=yes -o ConnectTimeout=10 -o ServerAliveInterval=10 -o ServerAliveCountMax=2 -o StrictHostKeyChecking=yes -o UserKnownHostsFile={known} -o GlobalKnownHostsFile=/dev/null -o UpdateHostKeys=no -o IPQoS=none {USER}@{ip} frogplug-cascade-hold
Restart=always
RestartSec=3
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX

[Install]
WantedBy=multi-user.target
''')
    run('systemctl', 'daemon-reload')
    run('systemctl', 'start', name)
    print(f'{name} started for testing: 127.0.0.1:{port}; NOT enabled at boot')
else:
    raise ValueError('Unknown mode')
