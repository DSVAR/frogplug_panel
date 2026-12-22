"""Read-only comparison frames for one exit. Run under frogplug-cascade on MAIN.
No SSH keys, payloads, user addresses or process IDs are emitted.
Active and total come from observed local sockets, not the live pool's internal state.
"""
import contextlib
import io
import json
import os
import re
import runpy
import subprocess
import sys
import time

if os.geteuid() == 0:
    raise SystemExit("Use the unprivileged cascade service account")
node, frames = map(int, sys.argv[1:])
if node not in (3, 4) or not 2 <= frames <= 300:
    raise SystemExit("Expected node 3 or 4 and 2..300 frames")
root = "/usr/local/lib/frogplug/"
policy = runpy.run_path(root + "ha16.py")
ports = runpy.run_path(root + "cascade_dashboard.py")["PORTS"][node]
channels = {}
seen = 0


def ss(*args):
    return subprocess.check_output(["ss", *args], text=True, timeout=3).splitlines()


def owner(line):
    m = re.search(r'"ssh",pid=(\d+),', line)
    return int(m[1]) if m else None


for tick in range(frames):
    start = time.monotonic()
    owners = {}
    for line in ss("-Hltnp", "src 127.0.0.1"):
        port = int(line.split()[3].rsplit(":", 1)[1])
        if port in ports and owner(line):
            owners[port] = owner(line)
    stats = {owner(s): s for s in ss("-HtinOp", "state", "established", "dport = :22") if owner(s)}
    clients = {port: set() for port in ports}
    for line in ss("-Htnp", "state", "established", "dst 127.0.0.1"):
        fields = line.split()
        port = int(fields[3].rsplit(":", 1)[1])
        if port in clients and '"python3"' in line:
            clients[port].add(fields[2])
    inputs = []
    for port in ports:
        pid = owners.get(port)
        reserve = port == ports[-1]
        old = channels.get(port)
        if old is None or old["pid"] != pid:
            channels[port] = dict(port=port, reserve=reserve, pid=pid, cost=0, total=0,
                                  generation=tick+1, clients=set())
        c = channels[port]
        c.update(ready=pid is not None, active=len(clients[port]),
                 total=c["total"] + len(clients[port] - c["clients"]), clients=clients[port])
        sample = None
        if not reserve and pid in stats:
            line = stats[pid]
            v = dict(re.findall(r'\b(rtt|bytes_sent|bytes_received|bytes_retrans|backoff):([\d.]+)', line))
            sample = dict(Rtt=float(v.get("rtt", 0)), Sent=int(v.get("bytes_sent", 0)),
                          Received=int(v.get("bytes_received", 0)), Retrans=int(v.get("bytes_retrans", 0)),
                          Backoff=int(v.get("backoff", 0)))
            seen += int(sample["Rtt"] > 0)
            with contextlib.redirect_stdout(io.StringIO()):
                policy["sample"](c, line, start)
        inputs.append(dict(Port=port, Reserve=reserve, Generation=c["generation"], Ready=c["ready"],
                           Active=c["active"], Total=c["total"], Success=None, Sample=sample))
    order = [c["port"] for c in policy["rank"](channels.values(), start)]
    print(json.dumps(dict(Time=start, Channels=inputs, Expected=order)), flush=True)
    if tick + 1 < frames:
        time.sleep(max(0, start + 2 - time.monotonic()))
print(f"node={node} valid_samples={seen}/{frames*(len(ports)-1)} listeners={len(owners)}", file=sys.stderr)
if seen < frames:
    raise SystemExit("Insufficient data")
