#!/usr/bin/env python3
"""Read-only cascade telemetry. Never captures packets or changes socket options."""
import argparse
import datetime as dt
import gzip
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import threading
import time

TARGETS = {
    'main': ('eth0', [('nd', 'dst 45.147.227.177 and dport = :22'),
                       ('de', 'dst 152.234.194.239 and dport = :22')]),
    'nd': ('ens192', [('main', 'dst 78.17.98.73 and sport = :22')]),
}
NAME = re.compile(r'^metrics-(\d{8}T\d{4}Z)\.jsonl\.gz$')
STOP = threading.Event()
TCP_EXT = set('''TCPTimeouts TCPSynRetrans TCPFastRetrans TCPSlowStartRetrans
TCPLostRetransmit TCPRetransFail TCPLossProbes TCPLossProbeRecovery TCPSackRecovery
TCPSACKReorder TCPRenoReorder TCPTSReorder TCPDSACKRecv TCPDSACKOfoRecv
TCPDSACKOldSent TCPDSACKOfoSent TCPDSACKIgnoredOld TCPDSACKIgnoredNoUndo
TCPOFOQueue TCPOFODrop TCPOFOMerge TCPBacklogDrop TCPRcvQDrop TCPRcvCollapsed
TCPMemoryPressures TCPMemoryPressuresChrono TCPWqueueTooBig TCPSpuriousRTOs
TCPSpuriousRtxHostQueues TCPAbortOnMemory TCPAbortOnTimeout TCPAbortOnClose
TCPAbortOnData TCPAbortFailed ListenDrops ListenOverflows TCPZeroWindowDrop
TCPToZeroWindowAdv TCPFromZeroWindowAdv TCPWantZeroWindowAdv TCPDelivered
TCPDeliveredCE TCPOrigDataSent TCPACKSkippedChallenge TCPSackShiftFallback'''.split())


def relevant_netstat(counters):
    return {'TcpExt': {k: v for k, v in counters.get('TcpExt', {}).items() if k in TCP_EXT},
            'IpExt': {k: v for k, v in counters.get('IpExt', {}).items()
                      if k in ('InNoRoutes', 'InTruncatedPkts', 'InCsumErrors', 'InOctets', 'OutOctets')}}


def command(args, errors, timeout=2):
    try:
        p = subprocess.run(args, capture_output=True, text=True, timeout=timeout)
        if p.returncode:
            errors.append({'command': args[0], 'exit': p.returncode,
                           'error': p.stderr.strip()[:300]})
            return None
        return p.stdout[:131072]
    except (OSError, subprocess.TimeoutExpired) as exc:
        errors.append({'command': args[0], 'error': str(exc)[:300]})
        return None


def json_command(args, errors):
    raw = command(args, errors)
    if raw is None:
        return None
    try:
        return json.loads(raw)
    except ValueError:
        errors.append({'command': args[0], 'error': 'invalid JSON'})
        return None


def proc_counters(path):
    lines = Path(path).read_text().splitlines()
    result = {}
    for head, values in zip(lines[0::2], lines[1::2]):
        h, v = head.split(), values.split()
        if h[0] == v[0] and len(h) == len(v):
            result[h[0].rstrip(':')] = dict(zip(h[1:], map(int, v[1:])))
    return result


def socket_records(raw):
    result = []
    for line in (raw or '').splitlines():
        fields = line.split()
        if len(fields) < 4:
            continue
        cookie = re.search(r'\bsk:(\S+)', line)
        # ss -HtinOe: queues, endpoints, cookie and TCP_INFO/BBR counters;
        # no processes, application payload, domains or user destinations.
        result.append({'local': fields[2], 'peer': fields[3],
                       'socket_cookie': cookie.group(1) if cookie else None,
                       'ss': line})
    return result


def prune(directory, now, max_bytes=64 * 1024 * 1024):
    entries = []
    cutoff = now - 48 * 3600
    for p in directory.iterdir():
        match = NAME.fullmatch(p.name)
        if not match or p.is_symlink() or not p.is_file():
            continue
        stamp = dt.datetime.strptime(match[1], '%Y%m%dT%H%MZ').replace(
            tzinfo=dt.timezone.utc).timestamp()
        # Ten-minute buckets; oldest bucket expires at its start + 48 h.
        if stamp <= cutoff:
            p.unlink()
        else:
            entries.append((stamp, p, p.stat().st_size))
    total = sum(size for _, _, size in entries)
    for _, p, size in sorted(entries):
        if total <= max_bytes:
            break
        p.unlink()
        total -= size


def append_record(directory, record, now):
    prune(directory, now)
    bucket = dt.datetime.fromtimestamp(int(now // 600) * 600, dt.timezone.utc)
    path = directory / ('metrics-' + bucket.strftime('%Y%m%dT%H%MZ') + '.jsonl.gz')
    data = (json.dumps(record, separators=(',', ':')) + '\n').encode()
    if len(data) > 262144:
        raise ValueError('record exceeds 256 KiB safety limit')
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, 'ab') as stream:
        stream.write(gzip.compress(data, compresslevel=3, mtime=0))
    prune(directory, now)


def snapshot(role, boot_id, slow):
    started = time.monotonic()
    now = time.time()
    iface, targets = TARGETS[role]
    errors = []
    row = {'schema': 1, 'role': role, 'boot_id': boot_id,
           'utc': dt.datetime.fromtimestamp(now, dt.timezone.utc).isoformat(),
           'unix_s': now, 'monotonic_s': started, 'tcp': {}, 'errors': errors}
    for label, filt in targets:
        row['tcp'][label] = socket_records(command(
            ['ss', '-HtinOe', 'state', 'established', '( ' + filt + ' )'], errors))
    row['interface'] = {'name': iface, 'counters': {}}
    for p in sorted(Path('/sys/class/net', iface, 'statistics').iterdir()):
        row['interface']['counters'][p.name] = int(p.read_text())
    row['qdisc'] = json_command(['tc', '-s', '-j', 'qdisc', 'show', 'dev', iface], errors)
    row['snmp'] = {k: v for k, v in proc_counters('/proc/net/snmp').items() if k in ('Ip', 'Tcp', 'Udp')}
    row['netstat'] = relevant_netstat(proc_counters('/proc/net/netstat'))
    row['cpu_ticks'] = list(map(int, Path('/proc/stat').read_text().splitlines()[0].split()[1:]))
    row['loadavg'] = Path('/proc/loadavg').read_text().split()[:3]
    row['memory_kib'] = {k.rstrip(':'): int(v.split()[0]) for k, v in
                         (line.split(None, 1) for line in Path('/proc/meminfo').read_text().splitlines())
                         if k in ('MemAvailable:', 'MemTotal:', 'SwapFree:', 'SwapTotal:')}
    softnet = [line.split() for line in Path('/proc/net/softnet_stat').read_text().splitlines()]
    row['softnet'] = {name: sum(int(cols[i], 16) for cols in softnet)
                      for i, name in enumerate(('processed', 'dropped', 'time_squeeze'))}
    if slow:
        driver = command(['ethtool', '-S', iface], errors)
        row['driver_counters'] = {k.strip(): int(v.strip()) for k, v in
                                  (line.rsplit(':', 1) for line in (driver or '').splitlines() if ':' in line)
                                  if v.strip().isdigit()}
        row['clock_sync'] = command(['timedatectl', 'show', '-p', 'NTPSynchronized'], errors)
    row['collection_ms'] = round((time.monotonic() - started) * 1000, 1)
    return row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--role', choices=TARGETS, required=True)
    parser.add_argument('--directory', type=Path, default=Path('/var/log/frogplug-cascade-metrics'))
    parser.add_argument('--once', action='store_true', help='read-only snapshot to stdout, no files')
    args = parser.parse_args()
    boot_id = Path('/proc/sys/kernel/random/boot_id').read_text().strip()
    if args.once:
        print(json.dumps(snapshot(args.role, boot_id, True), separators=(',', ':')))
        return
    args.directory.mkdir(mode=0o700, parents=True, exist_ok=True)
    signal.signal(signal.SIGTERM, lambda *_: STOP.set())
    signal.signal(signal.SIGINT, lambda *_: STOP.set())
    iteration = 0
    while not STOP.is_set():
        started = time.monotonic()
        try:
            row = snapshot(args.role, boot_id, iteration % 6 == 0)
            append_record(args.directory, row, time.time())
        except Exception as exc:
            print('metrics collection failed: ' + str(exc), flush=True)
        iteration += 1
        STOP.wait(max(0.1, 10 - (time.monotonic() - started)))


if __name__ == '__main__':
    main()
