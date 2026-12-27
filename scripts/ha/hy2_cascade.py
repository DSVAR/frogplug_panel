"""Build a standalone Xray Hysteria2 listener from a FrogPlug entry snapshot.

The resulting document contains private keys. Pass it only to Xray or a
protected credential file. Regenerate on every user or routing change.
"""
import copy
import socket
import tempfile
import json
import os
from pathlib import Path
import re
import subprocess
import time


def build(source, users, port, certificate):
    """users maps existing Xray email u<ID> to enabled Hysteria auth ID:password."""
    if not users or not 1024 <= port <= 65535:
        raise ValueError("Missing users or invalid listener port")
    if any(str(i.get("port")) == str(port) for i in source["inbounds"]):
        raise ValueError("Listener conflicts with an existing inbound")
    routing = copy.deepcopy(source["routing"])
    pools = {p["tag"]: p for p in routing["balancers"]}
    exits = {o["tag"] for o in source["outbounds"] if o["protocol"] == "vless"}
    for pool in pools.values():
        if not pool["selector"] or not set(pool["selector"]) <= exits or pool["fallbackTag"] not in exits | {"block"}:
            raise ValueError("Unexpected exit pool")
    rules = []
    covered = set()
    for rule in routing["rules"]:
        tags = rule.get("inboundTag")
        if tags:
            if "vless-tls" not in tags:
                continue
            rule["inboundTag"] = ["hy2-cascade"]
        if rule.get("user"):
            rule["user"] = sorted(set(rule["user"]) & users.keys())
            if not rule["user"]:
                continue
        pool = rule.get("balancerTag")
        if (tags and pool in pools and pool.startswith("balancer-exit") and
                not any(rule.get(k) for k in ("network", "ip", "domain", "port", "protocol"))):
            covered.update(rule.get("user") or users)
        rules.append(rule)
    if covered != users.keys():
        raise ValueError("Missing default exit for Hysteria user")
    rules.append({"type": "field", "inboundTag": ["hy2-cascade"], "outboundTag": "block"})
    routing["rules"] = rules
    clients = []
    for email, auth in users.items():
        if not re.fullmatch(r"u[0-9]+", email) or not auth.startswith(email[1:] + ":") or not auth.partition(":")[2]:
            raise ValueError("Invalid user binding")
        clients.append({"auth": auth, "email": email})
    inbound = {
        "tag": "hy2-cascade", "listen": "0.0.0.0", "port": port, "protocol": "hysteria",
        "settings": {"version": 2, "clients": clients},
        "streamSettings": {
            "network": "hysteria", "security": "tls", "hysteriaSettings": {"version": 2},
            "tlsSettings": {"alpn": ["h3"], "certificates": [certificate]},
        },
        "sniffing": {"enabled": True, "destOverride": ["http", "tls", "quic"], "routeOnly": True},
    }
    outbounds = copy.deepcopy(source["outbounds"])
    if not any(o["tag"] == "block" and o["protocol"] == "blackhole" for o in outbounds):
        raise ValueError("No block outbound")
    outbounds.sort(key=lambda o: o["tag"] != "block")
    return {"log": {"loglevel": "warning"}, "inbounds": [inbound], "outbounds": outbounds,
            "api": {"tag": "api", "listen": f"127.0.0.1:{API_PORT}",
                    "services": ["HandlerService", "RoutingService", "StatsService"]},
            "stats": {}, "policy": {"levels": {"0": {"statsUserUplink": True, "statsUserDownlink": True}}},
            "routing": routing, "burstObservatory": copy.deepcopy(source["burstObservatory"])}


ROOT = Path("/etc/frogplug-node")
ASSETS = ROOT / "xray"
ENGINE = "/opt/fp-transports/xray"


def snapshot(port):
    import yaml

    hy = yaml.safe_load((ROOT / "hysteria/config.yaml").read_bytes())
    if hy["auth"]["type"] != "userpass" or hy["listen"] == f":{port}":
        raise ValueError("Unexpected Hysteria listener")
    users = {f"u{i}": f"{i}:{secret}" for i, secret in hy["auth"]["userpass"].items()
             if isinstance(secret, str) and secret}
    root = Path("/var/lib/frogplug-node/.local/share/caddy/certificates").resolve()
    cert = {}
    for key, name in (("cert", "certificate"), ("key", "key")):
        relative = Path(hy["tls"][key]).relative_to("/var/lib/frogplug/.local/share/caddy/certificates")
        path = (root / relative).resolve(strict=True)
        if not path.is_relative_to(root):
            raise ValueError("Unexpected certificate path")
        cert[name] = path.read_text().splitlines()
    source = json.loads((ASSETS / "config.json").read_bytes())
    # The agent publishes the legacy users before the main routes. Never let a
    # newly enabled user in on an unassigned route, or reject another valid user.
    covered = set()
    for rule in source["routing"]["rules"]:
        if ("vless-tls" in (rule.get("inboundTag") or [])
                and (rule.get("balancerTag") or "").startswith("balancer-exit")
                and not any(rule.get(k) for k in ("network", "ip", "domain", "port", "protocol"))):
            covered.update(rule.get("user") or users)
    if users.keys() - covered:
        print("Hysteria identities without routes withheld", flush=True)
        users = {name: auth for name, auth in users.items() if name in covered}
    return json.dumps(build(source, users, port, cert)).encode()


def source_active():
    # A disabled Hysteria service can leave its last YAML on disk.
    for proc in Path("/proc").glob("[0-9]*"):
        try:
            if (proc / "comm").read_bytes().strip() != b"hysteria":
                continue
            args = (proc / "cmdline").read_bytes().split(b"\0")
            if args[:4] == [b"/usr/local/bin/hysteria", b"server", b"-c", b"/etc/hysteria/config.yaml"]:
                return True
        except OSError:
            continue
    return False


def stop(child):
    if child is not None and child.poll() is None:
        child.terminate()
        try:
            child.wait(timeout=4)
        except subprocess.TimeoutExpired:
            child.kill()
            child.wait()


API_PORT = 10086
USAGE = ROOT / "hysteria" / "cascade-traffic.json"


def api(verb, *args, data=None):
    # Compiling the complete geosite policy on MAIN takes longer than a user RPC.
    timeout = 60 if verb == "adrules" else 12
    cmd = [ENGINE, "api", verb, f"--server=127.0.0.1:{API_PORT}", "-timeout", str(timeout), *args]
    if data is not None:
        cmd.append("stdin:")
    result = subprocess.run(cmd, input=json.dumps(data).encode() if data is not None else b"",
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=timeout + 5,
                            env={**os.environ, "XRAY_LOCATION_ASSET": str(ASSETS)})
    if result.returncode:
        raise RuntimeError("Local API failed")
    return result.stdout


def clients(doc):
    records = doc["inbounds"][0]["settings"]["clients"]
    return {user["email"]: user for user in records}


class Identities:
    """Keep retired QUIC sessions distinct from later admissions of the same user."""

    def __init__(self):
        self.active = {}
        self.retired = set()

    def materialize(self, snapshot):
        doc = copy.deepcopy(snapshot)
        records = clients(doc)
        for name, (auth, email) in list(self.active.items()):
            if name not in records or records[name]["auth"] != auth:
                self.retired.add(email)
                del self.active[name]
        for name, record in records.items():
            if name not in self.active:
                email = name if name not in self.retired else name + "-hy-" + os.urandom(8).hex()
                self.active[name] = (record["auth"], email)
            record["email"] = self.active[name][1]
        rules = doc["routing"]["rules"]
        for rule in rules:
            if rule.get("user"):
                rule["user"] = [self.active[name][1] for name in rule["user"]]
        # Removing the login alone cannot stop a previously authenticated QUIC
        # connection from opening new streams, including ones matching direct rules.
        if self.retired:
            rules.insert(0, {"type": "field", "user": sorted(self.retired), "outboundTag": "block"})
        return doc


def check_count(doc):
    count = json.loads(api("inboundusercount", "-tag=hy2-cascade")).get("count", 0)
    if int(count) != len(clients(doc)):
        raise RuntimeError("Unexpected client count")


def add_hysteria_user(user):
    """Xray 26.7.28 supports AlterInbound but its adu CLI skips Hysteria.

    Encode the length-delimited fields of Xray's public HandlerService schema
    (app/proxyman/command/command.proto, common/protocol/user.proto).
    Keep the credential in the local pipe, never in argv, files or diagnostics.
    """
    def field(number, data):
        size = len(data)
        prefix = bytearray([(number << 3) | 2])
        while size >= 128:
            prefix.append((size & 127) | 128)
            size >>= 7
        prefix.append(size)
        return bytes(prefix) + data

    def typed(kind, payload):
        return field(1, kind) + field(2, payload)

    account = typed(b"xray.proxy.hysteria.account.Account", field(1, user["auth"].encode()))
    record = field(2, user["email"].encode()) + field(3, account)
    operation = typed(b"xray.app.proxyman.command.AddUserOperation", field(1, record))
    payload = field(1, b"hy2-cascade") + field(2, operation)
    frame = b"\0" + len(payload).to_bytes(4, "big") + payload
    result = subprocess.run(
        ["curl", "-q", "--noproxy", "*", "--http2-prior-knowledge", "--max-time", "5",
         "-fsS", "-H", "Content-Type: application/grpc", "-H", "TE: trailers",
         "--data-binary", "@-",
         f"http://127.0.0.1:{API_PORT}/xray.app.proxyman.command.HandlerService/AlterInbound"],
        input=frame, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=7)
    # AlterInboundResponse is an empty unary message. Errors have no data frame.
    if result.returncode or result.stdout != bytes(5):
        raise RuntimeError("Hysteria admission failed")


def update_users(old, new):
    # All other inbound, TLS, balancer and outbound parameters must stay identical.
    def fixed(doc):
        obj = copy.deepcopy(doc)
        del obj["inbounds"][0]["settings"]["clients"]
        del obj["routing"]["rules"]
        return obj

    if fixed(old) != fixed(new):
        return False
    before, after = clients(old), clients(new)
    removed = [name for name, u in before.items() if after.get(name) != u]
    added = [u for name, u in after.items() if before.get(name) != u]

    # Revoke first, including rekeys. Install routes before admitting new identities.
    if removed:
        reply = api("rmu", "-tag=hy2-cascade", *removed)
        if f"Removed {len(removed)} user(s)".encode() not in reply:
            raise RuntimeError("Incomplete revocation")
    if old["routing"] != new["routing"]:
        reply = api("adrules", data={"routing": new["routing"]})
        if json.loads(reply) != {}:
            raise RuntimeError("Routing update failed")
    if added:
        inbound = new["inbounds"][0]
        subset = {k: inbound[k] for k in ("tag", "listen", "port", "protocol")}
        subset["settings"] = {"version": 2, "clients": added}
        reply = api("adu", data={"inbounds": [subset]})
        if b"unsupported inbound type" in reply and b"Added 0 user(s)" in reply:
            for user in added:
                add_hysteria_user(user)
        elif f"Added {len(added)} user(s)".encode() not in reply:
            raise RuntimeError("Incomplete admission")
    check_count(new)
    return True


class Traffic:
    """One writer per listener. No reset-on-read. Only aggregate byte counts go to disk."""

    def __init__(self, path):
        self.path = path
        self.last = {}
        if path.exists():
            doc = json.loads(path.read_bytes())
            self.epoch = doc["Epoch"]
            self.users = doc["Users"]
            if not re.fullmatch("[a-f0-9]{32}", self.epoch) or not isinstance(self.users, dict):
                raise ValueError("Invalid usage file")
        else:
            self.epoch = os.urandom(16).hex()
            self.users = {}

    def sample(self):
        items = json.loads(api("statsquery", "-pattern", "user>>>")).get("stat") or []
        totals = copy.deepcopy(self.users)
        last = self.last.copy()
        for item in items:
            key = re.fullmatch(r"user>>>(u[1-9][0-9]*)(?:-hy-[a-f0-9]{16})?>>>traffic>>>(uplink|downlink)", item["name"])
            if not key:
                continue
            name = key[1]
            direction = "Up" if key[2] == "uplink" else "Down"
            value = int(item.get("value", 0))
            if value < 0:
                raise ValueError("Negative counter")
            old = self.last.get(item["name"], 0)
            last[item["name"]] = value
            user = totals.setdefault(name, {"Up": 0, "Down": 0})
            user[direction] += value - old if value >= old else value
        if totals != self.users or not self.path.exists():
            with tempfile.NamedTemporaryFile(dir=self.path.parent, delete=False) as f:
                tmp = Path(f.name)
                try:
                    f.write(json.dumps({"Epoch": self.epoch, "Users": totals}).encode())
                    f.flush()
                    os.fsync(f.fileno())
                except BaseException:
                    f.close()
                    tmp.unlink(missing_ok=True)
                    raise
            try:
                os.replace(tmp, self.path)
            finally:
                tmp.unlink(missing_ok=True)
            self.users = totals
        self.last = last

    def collect(self):
        try:
            self.sample()
        except (OSError, ValueError, KeyError, TypeError, RuntimeError, subprocess.TimeoutExpired):
            # No reset was sent. The next successful sample still includes the missing bytes.
            print("Hysteria traffic sample failed", flush=True)


def ready(child, doc):
    # A running child alone does not mean its config, geodata and API were accepted.
    for _ in range(100):
        if child.poll() is not None:
            raise RuntimeError("Listener exited")
        try:
            check_count(doc)
            return
        except (RuntimeError, ValueError):
            time.sleep(.2)
    raise RuntimeError("Listener not ready")


def supervise(port):
    child = last = traffic = None
    identities = Identities()
    try:
        while True:
            if child is not None and child.poll() is not None:
                raise RuntimeError("Listener exited")
            if traffic is not None:
                traffic.collect()
            if not source_active():
                # A normal user sync briefly replaces the legacy process.
                time.sleep(1)
                if not source_active():
                    stop(child)
                    child = last = traffic = None
                    time.sleep(5)
                    continue
            data = snapshot(port)
            doc = identities.materialize(json.loads(data))
            if doc != last:
                if child is not None and update_users(last, doc):
                    print("Hysteria clients and routes updated in place", flush=True)
                else:
                    # Incompatible changes (e.g. the TLS certificate) need a new listener.
                    stop(child)
                    child = None
                    traffic = Traffic(USAGE)
                    with socket.socket() as check:
                        check.bind(("127.0.0.1", API_PORT))
                    child = subprocess.Popen(
                        [ENGINE, "run", "-format", "json", "-c", "stdin:"],
                        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                        env={**os.environ, "XRAY_LOCATION_ASSET": str(ASSETS)})
                    with child.stdin:
                        child.stdin.write(json.dumps(doc).encode())
                    ready(child, doc)
                    print("Hysteria cascade configuration applied", flush=True)
                last = doc
            del data
            time.sleep(5)
    finally:
        if child and child.poll() is None and traffic:
            traffic.collect()
        stop(child)


if __name__ == "__main__":
    import sys

    try:
        supervise(int(sys.argv[1]))
    except Exception as exc:
        # YAML and JSON parser errors can contain credentials.
        raise SystemExit(f"Listener stopped ({type(exc).__name__})") from None
