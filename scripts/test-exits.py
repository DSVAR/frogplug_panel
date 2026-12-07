"""DeepSeek exit diagnostic, reviewed: isolated processes, no live config changes."""
import copy
import ipaddress
import json
import socket
import subprocess
import time
from concurrent.futures import ThreadPoolExecutor

CONTAINER = "docker-node-1"


def log(*parts):
    print(time.strftime("%H:%M:%S"), *parts, flush=True)


def listening(port):
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=1):
            return True
    except OSError:
        return False


class Probe:
    def __init__(self, tag, port, outbound):
        self.tag, self.port, self.pid, self.proc = tag, port, None, None
        self.config = {
            "log": {"loglevel": "none"},
            "inbounds": [{"listen": "127.0.0.1", "port": port, "protocol": "socks",
                          "settings": {"auth": "noauth", "udp": False}}],
            "outbounds": [copy.deepcopy(outbound)],
        }

    def start(self):
        self.proc = subprocess.Popen(
            ["docker", "exec", "-i", CONTAINER, "sh", "-c",
             "echo $$; exec timeout -k 3 300 xray run -format json -c stdin:"],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        self.pid = int(self.proc.stdout.readline().strip())
        self.proc.stdin.write(json.dumps(self.config).encode())
        self.proc.stdin.close()
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"{self.tag}: diagnostic Xray exited")
            if listening(self.port):
                log(self.tag, "ready")
                return
            time.sleep(0.2)
        raise RuntimeError(f"{self.tag}: readiness timeout")

    def stop(self):
        if self.pid:
            result = subprocess.run(
                ["docker", "exec", CONTAINER, "cat", f"/proc/{self.pid}/cmdline"],
                capture_output=True, timeout=10)
            if b"timeout" in result.stdout and b"stdin:" in result.stdout:
                subprocess.run(["docker", "exec", CONTAINER, "sh", "-c",
                                'kill -TERM "$1"', "sh", str(self.pid)],
                               capture_output=True, timeout=10)
        if self.proc:
            try:
                self.proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=5)
                log(self.tag, "timeout backstop will clean container process")
        log(self.tag, "listener_remaining", listening(self.port))

    def run(self):
        for rnd in range(1, 7):
            for name, url in [("ipify", "https://api.ipify.org"),
                              ("youtube", "https://www.youtube.com/"),
                              ("ya", "https://ya.ru/")]:
                cmd = ["curl", "--noproxy", "", "-sS", "--max-time", "8",
                       "--proxy", f"socks5h://127.0.0.1:{self.port}"]
                if name != "ipify":
                    cmd += ["-o", "/dev/null"]
                cmd += ["-w", "\n%{http_code} %{time_total}", url]
                result = subprocess.run(cmd, capture_output=True, timeout=12)
                lines = result.stdout.decode(errors="replace").strip().splitlines()
                status = lines[-1] if lines else "000"
                egress = "-"
                if name == "ipify" and result.returncode == 0 and len(lines) > 1:
                    try:
                        egress = str(ipaddress.ip_address(lines[0]))
                    except ValueError:
                        egress = "invalid-body"
                log(self.tag, f"round={rnd}", name, status,
                    f"exit={result.returncode}", f"egress={egress}")
            if rnd < 6:
                time.sleep(5)


def main():
    cfg = json.loads(subprocess.check_output(
        ["docker", "exec", CONTAINER, "cat", "/etc/xray/config.json"], timeout=15))
    probes = []
    for tag, port in [("node-3", 31103), ("node-4", 31104)]:
        if listening(port):
            raise RuntimeError(f"Diagnostic port {port} already occupied")
        outbound = next(o for o in cfg["outbounds"] if o.get("tag") == tag)
        probes.append(Probe(tag, port, outbound))
    try:
        for probe in probes:
            probe.start()
        with ThreadPoolExecutor(max_workers=2) as pool:
            futures = [pool.submit(p.run) for p in probes]
            for future in futures:
                future.result()
    finally:
        for probe in probes:
            probe.stop()


if __name__ == "__main__":
    main()
