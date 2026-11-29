"""Shared USB, firmware catalog and IPSW operations."""

from dataclasses import dataclass
import hashlib
import json
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
from urllib.parse import quote, urlsplit
from urllib.request import urlopen
import zipfile


APP_FILES = Path(getattr(sys, "_MEIPASS", Path(__file__).parent))


@dataclass(frozen=True)
class Device:
    udid: str
    product: str
    version: str
    build: str
    serial: str | None
    imei: str | int | None
    name: str | None = None
    device_class: str | None = None


@dataclass(frozen=True)
class Firmware:
    version: str
    build: str
    url: str
    size: int
    sha1: str


def run_tool(name, *args, timeout=20):
    tool = APP_FILES / "shsh-tools" / "bin" / f"{name}.exe"
    result = subprocess.run(
        [str(tool), *args], capture_output=True, stdin=subprocess.DEVNULL,
        timeout=timeout, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if result.returncode:
        detail = (result.stderr or result.stdout).decode(errors="replace").strip()
        raise RuntimeError(detail or f"{name} exited with code {result.returncode}.")
    return result.stdout


def detect_devices():
    devices, errors = [], []
    for udid in dict.fromkeys(run_tool("idevice_id", "--list").decode().split()):
        try:
            info = plistlib.loads(run_tool("ideviceinfo", "--xml", "--udid", udid))
            devices.append(Device(
                udid=udid,
                product=info["ProductType"],
                version=info["ProductVersion"],
                build=info["BuildVersion"],
                serial=info.get("SerialNumber"),
                imei=info.get("InternationalMobileEquipmentIdentity"),
                name=info.get("DeviceName"),
                device_class=info.get("DeviceClass"),
            ))
        except (RuntimeError, KeyError, ValueError, OSError, subprocess.TimeoutExpired):
            errors.append(udid)
    return devices, len(errors)


def read_usb_plist(tool, *args):
    try:
        return plistlib.loads(run_tool(tool, *args, timeout=5))
    except (RuntimeError, ValueError, OSError, subprocess.TimeoutExpired):
        return None


def sleep_device(udid):
    # Use the selected device explicitly, even when several are connected.
    result = run_tool("idevicediagnostics", "-u", udid, "sleep", timeout=10)
    message = result.decode(errors="replace").strip()
    if message.startswith("ERROR:"):
        raise RuntimeError(message)


def find_my_status(udid):
    associated = read_usb_plist("ideviceinfo", "-x", "-u", udid, "-q", "com.apple.fmip", "-k", "IsAssociated")
    if associated is True:
        return "On"
    if associated is False:
        return "Off"
    return "Unavailable"


def battery_metrics(data):
    if not isinstance(data, dict):
        return None, None, False
    nested = data.get("BatteryData")
    if isinstance(nested, dict):
        data = {**nested, **data}

    cycles = data.get("CycleCount")
    cycles = cycles if type(cycles) is int and cycles >= 0 else None
    reported = data.get("MaximumCapacityPercent")
    if type(reported) is int and 0 < reported <= 100:
        return reported, cycles, False

    design = data.get("DesignCapacity")
    if type(design) is int and design > 100:
        for key in ("NominalChargeCapacity", "AppleRawMaxCapacity", "FullChargeCapacity"):
            current = data.get(key)
            # Some devices report FullChargeCapacity on a percentage scale alongside design in mAh.
            if type(current) is int and 100 < current <= design * 1.25:
                return min(100, round(current * 100 / design)), cycles, True
    return None, cycles, False


def battery_details(udid):
    cycles = None
    best_health, best_estimated = None, False
    for command, argument, key in (
        ("ioregentry", "AppleSmartBattery", "IORegistry"),
        ("ioregentry", "AppleARMPMUCharger", "IORegistry"),
        ("diagnostics", "GasGauge", "GasGauge"),
    ):
        data = read_usb_plist("idevicediagnostics", "-u", udid, command, argument)
        health, count, estimated = battery_metrics(data.get(key) if isinstance(data, dict) else None)
        if cycles is None:
            cycles = count
        if health is not None and cycles is not None:
            return {"health": health, "cycles": cycles, "estimated": estimated}
        if health is not None and best_health is None:
            best_health, best_estimated = health, estimated
        if best_health is not None and cycles is not None:
            break
    return {"health": best_health, "cycles": cycles, "estimated": best_estimated}


def battery_status(udid):
    details = battery_details(udid)
    health, cycles = details["health"], details["cycles"]
    if health is not None:
        label = f"{health}%" + (" estimated" if details["estimated"] else " maximum capacity")
        return f"{label} · {cycles:,} cycles" if cycles is not None else label
    return f"Health unavailable · {cycles:,} cycles" if cycles is not None else "Unavailable"


def read_device_telemetry(udid):
    battery = read_usb_plist("ideviceinfo", "-x", "-u", udid, "-q", "com.apple.mobile.battery")
    storage = read_usb_plist("ideviceinfo", "-x", "-u", udid, "-q", "com.apple.disk_usage")
    battery = battery if isinstance(battery, dict) else {}
    storage = storage if isinstance(storage, dict) else {}
    charge = battery.get("BatteryCurrentCapacity")
    charging = battery.get("BatteryIsCharging")
    charge = charge if type(charge) is int and 0 <= charge <= 100 else None
    charging = bool(charging) if type(charging) is bool or type(charging) is int and charging in (0, 1) else None
    total = storage.get("TotalDataCapacity")
    total = total if type(total) is int and total > 0 else None
    available = next(
        (value for key in ("AmountDataAvailable", "TotalDataAvailable")
         if type(value := storage.get(key)) is int and value >= 0 and (total is None or value <= total)),
        None,
    )
    return {"charge": charge, "charging": charging, "storage_free": available, "storage_total": total}


def firmware_catalog(device):
    url = f"https://api.ipsw.me/v4/device/{quote(device.product, safe=',')}?type=ipsw"
    with urlopen(url, timeout=20) as response:
        catalog = json.load(response)
    signed = [
        Firmware(item["version"], item["buildid"], item["url"], item["filesize"], item.get("sha1sum", ""))
        for item in catalog["firmwares"] if item.get("signed") is True
    ]
    signed.sort(key=lambda item: item.build != device.build)
    installed = next((item for item in catalog["firmwares"] if item["buildid"] == device.build), None)
    return catalog.get("name", device.product), signed, installed


def apple_url(url):
    parsed = urlsplit(url)
    host = parsed.hostname or ""
    return parsed.scheme == "https" and (host.endswith(".apple.com") or host.endswith(".cdn-apple.com"))


def download_firmware(firmware, target, cancel, events):
    if not apple_url(firmware.url):
        raise RuntimeError("The firmware catalog did not supply an HTTPS Apple download URL.")
    if firmware.size > shutil.disk_usage(target.parent).free:
        raise RuntimeError("There is not enough free space in the Windows temporary folder for this IPSW.")
    checksum = hashlib.sha1(usedforsecurity=False)
    with urlopen(firmware.url, timeout=30) as response, target.open("wb") as output:
        if not apple_url(response.geturl()):
            raise RuntimeError("The firmware download redirected outside Apple's servers.")
        received, previous = 0, -1
        while chunk := response.read(1024 * 1024):
            if cancel.is_set():
                raise InterruptedError("Firmware download canceled.")
            output.write(chunk)
            checksum.update(chunk)
            received += len(chunk)
            percent = min(100, int(received * 100 / firmware.size)) if firmware.size else 0
            if percent != previous:
                events.put(("progress", percent))
                previous = percent
    if (firmware.size and received != firmware.size) or (
        firmware.sha1 and checksum.hexdigest().lower() != firmware.sha1.lower()
    ):
        raise RuntimeError("The IPSW download failed its size or checksum check.")


def verify_ipsw(path, device, build):
    with zipfile.ZipFile(path) as archive:
        manifest = plistlib.loads(archive.read("BuildManifest.plist"))
    if manifest.get("ProductBuildVersion") != build or device.product not in manifest.get("SupportedProductTypes", []):
        raise ValueError(f"This IPSW does not match {device.product} build {build}.")
