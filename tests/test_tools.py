"""python -m unittest discover tests   (aucun materiel necessaire)"""
import argparse
import http.server
import json
import pathlib
import re
import shutil
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse

ROOT = pathlib.Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import build_table  # noqa: E402
import confero_test  # noqa: E402

TOKEN = "08b64f33-01f2-400a-865b-af552da01c94"


class FakeConfero:
    """Systeme simule, d'apres la specification Confero 7.21 G4. Pas de licence reunion."""

    def __init__(self):
        self.condition = threading.Condition()
        self.seats = {n: {"seatNumber": n, "microphoneOn": False, "requestingToSpeak": n == 3,
                          "role": "chairperson" if n == 1 else "delegate"} for n in (1, 2, 3, 7)}
        self.gain, self.recording, self.events, self.next_id, self.log = -100, "idle", [], 1, []
        self.role_as_text = False
        self.levels = {"a": (12, 64), "b": (0, 0)}
        self.settings = {"microphoneMode": "request", "maximumNumberOfSpeakers": 3,
                         "options": {"switchOffAllowed": True}}

    def emit(self, module, name, data):
        self.events.append({"id": self.next_id, "discontinuity": False, "module": module, "name": name, "data": data})
        self.next_id += 1
        self.condition.notify_all()

    def speakers(self):
        return [n for n, seat in self.seats.items() if seat["microphoneOn"]]

    def requests(self):
        return [n for n, seat in self.seats.items() if seat["requestingToSpeak"]]

    def set_seat(self, number, on, request):
        self.seats[number].update(microphoneOn=on, requestingToSpeak=request)
        self.emit("Discussion", "SeatChanged", dict(self.seats[number]))
        self.emit("Discussion", "SpeakersChanged", self.speakers())
        self.emit("Discussion", "RequestsChanged", self.requests())

    def device(self, serial, source="battery"):
        a, b = self.levels[serial]
        return {"serial": serial, "state": "online", "deviceType": "confideaG4Flex", "firmwareVersion": "7.4.1",
                "powerState": {"powerSource": source, "batteryStatus": {
                    "runtimeToEmpty": max(a, b) * 6,
                    "details": [{"slotName": "slotA", "percentage": a}, {"slotName": "slotB", "percentage": b}]}}}

    def handle(self, method, path, query, body):
        """Renvoie (code, corps)."""
        if path == "notification/events":
            wanted, end = query["include-filter"][0].split(","), time.monotonic() + 2
            minimum = int(query.get("minimum-id", [self.next_id])[0])
            while True:
                for event in self.events:
                    if event["id"] >= minimum and event["module"] in wanted:
                        return 200, event
                if time.monotonic() >= end:
                    return 204, None
                self.condition.wait(0.1)
        self.log.append((method, path, body))
        seat = re.fullmatch("discussion/seats/([0-9]+)", path)
        if seat:
            number = int(seat.group(1))
            if number not in self.seats:
                return 400, {}
            if method == "PUT":
                if "requestingToSpeak" not in body:
                    return 400, {}
                self.set_seat(number, body["microphoneOn"], body["requestingToSpeak"])
                return 204, None
            return 200, self.seats[number]
        if path == "discussion/seats":
            return 200, list(self.seats.values())
        if path in ("discussion/speakers", "discussion/speakers/delegates") and method == "DELETE":
            for number in self.speakers():
                if path.endswith("speakers") or self.seats[number]["role"] == "delegate":
                    self.set_seat(number, False, False)
            return 204, None
        if path == "discussion/speakers":
            return 200, self.speakers()
        if path == "discussion/requests":
            if method == "DELETE":
                for number in self.requests():
                    self.set_seat(number, self.seats[number]["microphoneOn"], False)
                return 204, None
            return 200, self.requests()
        if path == "discussion/settings":
            if method == "PUT":
                self.settings = body
                self.emit("Discussion", "SettingsChanged", body)
                return 204, None
            return 200, self.settings
        if path == "audio/loudspeakervolume":
            if method == "PUT":
                self.gain = body["gain"]
                self.emit("Audio", "LoudspeakerVolumeChanged", {"gain": self.gain})
                return 204, None
            return 200, {"gain": self.gain}
        if path == "recording/state":
            if method == "PUT":
                self.recording = body["state"]
                self.emit("Recording", "StateChanged", {"state": self.recording})
                return 204, None
            return 200, {"state": self.recording}
        role = re.fullmatch("room/seats/([0-9]+)", path)
        if role and method == "PATCH":
            if isinstance(body, str) != self.role_as_text:
                return 400, {}
            self.seats[int(role.group(1))]["role"] = body if self.role_as_text else body["role"]
            self.emit("Discussion", "SeatChanged", dict(self.seats[int(role.group(1))]))
            return 204, None
        if path == "room/seats/discussion":
            return 200, [{"seatNumber": 2, "state": "online", "units": ["a"], "capabilities": []},
                         {"seatNumber": 7, "state": "online", "units": ["b"], "capabilities": []}]
        if path == "device/devices":
            return 200, [self.device("a"), self.device("b"), dict(self.device("a"), serial="c", state="offline"),
                         {"serial": "w", "state": "online", "deviceType": "confideaWapG4",
                          "powerState": {"powerSource": "poe"}, "softwareVersion": "7.21.0-1"}]
        return (405 if path == "meeting" else 204 if method == "POST" else 404), None


class Handler(http.server.BaseHTTPRequestHandler):
    def answer(self):
        parts = urllib.parse.urlsplit(self.path)
        length = int(self.headers.get("Content-Length") or 0)
        body = json.loads(self.rfile.read(length)) if length else None
        if self.headers.get("Authorization") != "Bearer " + TOKEN:
            code, reply = 401, None
        else:
            with self.server.system.condition:
                code, reply = self.server.system.handle(self.command, parts.path[5:],
                                                        urllib.parse.parse_qs(parts.query), body)
        data = json.dumps(reply).encode() if reply is not None else b""
        self.send_response(code)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    do_GET = do_PATCH = do_PUT = do_POST = do_DELETE = answer

    def log_message(self, *args):
        pass


def serve(port=0):
    server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Handler)
    server.daemon_threads, server.system = True, FakeConfero()
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


class ToolsTest(unittest.TestCase):
    def setUp(self):
        self.server = serve()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)

    def run_test(self, **changes):
        values = dict(ip="127.0.0.1", port=self.server.server_address[1], token=TOKEN, context=None,
                      connection="http", model="Confidea WAP G4 Dante", year=2021, firmware=None,
                      seat=2, role=3, recording=True, reboot=False)
        values.update(changes)
        return confero_test.run(argparse.Namespace(**values))

    def test_measures_and_restores(self):
        system = self.server.system
        before = json.dumps([system.seats, system.gain, system.recording, system.settings])
        result = self.run_test()
        self.assertEqual(before, json.dumps([system.seats, system.gain, system.recording, system.settings]))
        for name in ("Seats", "Microphone on", "Microphone off", "Volume", "Discussion settings",
                     "Recording", "Devices", "Batteries", "Seat role", "Notifications"):
            self.assertEqual("ok", result["commands"][name], name)
        self.assertEqual("7.21.0-1", result["firmware"])
        self.assertEqual("refused 405", result["commands"]["Meeting status"])
        self.assertLess(result["timings"]["mic_on_ms"], 500)
        self.assertNotIn(TOKEN, json.dumps(result))

    def test_microphones_untouched_without_seat(self):
        self.run_test(seat=None, role=None, recording=False)
        self.assertFalse([entry for entry in self.server.system.log if entry[0] == "PUT" and "seats" in entry[1]])

    def test_role_sent_as_text(self):
        self.server.system.role_as_text = True
        self.assertEqual("ok", self.run_test()["commands"]["Seat role"])
        self.assertEqual("delegate", self.server.system.seats[3]["role"])

    def test_wrong_token(self):
        with self.assertRaises(confero_test.Refused):
            self.run_test(token="bad")

    def test_table(self):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            (root / "results").mkdir()
            shutil.copy(ROOT / "models.json", root)
            self.assertIn("Aucun système testé", build_table.build(root))
            (root / "results/a.json").write_text(json.dumps(self.run_test()))
            page = build_table.build(root)
        self.assertIn("| Confidea WAP G4 Dante | HTTP | 2021 | 7.21.0-1 |", page)
        self.assertIn("| Meeting status | ❌ 405 |", page)

    def test_committed_table_is_current(self):
        self.assertEqual(build_table.build(), (ROOT / "COMPATIBILITY.md").read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
