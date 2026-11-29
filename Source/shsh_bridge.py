"""Line-oriented commands for the Windows frontend. All USB and network I/O runs here."""

from dataclasses import asdict
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event, Lock, Thread

from save_shsh import save_ticket
from shsh_device import (
    APP_FILES, Device, Firmware, battery_details, detect_devices, download_firmware,
    find_my_status, firmware_catalog, read_device_telemetry, sleep_device, verify_ipsw,
)
from shsh_recovery import read_recovery_devices
from shsh_profile import send_profile_over_usb


class Bridge:
    def __init__(self):
        self.cancel = Event()
        self.output_lock = Lock()
        self.worker = None
        self.request_id = None

    def send(self, kind, data=None):
        with self.output_lock:
            print(json.dumps({"kind": kind, "data": data}), flush=True)

    def put(self, event):
        self.send(*event)

    def run(self):
        for line in sys.stdin:
            try:
                command = json.loads(line)
                action = command["action"]
                if action == "cancel":
                    if command.get("id") == self.request_id:
                        self.cancel.set()
                elif self.worker is None:
                    self.cancel.clear()
                    self.request_id = command.get("id")
                    self.worker = Thread(target=self.execute, args=(action, command))
                    self.worker.start()
                else:
                    self.send("error", "An operation is already running.")
            except (KeyError, ValueError, TypeError):
                self.send("error", "Invalid request.")

    def execute(self, action, request):
        try:
            if action == "devices":
                recovery = read_recovery_devices()
                try:
                    devices, failures = detect_devices()
                except (OSError, RuntimeError, subprocess.TimeoutExpired):
                    if not recovery:
                        raise
                    devices, failures = [], 0
                kind, result = "devices", {
                    "devices": [asdict(device) for device in devices], "failures": failures, "recovery": recovery,
                }
            elif action == "dashboard":
                udid = request["udid"]
                self.send("telemetry", read_device_telemetry(udid))
                self.send("find_my", find_my_status(udid))
                kind, result = "dashboard", battery_details(udid)
            elif action == "catalog":
                device = Device(**request["device"])
                name, signed, installed = firmware_catalog(device)
                kind = "catalog"
                result = {"name": name, "signed": [asdict(item) for item in signed], "installed": installed}
            elif action == "save":
                kind, result = "saved", str(self.save(request))
            elif action == "sleep":
                sleep_device(request["udid"])
                kind, result = "sleep", None
            elif action == "profile":
                send_profile_over_usb(request["udid"])
                kind, result = "profile", None
            else:
                raise ValueError("Unknown request.")
        except Exception as error:
            kind, result = "error", " ".join(str(error).strip().splitlines()[-2:])[:330] or type(error).__name__
        self.request_id = None
        self.worker = None
        self.send(kind, result)

    def save(self, request):
        device = Device(**request["device"])
        firmware = Firmware(**request["firmware"]) if request.get("firmware") else None
        folder = Path(request["folder"])
        build = firmware.build if firmware else device.build

        def sign(ipsw):
            verify_ipsw(ipsw, device, build)
            folder.mkdir(parents=True, exist_ok=True)
            self.send("request", build)
            tool = APP_FILES / "shsh-tools" / "bin" / "idevicerestore.exe"
            return save_ticket(str(tool), device.udid, [str(ipsw)], folder, 180,
                               output_format=request["format"])

        if firmware is None:
            return sign(Path(request["local_ipsw"]))
        with TemporaryDirectory(prefix="shsh-ipsw-") as temporary:
            ipsw = Path(temporary) / "firmware.ipsw"
            download_firmware(firmware, ipsw, self.cancel, self)
            if self.cancel.is_set():
                raise InterruptedError("Firmware download canceled.")
            return sign(ipsw)


if __name__ == "__main__":
    Bridge().run()
