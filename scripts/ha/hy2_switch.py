"""Steer fresh IPv4 UDP associations only. Do not flush conntrack or change INPUT policy."""
from pathlib import Path
import json
import subprocess as sp
import sys
import time

ROOT = Path("/usr/local/lib/frogplug-ha/next")
PUBLIC = "18443"
PRIVATE = "19443"


def rule(table, chain, name, fields, present):
    args = ["iptables", "-w", "4", "-t", table]
    suffix = [*fields[:-2], "-m", "comment", "--comment", "fp-hy2-next-" + name, *fields[-2:]]
    if table == "nat":
        suffix = [*fields, "-m", "comment", "--comment", "fp-hy2-next-" + name,
                  "-j", "DNAT", "--to-destination", ":" + PRIVATE]
    probe = sp.run([*args, "-C", chain, *suffix], capture_output=True, timeout=7)
    if probe.returncode not in (0, 1):
        raise RuntimeError("Cannot check managed rule")
    if (probe.returncode == 0) != present:
        action = ["-I", chain, "1"] if present else ["-D", chain]
        sp.run([*args, *action, *suffix], check=True, timeout=7)
        print(f"rule={name} enabled={int(present)}", flush=True)


def steering(local, external):
    match = ["-p", "udp", "--dport", PUBLIC, "-m", "addrtype", "--dst-type", "LOCAL",
             "-m", "conntrack", "--ctstate", "NEW"]
    rule("nat", "OUTPUT", "local", match, local)
    rule("nat", "PREROUTING", "external", match, external)


def filters():
    dest = ["-p", "udp", "--dport", PRIVATE, "-m", "conntrack", "--ctproto", "udp"]
    rule("filter", "INPUT", "private",
         ["!", "-i", "lo", *dest, "!", "--ctorigdstport", PUBLIC, "-j", "DROP"], True)
    rule("filter", "ufw-user-input", "from-public",
         [*dest, "--ctorigdstport", PUBLIC, "-j", "ACCEPT"], True)


def healthy():
    try:
        # Check the managed worker, its child, the UDP socket and the API.
        pid = int(sp.check_output(["systemctl", "show", "fp-hy2-next", "-p", "MainPID", "--value"],
                                  timeout=4))
        if pid < 2:
            return False
        children = Path(f"/proc/{pid}/task/{pid}/children").read_text().split()
        if not any(Path(f"/proc/{child}/comm").read_text().strip() == "xray" for child in children):
            return False
        if not sp.check_output(["ss", "-H", "-uln", "sport", "=", ":" + PRIVATE], timeout=4).strip():
            return False
        result = sp.run(["/opt/fp-transports/xray", "api", "inboundusercount",
                         "--server=127.0.0.1:10086", "-tag=hy2-cascade"],
                        capture_output=True, timeout=6)
        return not result.returncode and int(json.loads(result.stdout).get("count", 0)) > 0
    except (OSError, ValueError, sp.SubprocessError):
        return False


def main():
    if sys.argv[1:] == ["drain"]:
        # Leave narrowly scoped filters for established flows until they drain.
        steering(False, False)
        return
    if sys.argv[1:]:
        raise SystemExit("use drain or no argument")
    failures = 0
    while True:
        if healthy():
            filters()
            steering(True, (ROOT / "external.enabled").exists())
            failures = 0
        else:
            failures += 1
            if failures >= 2:
                steering(False, False)
        time.sleep(8)


if __name__ == "__main__":
    main()
