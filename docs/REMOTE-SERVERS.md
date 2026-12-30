# Remote servers

The **Remote servers** widget (a **Servers** page is one template away in Settings › Pages) shows the CPU, RAM, GPU
and network of machines that are not the computer PhoneBox runs on — five servers side by side as columns, the four
metrics stacked in each column (CPU on top, then RAM, GPU, network), the same colours as the home page's metric tiles.

Nothing is read from the servers and nothing is installed on them. A small script on each server pushes its numbers
to the agent's push store (`/api/push/<key>`), the same way CI jobs and Home Assistant already do, and the widget
draws what arrived. The agent itself makes no outbound connection.

## What a server pushes

`docs/phonebox-server-push.py` (Python 3, standard library only, Linux) collects:

| Field | Where it comes from | Shown as |
|---|---|---|
| `cpu` | `/proc/stat`, sampled one second apart | CPU row, percent |
| `ramUsed`, `ramTotal` | `/proc/meminfo` (`MemTotal − MemAvailable`) | RAM row, percent; the tooltip carries `used / total GB` |
| `gpu`, `gpuMemUsed`, `gpuMemTotal`, `gpuTemp` | `nvidia-smi` (first card, only when it is there) | GPU row, percent; tooltip carries memory and temperature |
| `netDownBps`, `netUpBps` | `/proc/net/dev`, sampled one second apart, every interface but the loopback | NETWORK row, a rate; the bar scales to the busiest the server has shown, the tooltip carries ↓ and ↑ |
| `name` | the host name, or `PHONEBOX_SERVER_NAME` | the column's title |
| `ttl` | 86400 s by default | after it the value is gone and the column says *No data yet* |

A metric a machine cannot report keeps its row and says **No data** — a machine without `nvidia-smi` simply never
fills the GPU row, and the script never invents a number.

## Set it up

**On the computer running the agent** (once):

1. Settings › Webhooks › **From other machines** shows the address and the webhook token (turn on *Wi-Fi &
   Tailscale* in General if it is not there yet).
2. Settings › Pages: add a page from the **Servers** template. Optionally open the widget's options and list the
   servers by name (*Servers to show*), so a server that has never pushed still keeps its column — with *No data
   yet* — instead of none.

**On each server** (once per server):

```sh
# copy the script there, then fill in the three values (the token is in the agent's settings page)
scp docs/phonebox-server-push.py your-server:~/bin/
ssh your-server
PHONEBOX_URL=https://this-pc:8766 PHONEBOX_TOKEN=<webhook token> python3 ~/bin/phonebox-server-push.py
```

That one run collects once, pushes once and prints what it sent — check it, then keep it alive with a timer:

```cron
# crontab -e on the server (every 15 s is plenty; the widget marks a server stale after 90 s)
* * * * * PHONEBOX_URL=https://this-pc:8766 PHONEBOX_TOKEN=<webhook token> python3 ~/bin/phonebox-server-push.py >/dev/null 2>&1
```

…or a systemd timer, `~/.config/systemd/user/phonebox-server-push.service`:

```ini
[Unit]
Description=Push this server's numbers to the PhoneBox agent

[Service]
Type=oneshot
Environment=PHONEBOX_URL=https://this-pc:8766
Environment=PHONEBOX_TOKEN=<webhook token>
ExecStart=/usr/bin/python3 %h/bin/phonebox-server-push.py
```

and `phonebox-server-push.timer`:

```ini
[Unit]
Description=Push to PhoneBox every 15 seconds

[Timer]
OnBootSec=30
OnUnitActiveSec=15

[Install]
WantedBy=timers.target
```

`systemctl --user daemon-reload && systemctl --user enable --now phonebox-server-push.timer`.

Every setting also works as a command-line flag (`--url`, `--token`, `--name`, `--key`, `--ttl`, `--interval`,
`--loop`, `--ca`); `--loop` stays in the foreground instead of pushing once, for a service that runs on its own.
The push key defaults to `server-<host name>` (`--key` overrides it); the widget shows every key that starts with
`server-`, so the five names need no configuration. The LAN port's certificate is self-signed, exactly as the
phone's is, so the script does not check it (as the settings page's `curl -k` example); `--ca` / `PHONEBOX_CA_BUNDLE`
checks it against your own CA. Each run appends one line to `~/.config/phonebox-server-push/last-push.log`.

## How a stopped server looks

The widget never freezes a number: when a server's last push is older than the *Mark stale after* option (90 s by
default), its column goes dim and says how old the numbers are (*5 min ago*). When the value's `ttl` passes — or a
named server has never pushed — the column says **No data yet**. A server comes back by itself: the next push
replaces the value and the column lights up again.
