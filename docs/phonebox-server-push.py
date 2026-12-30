#!/usr/bin/env python3
"""phonebox-server-push — this server's CPU, RAM and GPU, as a Pushed value of the PhoneBox agent.

Run on each server you want the panel's "Remote servers" widget to show (docs/REMOTE-SERVERS.md). The script reads
/proc/stat, /proc/meminfo, /proc/net/dev and — when it is there — nvidia-smi, and POSTs the numbers to the agent's
push store:

    PHONEBOX_URL=https://this-pc:8766 PHONEBOX_TOKEN=<webhook token> python3 phonebox-server-push.py

One run collects once and pushes once: that is what a cron job or a systemd timer wants. --loop stays in the
foreground and pushes every --interval seconds instead (a systemd service with Restart=always wants that). The
widget shows a server as stale once its numbers are older than the widget's "Mark stale after" option (90 s by
default), and never turns a stopped server into a frozen number: with no value the column says "No data yet".

The agent's own address and token are in the agent's settings page under Webhooks › From other machines. The LAN
port speaks HTTPS with a self-signed certificate, exactly as the phone's does, so the certificate is not checked
here (the same as the settings page's curl -k example); put your own CA in PHONEBOX_CA_BUNDLE to check it.

Linux only for the readings themselves (/proc); macOS and Windows have no /proc, and the script says so instead of
inventing a number. nvidia-smi is optional: without it the GPU bar stays empty.
"""
import argparse
import json
import os
import re
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request

KEY_RE = re.compile(r"^[A-Za-z0-9_.\-]{1,64}$")
LOG_DIR = os.path.expanduser("~/.config/phonebox-server-push")
LOG = os.path.join(LOG_DIR, "last-push.log")
NVIDIA_SMI = "nvidia-smi"
NVIDIA_ARGS = ["--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu",
               "--format=csv,noheader,nounits"]


def slug(name):
    """A server name as a push key's suffix: lower case, dashes between words, no other punctuation (the panel's widget
    applies the same rule to the names it matches)."""
    return re.sub(r"[^a-z0-9]+", "-", str(name).lower()).strip("-")[:40]


def default_key():
    return "server-" + (slug(socket.gethostname()) or "server")


def log(line):
    stamp = time.strftime("%Y-%m-%d %H:%M:%S")
    print(f"{stamp} {line}", flush=True)
    try:
        os.makedirs(LOG_DIR, exist_ok=True)
        with open(LOG, "a") as f:
            f.write(f"{stamp} {line}\n")
    except OSError:
        pass  # the log is a courtesy; a full disk must not stop the push


# ---------------------------------------------------------------- the readings
def read_proc_stat(path="/proc/stat"):
    """One /proc/stat sample as (idle, total) in jiffies: idle counts iowait, total every field of the first line."""
    with open(path) as f:
        for line in f:
            if line.startswith("cpu "):
                fields = [int(x) for x in line.split()[1:]]
                total = sum(fields)
                idle = fields[3] + (fields[4] if len(fields) > 4 else 0)
                return idle, total
    raise OSError("no cpu line in " + path)


def cpu_pct(first, second):
    """Load percent between two read_proc_stat samples; None when the counter did not move (or went backwards)."""
    d_total = second[1] - first[1]
    d_idle = second[0] - first[0]
    if d_total <= 0:
        return None
    return round(max(0.0, min(100.0, (1.0 - d_idle / d_total) * 100.0)), 1)


def read_meminfo(path="/proc/meminfo"):
    """(used_gb, total_gb) from /proc/meminfo: used is what is not available, the kernel's own notion."""
    kb = {}
    with open(path) as f:
        for line in f:
            name, _, rest = line.partition(":")
            if name in ("MemTotal", "MemAvailable"):
                kb[name] = int(rest.split()[0])
    if "MemTotal" not in kb:
        raise OSError("no MemTotal in " + path)
    total = kb["MemTotal"]
    used = total - kb.get("MemAvailable", 0)
    gb = 1024 * 1024
    return round(used / gb, 1), round(total / gb, 1)


def read_net_dev(path="/proc/net/dev"):
    """One /proc/net/dev sample as (rx_bytes, tx_bytes) summed over every interface but the loopback."""
    rx = tx = 0
    with open(path) as f:
        for line in f:
            name, sep, rest = line.partition(":")  # the two header lines carry no colon and drop out
            if not sep or name.strip() == "lo":
                continue
            fields = rest.split()
            if len(fields) < 9:
                continue
            rx += int(fields[0])
            tx += int(fields[8])
    return rx, tx


def net_rate(first, second, seconds):
    """(down, up) in bytes per second between two read_net_dev samples; a counter that went backwards reads 0."""
    if seconds <= 0:
        return 0, 0
    down = max(0, second[0] - first[0]) / seconds
    up = max(0, second[1] - first[1]) / seconds
    return round(down), round(up)


def parse_nvidia(text):
    """The first GPU of an nvidia-smi --query-gpu=…,nounits answer as the payload's GPU fields; None without one.
    A sensor the card does not report ([N/A]) leaves its field out, as a card without nvidia-smi does."""
    first = next((line for line in text.splitlines() if line.strip()), "")
    parts = [p.strip() for p in first.split(",")]
    if len(parts) < 4:
        return None

    def field(i):
        try:
            return float(parts[i])
        except ValueError:
            return None

    util = field(0)
    if util is None:
        return None
    out = {"gpu": round(max(0.0, min(100.0, util)), 1)}
    mem_used, mem_total = field(1), field(2)
    if mem_used is not None and mem_total is not None and mem_total > 0:
        out["gpuMemUsed"] = round(mem_used / 1024, 1)   # nvidia-smi counts MiB; the panel shows GB
        out["gpuMemTotal"] = round(mem_total / 1024, 1)
    temp = field(3)
    if temp is not None and temp == temp and 0 <= temp <= 120:  # not NaN, and a real range
        out["gpuTemp"] = round(temp)
    return out


def read_gpu(run=subprocess.run):
    """The GPU numbers, or None when nvidia-smi is not there or does not answer (an AMD card, a stopped driver)."""
    try:
        done = run([NVIDIA_SMI] + NVIDIA_ARGS, capture_output=True, text=True, timeout=10)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if done.returncode != 0:
        return None
    return parse_nvidia(done.stdout or "")


def collect(name, ttl, *, read_stat=read_proc_stat, read_mem=read_meminfo, read_net=read_net_dev,
            read_gpu_fn=read_gpu, wait=time.sleep, sample_sec=1.0):
    """One reading of everything this server can show, as the payload the panel's widget draws. A reading that fails
    (no /proc on this OS, no nvidia-smi, no network) leaves its field out; the widget then shows that row as No data,
    never as a number this server did not report. CPU and network share one sampling window."""
    payload = {"name": name, "ttl": ttl}
    try:
        payload["ramUsed"], payload["ramTotal"] = read_mem()
    except OSError as e:
        log(f"memory not read: {e}")
    cpu1 = net1 = None
    try:
        cpu1 = read_stat()
    except OSError as e:
        log(f"cpu not read: {e}")
    try:
        net1 = read_net()
    except OSError as e:
        log(f"network not read: {e}")
    wait(sample_sec)
    if cpu1 is not None:
        try:
            value = cpu_pct(cpu1, read_stat())
            if value is not None:  # the counter did not move between the two samples: no reading, not a zero
                payload["cpu"] = value
        except OSError as e:
            log(f"cpu not read: {e}")
    if net1 is not None:
        try:
            down, up = net_rate(net1, read_net(), sample_sec)
            payload["netDownBps"], payload["netUpBps"] = down, up
        except OSError as e:
            log(f"network not read: {e}")
    gpu = read_gpu_fn()
    if gpu:
        payload.update(gpu)
    return payload


# ---------------------------------------------------------------- the push
def push(url, token, key, payload, ca=None):
    """POST the payload to the agent's push store. Returns None on success or the reason it failed."""
    if not KEY_RE.match(key):
        return f"key {key!r} must be 1-64 characters: letters, digits, '.', '_' or '-'"
    if not re.match(r"^https?://", url or ""):
        return "PHONEBOX_URL must be an http(s) address of the computer running the agent"
    body = json.dumps(payload).encode()
    req = urllib.request.Request(url.rstrip("/") + "/api/push/" + key, data=body,
                                 headers={"Content-Type": "application/json",
                                          "Authorization": "Bearer " + (token or "")})
    # the LAN port's certificate is self-signed (the settings page's own example uses curl -k): only check it when a
    # CA bundle is given
    import ssl
    ctx = ssl.create_default_context(cafile=ca) if ca else ssl._create_unverified_context()
    try:
        with urllib.request.urlopen(req, timeout=15, context=ctx) as resp:
            resp.read()
        return None
    except urllib.error.HTTPError as e:
        try:
            detail = json.loads(e.read()).get("error", "")
        except Exception:  # the detail is a courtesy: any answer shape still names the code
            detail = ""
        finally:
            e.close()
        return f"HTTP {e.code}" + (f": {detail}" if detail else "")
    except (OSError, urllib.error.URLError, ValueError) as e:
        return f"unreachable: {e}"


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[1], formatter_class=argparse.ArgumentDefaultsHelpFormatter)
    ap.add_argument("--url", default=os.environ.get("PHONEBOX_URL"), help="http(s) address of the computer running the agent (env PHONEBOX_URL)")
    ap.add_argument("--token", default=os.environ.get("PHONEBOX_TOKEN"), help="the agent's webhook token (env PHONEBOX_TOKEN)")
    ap.add_argument("--name", default=os.environ.get("PHONEBOX_SERVER_NAME"), help="the server's name in the panel (env PHONEBOX_SERVER_NAME; default: the host name)")
    ap.add_argument("--key", default=os.environ.get("PHONEBOX_KEY"), help="the push key (env PHONEBOX_KEY; default: server-<host name>)")
    ap.add_argument("--ttl", type=int, default=int(os.environ.get("PHONEBOX_TTL", 86400)), help="seconds until the value disappears when this script stops (env PHONEBOX_TTL)")
    ap.add_argument("--interval", type=float, default=float(os.environ.get("PHONEBOX_INTERVAL", 15)), help="seconds between pushes in --loop (env PHONEBOX_INTERVAL)")
    ap.add_argument("--loop", action="store_true", help="stay in the foreground and push every --interval seconds (default: collect once and push once)")
    ap.add_argument("--ca", default=os.environ.get("PHONEBOX_CA_BUNDLE"), help="a CA bundle to check the agent's certificate with (env PHONEBOX_CA_BUNDLE; by default it is not checked, as it is self-signed)")
    a = ap.parse_args(argv)

    name = (a.name or socket.gethostname()).strip() or socket.gethostname()
    key = a.key or default_key()
    if not a.url:
        log("no address: set PHONEBOX_URL (or --url) to the computer running the agent, e.g. https://192.168.1.10:8766")
        return 2
    if not a.token:
        log("no token: the agent's settings page shows it under Webhooks › From other machines (PHONEBOX_TOKEN or --token)")
        return 2

    while True:
        payload = collect(name, a.ttl)
        err = push(a.url, a.token, key, payload, ca=a.ca)
        if err:
            log(f"push to {key} failed: {err}")
            if not a.loop:
                return 1
        else:
            summary = ", ".join(f"{k}={payload[k]}" for k in ("cpu", "ramUsed", "ramTotal", "gpu", "netDownBps")
                                 if payload.get(k) is not None)
            log(f"pushed {key}: {summary or '(no numbers)'}")
        if not a.loop:
            return 0
        time.sleep(max(2.0, a.interval))


if __name__ == "__main__":
    sys.exit(main())
