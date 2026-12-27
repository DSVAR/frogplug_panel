#!/usr/bin/env python3
"""Read-only checks from a subscriber network. No subscription or API keys."""
import argparse
import concurrent.futures
import datetime
import json
import re
import socket
import ssl
import subprocess
import sys
import time


def stamp():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="milliseconds")


def handshake(host, address, port, interface, context):
    result = dict(utc=stamp(), port=port, stage="tcp")
    start = time.perf_counter()
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as conn:
            conn.settimeout(5)
            if interface is not None:
                # Windows IP_UNICAST_IF uses an interface index in network byte order.
                conn.setsockopt(socket.IPPROTO_IP, 31, socket.htonl(interface))
            conn.connect((address, port))
            result.update(stage="tls", tcp_ms=round(1000 * (time.perf_counter() - start)))
            with context.wrap_socket(conn, server_hostname=host) as stream:
                result.update(stage="ok", version=stream.version())
    except OSError as exc:
        result.update(error=type(exc).__name__)
    result["total_ms"] = round(1000 * (time.perf_counter() - start))
    return result


def entry(args):
    # Both handshakes use the same address, TLS context and SNI. No VLESS data.
    address = socket.gethostbyname(args.host)
    context = ssl.create_default_context()
    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        for i in range(args.rounds):
            pair = [pool.submit(handshake, args.host, address, port, args.interface, context)
                    for port in (443, 16905)]
            for task in pair:
                yield task.result()
            if i + 1 < args.rounds:
                time.sleep(2)


def vpn_identity(networks, owner):
    # Android 14 dumpsys. App-specific split tunneling may exclude adb shell (UID 2000).
    for line in networks.splitlines():
        if not re.search(r"Transports: [A-Z|]*VPN\b", line) or not re.search(rf"OwnerUid: {owner}\b", line):
            continue
        ranges = re.search(r"Uids: <\{([^}]+)\}>", line)
        if ranges and any(int(lo) <= 2000 <= int(hi or lo)
                          for lo, hi in re.findall(r"(\d+)(?:-(\d+))?", ranges[1])):
            vpn = re.search(r"\bnetwork\{(\d+)\}", line)
            underlying = re.search(r"UnderlyingNetworks: \[([\d, ]+)\]", line)
            if vpn and underlying and underlying[1].strip():
                return vpn[1], underlying[1], re.search(r"Transports: ([A-Z|]+)", line)[1]
    return None


def vpn_covers_shell(networks, owner):
    return vpn_identity(networks, owner) is not None


def android(args):
    # The operator selects one profile in Hiddify. Do not log response bodies or IPs.
    def shell(command):
        return subprocess.check_output([args.adb, "shell", command], timeout=15,
                                       stderr=subprocess.DEVNULL, text=True, errors="replace")

    package = shell("pm list packages -U app.hiddify.com")
    owner = re.search(r"package:app[.]hiddify[.]com uid:(\d+)", package)
    def identity():
        return owner and vpn_identity(shell("dumpsys connectivity"), owner[1])

    baseline = identity()
    if not baseline:
        raise SystemExit("Cannot verify Hiddify VPN and underlying network for adb shell.")
    countries = set()
    checks = [
        ("trace", "https://chatgpt.com/cdn-cgi/trace"),
        ("api", "https://api.openai.com/v1/models"),
        ("204", "https://www.gstatic.com/generate_204"),
        ("download", "https://speed.cloudflare.com/__down?bytes=65536"),
    ]
    if args.instagram:
        # Five probes per round reduce fixed alignment with two- and three-way round robin.
        checks.append(("instagram", "https://www.instagram.com/"))
    for _ in range(args.rounds):
        for name, url in checks:
            if identity() != baseline:
                raise SystemExit("VPN or underlying network changed before request. Repeat the series.")
            result = dict(utc=stamp(), test=name, transports=baseline[2])
            fmt = (r"\nFP %{http_code} %{time_namelookup} %{time_connect} %{time_appconnect} "
                   r"%{time_starttransfer} %{time_total} %{size_download}")
            discard = "-o /dev/null" if name in ("download", "204", "instagram") else ""
            raw = shell(f"curl -qs --max-time 9 {discard} -w '{fmt}' '{url}'; echo \" $?\"")
            if identity() != baseline:
                raise SystemExit("VPN or underlying network changed during request. Discard the series.")
            body, marker, metrics = raw.rpartition("\nFP ")
            if not marker:
                raise SystemExit("Missing curl metrics")
            code, dns, tcp, tls, first, total, size, rc = metrics.split()
            result.update(status=int(code), size=int(size), curl=int(rc))
            for key, value in zip(("dns", "connect", "tls", "first", "total"), (dns, tcp, tls, first, total)):
                result[key + "_ms"] = round(1000 * float(value))
            if name == "trace":
                loc = re.search(r"^loc=([A-Z]{2})\s*$", body, re.MULTILINE)
                result["country"] = loc[1] if loc else None
                ok = code == "200" and bool(loc)
                if ok and not int(rc):
                    countries.add(loc[1])
            elif name == "api":
                result["unsupported_country"] = "unsupported_country" in body
                ok = code == "401" and not result["unsupported_country"]
            elif name == "204":
                ok = code == "204" and int(size) == 0
            elif name == "instagram":
                ok = code == "200" and int(size) > 0
            else:
                ok = code == "200" and int(size) == 65536
                if ok and not int(rc) and float(total) > 0:
                    result["download_mbps_including_setup"] = round(int(size) * 8 / float(total) / 1e6, 3)
            if int(rc):
                result["curl_error"] = {6: "dns", 7: "connect", 28: "timeout", 35: "tls",
                                        60: "certificate"}.get(int(rc), "other")
            stage = "ok" if ok else "unexpected"
            yield dict(result, stage="curl" if int(rc) else stage)
    if len(countries) > 1:
        yield dict(utc=stamp(), test="trace", stage="mixed", countries=sorted(countries))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(required=True)
    pc = modes.add_parser("entry", help="Compare new TLS handshakes on MAIN from this machine")
    pc.add_argument("host", help="MAIN certificate hostname")
    pc.add_argument("--interface", type=int, help="Windows IPv4 interface index")
    pc.set_defaults(run=entry)
    phone = modes.add_parser("android", help="Check the current Hiddify VPN using Android curl")
    phone.add_argument("--adb", default="adb")
    phone.add_argument("--instagram", action="store_true", help="Also test the public Instagram homepage, not Reels")
    phone.set_defaults(run=android)
    for mode in (pc, phone):
        mode.add_argument("--rounds", type=int, choices=range(1, 11), default=3)
    args = parser.parse_args()
    if args.run == entry and args.interface is not None and (sys.platform != "win32" or not 1 <= args.interface <= 0xffffff):
        parser.error("--interface requires a Windows IPv4 interface index")
    failed = False
    try:
        for row in args.run(args):
            print(json.dumps(row), flush=True)
            failed |= row["stage"] != "ok"
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        raise SystemExit(f"Cannot complete the checks ({type(exc).__name__})") from None
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
