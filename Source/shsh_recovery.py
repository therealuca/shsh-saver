"""Read Recovery and DFU device information without changing device mode."""

import ctypes as c
from ctypes import wintypes as w
import os
import re
import sys

from shsh_device import APP_FILES


MODES = {
    0x1280: "Recovery", 0x1281: "Recovery", 0x1282: "Recovery", 0x1283: "Recovery",
    0x1227: "DFU", 0xF014: "Port DFU",
}
APPLE_USB_ID = re.compile(r"^USB\\VID_05AC&PID_([0-9A-F]{4})\\(.*)$", re.IGNORECASE)
ECID_IN_ID = re.compile(r"(?<![0-9A-F])ECID[:=_-]+([0-9A-F]+)(?![0-9A-F])", re.IGNORECASE)


class DeviceRecord(c.Structure):
    _fields_ = [
        ("product", c.c_char_p), ("hardware_model", c.c_char_p),
        ("board_id", c.c_uint), ("chip_id", c.c_uint), ("name", c.c_char_p),
    ]


class DeviceInfo(c.Structure):
    # Prefix of irecv_device_info in the bundled libirecovery 1.4 header.
    _fields_ = [(key, c.c_uint) for key in ("cpid", "cprv", "cpfm", "scep", "bdid")] + [("ecid", c.c_uint64)]


class DevInfoData(c.Structure):
    _fields_ = [
        ("cbSize", w.DWORD), ("class_guid", c.c_ubyte * 16),
        ("device_instance", w.DWORD), ("reserved", c.c_void_p),
    ]


def windows_device_ids():
    setup = c.WinDLL("setupapi", use_last_error=True)
    pointer = c.POINTER(DevInfoData)
    setup.SetupDiGetClassDevsW.argtypes = [c.c_void_p, w.LPCWSTR, w.HWND, w.DWORD]
    setup.SetupDiGetClassDevsW.restype = w.HANDLE
    setup.SetupDiEnumDeviceInfo.argtypes = [w.HANDLE, w.DWORD, pointer]
    setup.SetupDiEnumDeviceInfo.restype = w.BOOL
    setup.SetupDiGetDeviceInstanceIdW.argtypes = [w.HANDLE, pointer, w.LPWSTR, w.DWORD, c.c_void_p]
    setup.SetupDiGetDeviceInstanceIdW.restype = w.BOOL
    setup.SetupDiDestroyDeviceInfoList.argtypes = [w.HANDLE]
    setup.SetupDiDestroyDeviceInfoList.restype = w.BOOL
    present_and_all_classes = 0x2 | 0x4
    devices = setup.SetupDiGetClassDevsW(None, "USB", None, present_and_all_classes)
    if devices in (None, c.c_void_p(-1).value):
        raise c.WinError(c.get_last_error())

    try:
        data = DevInfoData(cbSize=c.sizeof(DevInfoData))
        path = c.create_unicode_buffer(512)
        index = 0
        while setup.SetupDiEnumDeviceInfo(devices, index, c.byref(data)):
            if setup.SetupDiGetDeviceInstanceIdW(devices, c.byref(data), path, len(path), None):
                yield path.value
            index += 1
        if c.get_last_error() != 259:  # ERROR_NO_MORE_ITEMS
            raise c.WinError(c.get_last_error())
    finally:
        setup.SetupDiDestroyDeviceInfoList(devices)


def format_ecid(value):
    return f"0x{value:X}" if value else None


def device_from_usb_id(path):
    match = APPLE_USB_ID.fullmatch(path)
    if match is None or (mode := MODES.get(int(match[1], 16))) is None:
        return None
    ecid = ECID_IN_ID.search(match[2])
    return {"mode": mode, "model": None, "product": None, "ecid": format_ecid(int(ecid[1], 16)) if ecid else None}


def read_libirecovery(target=0):
    directory = APP_FILES / "shsh-tools" / "bin"
    with os.add_dll_directory(str(directory)):
        library = c.CDLL(str(directory / "libirecovery-1.0.dll"))

    client_type = c.c_void_p
    record_type = c.POINTER(DeviceRecord)
    library.irecv_open_with_ecid.argtypes = [c.POINTER(client_type), c.c_uint64]
    library.irecv_open_with_ecid.restype = c.c_int
    library.irecv_get_mode.argtypes = [client_type, c.POINTER(c.c_int)]
    library.irecv_get_mode.restype = c.c_int
    library.irecv_get_device_info.argtypes = [client_type]
    library.irecv_get_device_info.restype = c.POINTER(DeviceInfo)
    library.irecv_devices_get_device_by_client.argtypes = [client_type, c.POINTER(record_type)]
    library.irecv_devices_get_device_by_client.restype = c.c_int
    library.irecv_close.argtypes = [client_type]
    library.irecv_close.restype = c.c_int

    client = client_type()
    if library.irecv_open_with_ecid(c.byref(client), target) != 0 or not client:
        return None
    try:
        value = c.c_int()
        if library.irecv_get_mode(client, c.byref(value)) != 0 or value.value not in MODES:
            return None
        info = library.irecv_get_device_info(client)
        record = record_type()
        name = product = None
        if library.irecv_devices_get_device_by_client(client, c.byref(record)) == 0 and record:
            item = record.contents
            name = item.name.decode("utf-8",errors="replace") if item.name else None
            product = item.product.decode("utf-8",errors="replace") if item.product else None
        return {"mode": MODES[value.value], "model": name, "product": product,
                "ecid": format_ecid(info.contents.ecid) if info else None}
    finally:
        library.irecv_close(client)


def read_recovery_devices():
    if sys.platform != "win32":
        return []
    try:
        usb_devices = [device for path in windows_device_ids() if (device := device_from_usb_id(path)) is not None]
    except OSError:
        usb_devices = None
    if usb_devices == []:
        return []

    # Windows can identify the mode even when the USB driver refuses an identity read.
    results = usb_devices or []
    target_ecids = [int(device["ecid"],16) for device in results if device["ecid"]]
    if not results or any(not device["ecid"] for device in results):
        target_ecids.insert(0,0)
    for target in dict.fromkeys(target_ecids):
        try:
            detail = read_libirecovery(target)
        except (AttributeError, OSError):
            break
        if detail is None:
            continue
        exact = next((index for index, device in enumerate(results)
                      if detail["ecid"] and device["ecid"] == detail["ecid"]), None)
        if exact is None:
            exact = next((index for index, device in enumerate(results)
                          if device["mode"] == detail["mode"] and not device["ecid"]), None)
        if exact is None:
            results.append(detail)
        else:
            results[exact] = detail
    return results
