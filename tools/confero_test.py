#!/usr/bin/env python3
"""Teste un Confidea WAP G4 par l'API Confero et mesure ses temps de reponse.

  python tools/confero_test.py --ip 192.168.1.70 --model "Confidea WAP G4 Dante" \\
      --year 2021 --seat 1

Le jeton API est demande. --seat ouvre brievement le micro de cette place.
Le resultat est ecrit dans results/. Python 3.8+, aucune dependance.
"""
import argparse
import datetime
import getpass
import http.client
import json
import pathlib
import re
import ssl
import statistics
import threading
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
MODULES = "Discussion,Meeting,Recording,Audio"


class Refused(Exception):
    """L'API a repondu une erreur HTTP."""


class Api:
    def __init__(self, host, port, token, context=None):
        self.host, self.port, self.token, self.context = host, port, token, context
        self.times = []

    def send(self, method, path, body=None, timeout=5.0, timed=True):
        if self.context:
            link = http.client.HTTPSConnection(self.host, self.port, timeout=timeout, context=self.context)
        else:
            link = http.client.HTTPConnection(self.host, self.port, timeout=timeout)
        headers = {"Authorization": "Bearer " + self.token, "Accept": "application/json"}
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        start = time.monotonic()
        try:
            link.request(method, "/api/" + path, data, headers)
            reply = link.getresponse()
            content = reply.read()
        except http.client.HTTPException as error:
            raise OSError(str(error))
        finally:
            link.close()
        if timed:
            self.times.append((time.monotonic() - start) * 1000)
        if reply.status >= 400:
            raise Refused(str(reply.status))
        return json.loads(content) if content.strip() else None


class Events(threading.Thread):
    """Ecoute les notifications et note l'heure de chaque arrivee."""

    def __init__(self, api):
        super().__init__(daemon=True)
        self.api, self.items, self.condition, self.stopped = api, [], threading.Condition(), False
        self.working = False

    def run(self):
        next_id = None
        while not self.stopped:
            path = "notification/events?include-filter=" + MODULES + ("&minimum-id=%d" % next_id if next_id else "")
            try:
                event = self.api.send("GET", path, timeout=60, timed=False)
            except (OSError, Refused, ValueError):
                time.sleep(1)
                continue
            with self.condition:
                self.working = True
                if event:
                    next_id = event["id"] + 1
                    self.items.append((time.monotonic(), event))
                self.condition.notify_all()

    def wait(self, since, test, limit=5):
        """Heure du premier evenement posterieur a since qui valide test, ou None."""
        end = time.monotonic() + limit
        with self.condition:
            while True:
                for moment, event in self.items:
                    if moment >= since and test(event):
                        return moment
                if time.monotonic() >= end:
                    return None
                self.condition.wait(max(0.01, end - time.monotonic()))


def outcome(action):
    try:
        return "ok" if action() else "ack"
    except Refused as error:
        return "refused " + str(error)
    except (OSError, ValueError, KeyError, TypeError):
        return "no_response"


def until(test, limit=5):
    end = time.monotonic() + limit
    while time.monotonic() < end:
        if test():
            return True
        time.sleep(0.1)
    return False


def test_microphone(api, events, seat, commands, timings):
    path = "discussion/seats/%d" % seat
    original = api.send("GET", path)
    if original["microphoneOn"]:
        raise SystemExit("Le micro %d est deja ouvert : choisir une autre place." % seat)

    def switch(on):
        start = time.monotonic()
        api.send("PUT", path, {"microphoneOn": on, "requestingToSpeak": False})
        moment = events.wait(start, lambda e: e["name"] == "SeatChanged" and e["module"] == "Discussion"
                             and e["data"]["seatNumber"] == seat and e["data"]["microphoneOn"] == on)
        if moment:
            timings["mic_on_ms" if on else "mic_off_ms"] = round((moment - start) * 1000)
        return until(lambda: api.send("GET", path)["microphoneOn"] == on)
    try:
        commands["Microphone on"] = outcome(lambda: switch(True))
        time.sleep(0.5)
    finally:
        commands["Microphone off"] = outcome(lambda: switch(False))


def test_volume(api, timings, events):
    original = api.send("GET", "audio/loudspeakervolume")["gain"]
    start = time.monotonic()
    try:
        api.send("PUT", "audio/loudspeakervolume", {"gain": original - 10})      # 1 dB plus bas
        moment = events.wait(start, lambda e: e["name"] == "LoudspeakerVolumeChanged")
        if moment:
            timings["volume_ms"] = round((moment - start) * 1000)
        return until(lambda: api.send("GET", "audio/loudspeakervolume")["gain"] == original - 10)
    finally:
        api.send("PUT", "audio/loudspeakervolume", {"gain": original})


def test_settings(api):
    settings = api.send("GET", "discussion/settings")
    api.send("PUT", "discussion/settings", settings)          # memes valeurs : rien ne change
    return api.send("GET", "discussion/settings") == settings


def test_role(api, seat):
    def read():
        return next(s["role"] for s in api.send("GET", "discussion/seats") if s["seatNumber"] == seat)

    def write(role):
        try:
            api.send("PATCH", "room/seats/%d" % seat, {"role": role})
        except Refused as error:
            if str(error) != "400":
                raise
            api.send("PATCH", "room/seats/%d" % seat, role)
    original = read()
    other = "vip" if original != "vip" else "delegate"
    try:
        write(other)
        return until(lambda: read() == other)
    finally:
        write(original)


def test_batteries(api):
    """Vrai si au moins un poste en ligne donne une charge."""
    details = [level["percentage"] for device in api.send("GET", "device/devices") if device["state"] == "online"
               for level in device.get("powerState", {}).get("batteryStatus", {}).get("details", [])]
    return any(details)


def software_version(api):
    try:
        return next((d.get("softwareVersion") for d in api.send("GET", "device/devices")
                     if d.get("deviceType") == "confideaWapG4"), None)
    except Refused:
        return None


def test_recording(api):
    if api.send("GET", "recording/state")["state"] != "idle":
        raise SystemExit("Un enregistrement est en cours.")
    try:
        api.send("PUT", "recording/state", {"state": "recording"})
        return until(lambda: api.send("GET", "recording/state")["state"] == "recording")
    finally:
        api.send("PUT", "recording/state", {"state": "idle"})


def test_reboot(api, commands, timings):
    start = time.monotonic()
    commands["Reboot"] = outcome(lambda: api.send("POST", "system/reboot"))
    if commands["Reboot"].startswith("refused"):
        return

    def answers():
        try:
            api.send("GET", "discussion/seats", timeout=1, timed=False)
            return True
        except (OSError, Refused, ValueError):
            return False
    if until(lambda: not answers(), 60) and until(answers, 600):
        timings["reboot_s"] = round(time.monotonic() - start)
        commands["Reboot"] = "ok"


def run(args):
    api = Api(args.ip, args.port, args.token, args.context)
    commands, timings = {}, {}
    seats = api.send("GET", "discussion/seats")
    commands["Seats"] = "ok"
    firmware = args.firmware or software_version(api) or "inconnu"
    events = Events(api)
    events.start()
    time.sleep(0.5)

    for name, path in (("Speakers", "discussion/speakers"), ("Requests", "discussion/requests"),
                       ("Devices", "device/devices"), ("Meeting status", "meeting")):
        commands[name] = outcome(lambda: api.send("GET", path) is not None or name in ("Speakers", "Requests"))
    commands["Discussion settings"] = outcome(lambda: test_settings(api))
    commands["Volume"] = outcome(lambda: test_volume(api, timings, events))
    commands["Batteries"] = outcome(lambda: test_batteries(api))
    if args.role:
        commands["Seat role"] = outcome(lambda: test_role(api, args.role))
    if args.seat:
        test_microphone(api, events, args.seat, commands, timings)
    if args.recording:
        commands["Recording"] = outcome(lambda: test_recording(api))
    commands["Notifications"] = "ok" if events.items else "no_response"
    timings["response_ms"] = round(statistics.median(api.times))
    events.stopped = True
    if args.reboot:
        test_reboot(api, commands, timings)

    return {"model": args.model, "year": args.year, "connection": args.connection, "firmware": firmware,
            "seats": len(seats), "date": datetime.date.today().isoformat(), "timings": timings, "commands": commands}


def main():
    parser = argparse.ArgumentParser(description="Test d'un Confidea WAP G4")
    parser.add_argument("--ip", required=True)
    parser.add_argument("--connection", choices=("http", "https"), default="http")
    parser.add_argument("--port", type=int, help="defaut : 9080 en HTTP, 9443 en HTTPS")
    parser.add_argument("--ca", help="certificat auto-signe du WAP, au format PEM")
    parser.add_argument("--model", required=True)
    parser.add_argument("--year", type=int, required=True, help="annee du materiel")
    parser.add_argument("--firmware", help="version Confero, lue sur le WAP si absente")
    parser.add_argument("--role", type=int, help="place dont le role sera change puis retabli")
    parser.add_argument("--seat", type=int, help="place dont le micro sera ouvert brievement")
    parser.add_argument("--recording", action="store_true", help="demarre puis arrete un enregistrement")
    parser.add_argument("--reboot", action="store_true", help="redemarre le WAP et mesure la duree")
    parser.add_argument("--output", type=pathlib.Path, default=ROOT / "results")
    args = parser.parse_args()
    args.port = args.port or (9443 if args.connection == "https" else 9080)
    args.context = ssl.create_default_context(cafile=args.ca) if args.connection == "https" else None
    args.token = getpass.getpass("Jeton API : ").strip()

    try:
        result = run(args)
    except Refused as error:
        raise SystemExit("Acces refuse par Confero : HTTP %s" % error)
    except (OSError, ValueError) as error:
        raise SystemExit("Echec du test : %s" % error)
    name = "_".join((result["model"], result["firmware"], result["connection"], result["date"]))
    path = args.output / (re.sub(r"[^A-Za-z0-9._-]+", "-", name) + ".json")
    path.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(result, indent=2, ensure_ascii=False))
    print("\nEnregistre :", path)


if __name__ == "__main__":
    main()
