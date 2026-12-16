"""Provision an isolated inter-node WireGuard link; private keys never leave host.

Run as root, via stdin over SSH. First: prepare NODE_ID. Then: up NODE_ID
PEER_ID:PUBLIC_IP:PUBLIC_KEY ... . No default route, DNS, forwarding or NAT changes.
Only /32 peer addresses are routed. Enable wg-quick@fpcascade after validation.
Rollback: down NODE_ID PEER_ID:PUBLIC_IP:PUBLIC_KEY ... (keeps key/config backups).
"""
import ipaddress
import os
import pathlib
import subprocess
import sys

NAME = 'fpcascade'
PORT = 51820
ROOT = pathlib.Path('/etc/wireguard')


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def address(node):
    node = int(node)
    if not 1 <= node <= 254:
        raise ValueError('Node id out of overlay range')
    return f'10.203.77.{node}'


def firewall(peer_ip, remove=False):
    args = ['ufw'] + (['--force', 'delete'] if remove else [])
    run(*args, 'allow', 'proto', 'udp', 'from', peer_ip, 'to', 'any',
        'port', str(PORT), 'comment', NAME)


mode, node = sys.argv[1:3]
local_ip = address(node)
ROOT.mkdir(mode=0o700, exist_ok=True)
key_path = ROOT / f'{NAME}.key'
config_path = ROOT / f'{NAME}.conf'
if mode == 'prepare':
    if not key_path.exists():
        key = subprocess.check_output(['wg', 'genkey'])
        with os.fdopen(os.open(key_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'wb') as stream:
            stream.write(key)
    public = subprocess.check_output(['wg', 'pubkey'], input=key_path.read_bytes()).decode().strip()
    print(f'node={node} address={local_ip} public_key={public}', flush=True)
    sys.exit(0)

peers = []
for spec in sys.argv[3:]:
    peer_id, peer_ip, public = spec.split(':', 2)
    ipaddress.IPv4Address(peer_ip)
    if len(public) != 44 or any(c.isspace() for c in public):
        raise ValueError('Invalid WireGuard public key')
    peers.append((address(peer_id), peer_ip, public))
assert peers, 'At least one peer required'

if mode == 'down':
    run('systemctl', 'disable', '--now', f'wg-quick@{NAME}')
    # A test started with wg-quick directly is not owned by systemd yet.
    if subprocess.run(['ip', 'link', 'show', NAME], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0:
        run('wg-quick', 'down', NAME)
    for _, peer_ip, _ in peers:
        firewall(peer_ip, remove=True)
    if node != '1':
        run('ufw', '--force', 'delete', 'allow', 'in', 'on', NAME, 'proto', 'tcp',
            'from', '10.203.77.1', 'to', 'any', 'port', '443', 'comment', NAME)
    sys.exit(0)

assert mode == 'up'
if config_path.exists():
    raise RuntimeError('Existing config: inspect before modifying')
lines = ['[Interface]', f'Address = {local_ip}/32', f'ListenPort = {PORT}',
         'MTU = 1380', f'PrivateKey = {key_path.read_text().strip()}']
for overlay, peer_ip, public in peers:
    lines += ['', '[Peer]', f'PublicKey = {public}', f'AllowedIPs = {overlay}/32',
              f'Endpoint = {peer_ip}:{PORT}', 'PersistentKeepalive = 25']
with os.fdopen(os.open(config_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'w') as stream:
    stream.write('\n'.join(lines) + '\n')
for _, peer_ip, _ in peers:
    firewall(peer_ip)
if node != '1':
    run('ufw', 'allow', 'in', 'on', NAME, 'proto', 'tcp', 'from', '10.203.77.1',
        'to', 'any', 'port', '443', 'comment', NAME)
run('wg-quick', 'up', NAME)
print(f'{NAME}: test link up; not enabled at boot until verified', flush=True)
