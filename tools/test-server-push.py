"""Checks of docs/phonebox-server-push.py (the Remote servers push script) against fake readings and a fake agent.

Uses only the Python standard library: python3 tools/test-server-push.py
"""
import importlib.util
import json
import socket
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock

PUSH = Path(__file__).resolve().parents[1] / "docs" / "phonebox-server-push.py"
spec = importlib.util.spec_from_file_location("phonebox_server_push", PUSH)
push_mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(push_mod)

# the log line would otherwise land in the real ~/.config on a test run
push_mod.log = lambda *_args: None


class SlugTest(unittest.TestCase):
    def test_slug_is_the_widget_rule(self):
        self.assertEqual(push_mod.slug("Rogue One"), "rogue-one")
        self.assertEqual(push_mod.slug("ADA"), "ada")
        self.assertEqual(push_mod.slug("  Ahsoka_2! "), "ahsoka-2")
        self.assertEqual(push_mod.slug("Mandalorian"), "mandalorian")

    def test_default_key_from_host_name(self):
        with mock.patch.object(socket, "gethostname", return_value="Yoda"):
            self.assertEqual(push_mod.default_key(), "server-yoda")
        with mock.patch.object(socket, "gethostname", return_value="!!!"):
            self.assertEqual(push_mod.default_key(), "server-server")  # slug() empty: the word stays


class ProcStatTest(unittest.TestCase):
    def test_reads_the_first_cpu_line(self):
        text = ("cpu  100 5 20 500 30 0 0 10 0 0\n"
                "cpu0 100 5 20 500 30 0 0 10 0 0\n"
                "intr 123\n")
        with mock.patch("builtins.open", mock.mock_open(read_data=text)):
            idle, total = push_mod.read_proc_stat()
        self.assertEqual((idle, total), (530, 665))  # idle + iowait; total sums every field

    def test_cpu_pct_between_two_samples(self):
        self.assertEqual(push_mod.cpu_pct((0, 0), (50, 100)), 50.0)
        self.assertEqual(push_mod.cpu_pct((0, 0), (100, 100)), 0.0)          # all idle: no load
        self.assertEqual(push_mod.cpu_pct((0, 0), (0, 100)), 100.0)
        self.assertIsNone(push_mod.cpu_pct((5, 5), (5, 5)))                    # counters did not move: no reading
        self.assertIsNone(push_mod.cpu_pct((10, 100), (0, 50)))               # counters went backwards

    def test_cpu_pct_clamps_a_broken_sample(self):
        self.assertEqual(push_mod.cpu_pct((0, 0), (-50, 100)), 100.0)         # idle went negative: clamp, never over 100


class MeminfoTest(unittest.TestCase):
    def test_used_is_total_minus_available(self):
        text = "MemTotal:       16777216 kB\nMemFree:        1000000 kB\nMemAvailable:   4194304 kB\n"
        with mock.patch("builtins.open", mock.mock_open(read_data=text)):
            used, total = push_mod.read_meminfo()
        self.assertEqual((used, total), (12.0, 16.0))  # 12 GiB used of 16 GiB, in GB as the panel shows them

    def test_missing_memavailable_counts_as_zero(self):
        text = "MemTotal:       8388608 kB\n"
        with mock.patch("builtins.open", mock.mock_open(read_data=text)):
            used, total = push_mod.read_meminfo()
        self.assertEqual((used, total), (8.0, 8.0))


class NvidiaTest(unittest.TestCase):
    def test_parses_the_first_card(self):
        out = push_mod.parse_nvidia("78, 4096, 24576, 65\n12, 100, 8192, 40\n")
        self.assertEqual(out, {"gpu": 78.0, "gpuMemUsed": 4.0, "gpuMemTotal": 24.0, "gpuTemp": 65})

    def test_ignores_a_card_that_does_not_answer(self):
        self.assertIsNone(push_mod.parse_nvidia(""))
        self.assertIsNone(push_mod.parse_nvidia("[NVIDIA-SMI] Failed to initialize NVML\n"))
        self.assertIsNone(push_mod.parse_nvidia("err, x, y, z\n"))

    def test_drops_an_unsensible_temperature_and_memory(self):
        self.assertEqual(push_mod.parse_nvidia("10, 0, 0, [N/A]\n"), {"gpu": 10.0})  # no memory, no temperature
        self.assertEqual(push_mod.parse_nvidia("10, 0, 0, 50\n"), {"gpu": 10.0, "gpuTemp": 50})
        self.assertNotIn("gpuTemp", push_mod.parse_nvidia("10, 1, 2, 999\n"))  # a temperature no card reports

    def test_read_gpu_survives_a_missing_nvidia_smi(self):
        self.assertIsNone(push_mod.read_gpu(run=lambda *a, **k: (_ for _ in ()).throw(FileNotFoundError(2, "no nvidia-smi"))))
        self.assertIsNone(push_mod.read_gpu(run=lambda *a, **k: (_ for _ in ()).throw(push_mod.subprocess.TimeoutExpired("nvidia-smi", 10))))

        class Done:
            returncode = 1
            stdout = ""

        self.assertIsNone(push_mod.read_gpu(run=lambda *a, **k: Done()))

    def test_read_gpu_reads_the_answer(self):
        class Done:
            returncode = 0
            stdout = "42, 2048, 12288, 71\n"

        self.assertEqual(push_mod.read_gpu(run=lambda *a, **k: Done()),
                         {"gpu": 42.0, "gpuMemUsed": 2.0, "gpuMemTotal": 12.0, "gpuTemp": 71})


class NetTest(unittest.TestCase):
    def test_sums_every_interface_but_the_loopback(self):
        text = ("Inter-Receive  |   compressed\n"
                " face |bytes    packets errs drop fifo frame     multicast\n"
                "  lo: 111 1 0 0 0 0 0 222 1 0 0 0 0 0 0 0\n"
                "eth0: 2000 10 0 0 0 0 0 3000 400 5 0 0 0 0 0 0\n"
                "wlan0: 500 2 0 0 0 0 0 600 70 1 0 0 0 0 0 0\n")
        with mock.patch("builtins.open", mock.mock_open(read_data=text)):
            self.assertEqual(push_mod.read_net_dev(), (2500, 470))

    def test_rate_between_two_samples(self):
        self.assertEqual(push_mod.net_rate((1000, 500), (6000, 800), 2.0), (2500, 150))
        self.assertEqual(push_mod.net_rate((6000, 800), (1000, 500), 2.0), (0, 0))  # counters reset: 0, not negative
        self.assertEqual(push_mod.net_rate((0, 0), (100, 100), 0), (0, 0))


class CollectTest(unittest.TestCase):
    def test_full_reading(self):
        waited = []
        samples = [(0, 0), (80, 100)]        # 80 of the 100 jiffies that passed were idle: 20% load
        net = [(1000, 200), (6000, 500)]     # 5000 bytes down and 300 up in the second
        payload = push_mod.collect("ADA", 300,
                                   read_stat=lambda: samples.pop(0),
                                   read_mem=lambda: (6.0, 16.0),
                                   read_net=lambda: net.pop(0),
                                   read_gpu_fn=lambda: {"gpu": 50.0},
                                   wait=waited.append, sample_sec=1.0)
        self.assertEqual(waited, [1.0])  # the CPU and network samples share the one wait between them
        self.assertEqual(payload, {"name": "ADA", "ttl": 300, "ramUsed": 6.0, "ramTotal": 16.0,
                                   "cpu": 20.0, "gpu": 50.0, "netDownBps": 5000, "netUpBps": 300})

    def test_a_reading_that_fails_leaves_its_field_out(self):
        def boom():
            raise OSError("no /proc here")

        payload = push_mod.collect("Yoda", 300, read_stat=boom, read_mem=boom, read_net=boom,
                                   read_gpu_fn=lambda: None, wait=lambda _s: None)
        self.assertEqual(payload, {"name": "Yoda", "ttl": 300})

    def test_a_cpu_that_did_not_move_leaves_the_field_out(self):
        payload = push_mod.collect("Yoda", 300, read_stat=lambda: (5, 100), read_mem=lambda: (1.0, 2.0),
                                   read_net=lambda: (0, 0), read_gpu_fn=lambda: None, wait=lambda _s: None)
        self.assertNotIn("cpu", payload)
        self.assertEqual((payload["netDownBps"], payload["netUpBps"]), (0, 0))  # an idle network is a reading of 0


class PushTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.seen = []

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_POST(self):
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                cls.seen.append({"path": self.path, "auth": self.headers.get("Authorization"),
                                 "type": self.headers.get("Content-Type"), "body": json.loads(body or b"null")})
                if "bad" in self.path:
                    answer, code = json.dumps({"error": "key must be 1-64 characters"}).encode(), 400
                else:
                    answer, code = json.dumps({"ok": True}).encode(), 200
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(answer)))
                self.end_headers()
                self.wfile.write(answer)

        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()
        cls.url = f"http://127.0.0.1:{cls.server.server_address[1]}"

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()

    def test_posts_the_payload_with_the_webhook_key(self):
        cls_seen = PushTest.seen
        cls_seen.clear()
        payload = {"name": "ADA", "cpu": 10.0, "ttl": 300}
        self.assertIsNone(push_mod.push(self.url, "tok", "server-ada", payload))
        self.assertEqual(len(cls_seen), 1)
        sent = cls_seen[0]
        self.assertEqual(sent["path"], "/api/push/server-ada")
        self.assertEqual(sent["auth"], "Bearer tok")
        self.assertEqual(sent["type"], "application/json")
        self.assertEqual(sent["body"], payload)

    def test_names_the_agents_answer(self):
        self.assertEqual(push_mod.push(self.url, "tok", "bad", {"cpu": 1}), "HTTP 400: key must be 1-64 characters")

    def test_rejects_a_bad_key_and_a_bad_address_without_network(self):
        self.assertIn("key", push_mod.push(self.url, "tok", "not a key!", {}))
        self.assertIn("http", push_mod.push("", "tok", "server-ada", {}))
        self.assertIn("http", push_mod.push("ftp://x", "tok", "server-ada", {}))

    def test_unreachable_agent_says_so(self):
        err = push_mod.push("http://127.0.0.1:1", "tok", "server-ada", {})
        self.assertTrue(err.startswith("unreachable:"), err)


class MainTest(unittest.TestCase):
    def test_without_address_or_token_it_exits_with_a_message(self):
        with mock.patch.dict("os.environ", {}, clear=False):
            self.assertEqual(push_mod.main(["--url", "", "--token", ""]), 2)

    def test_one_push_then_exit(self):
        pushed = []
        with mock.patch.object(push_mod, "collect", return_value={"name": "ADA", "cpu": 5.0}), \
             mock.patch.object(push_mod, "push", side_effect=lambda url, token, key, payload, ca=None: pushed.append((key, payload)) or None), \
             mock.patch.dict("os.environ", {}, clear=False):
            self.assertEqual(push_mod.main(["--url", "http://x:8766", "--token", "t", "--key", "server-ada", "--name", "ADA"]), 0)
        self.assertEqual(pushed, [("server-ada", {"name": "ADA", "cpu": 5.0})])


if __name__ == "__main__":
    unittest.main()
