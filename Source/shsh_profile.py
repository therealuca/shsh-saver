"""Submit the bundled profile through the paired device's interactive install service."""

from contextlib import ExitStack
import ctypes as c
import os
import plistlib

from shsh_device import APP_FILES


def bind(library, signature):
    name, arguments = signature
    function = getattr(library, name)
    function.argtypes = arguments
    function.restype = None if name in ("plist_free", "plist_mem_free") else c.c_int
    return function


def profile_result(reply):
    if isinstance(reply, dict) and reply.get("Status") == "Acknowledged":
        return
    chain = reply.get("ErrorChain") if isinstance(reply, dict) else None
    if isinstance(chain, list):
        for error in chain:
            if isinstance(error, dict) and isinstance(error.get("LocalizedDescription"), str):
                raise RuntimeError(error["LocalizedDescription"][:250])
    raise RuntimeError("The device did not accept this configuration profile.")


def send_profile_over_usb(udid):
    if not udid:
        raise ValueError("Select an unlocked USB device before sending the profile.")
    profile = (APP_FILES / "noota-26.mobileconfig").read_bytes()
    payload = plistlib.dumps({"RequestType": "InstallProfile", "Payload": profile})
    directory = APP_FILES / "shsh-tools" / "bin"
    pointer = c.c_void_p
    output = c.POINTER(pointer)

    with os.add_dll_directory(str(directory)):
        mobile = c.CDLL(str(directory / "libimobiledevice-1.0.dll"))
        plist = c.CDLL(str(directory / "libplist-2.0.dll"))

    signatures = (
        ("idevice_new_with_options", [output, c.c_char_p, c.c_int]),
        ("idevice_free", [pointer]),
        ("lockdownd_client_new_with_handshake", [pointer, output, c.c_char_p]),
        ("lockdownd_client_free", [pointer]),
        ("lockdownd_start_service", [pointer, c.c_char_p, output]),
        ("lockdownd_service_descriptor_free", [pointer]),
        ("property_list_service_client_new", [pointer, pointer, output]),
        ("property_list_service_client_free", [pointer]),
        ("property_list_service_send_xml_plist", [pointer, pointer]),
        ("property_list_service_receive_plist_with_timeout", [pointer, output, c.c_uint]),
    )
    mobile_api = {name: bind(mobile, (name, args)) for name, args in signatures}
    plist_free = bind(plist, ("plist_free", [pointer]))
    plist_mem_free = bind(plist, ("plist_mem_free", [pointer]))
    from_xml = bind(plist, ("plist_from_xml", [c.c_char_p, c.c_uint32, output]))
    to_xml = bind(plist, ("plist_to_xml", [pointer, output, c.POINTER(c.c_uint32)]))

    with ExitStack() as cleanup:
        def acquire(result, handle, release, message):
            if handle:
                cleanup.callback(release, handle)
            if result != 0 or not handle:
                raise RuntimeError(message)

        device, lockdown, service, client, request, response, xml = (pointer() for _ in range(7))
        acquire(mobile_api["idevice_new_with_options"](c.byref(device), udid.encode("ascii"), 2),
                device, mobile_api["idevice_free"], "The selected USB device is no longer available.")
        acquire(mobile_api["lockdownd_client_new_with_handshake"](device, c.byref(lockdown), b"LucaSHSHSaver"),
                lockdown, mobile_api["lockdownd_client_free"], "Unlock the device and trust this PC, then try again.")
        acquire(mobile_api["lockdownd_start_service"](lockdown, b"com.apple.mobile.MCInstall", c.byref(service)),
                service, mobile_api["lockdownd_service_descriptor_free"],
                "The device did not allow the profile service to start.")
        acquire(mobile_api["property_list_service_client_new"](device, service, c.byref(client)),
                client, mobile_api["property_list_service_client_free"], "Could not open the USB profile service.")
        acquire(from_xml(payload, len(payload), c.byref(request)), request, plist_free,
                "Could not prepare the profile request.")
        if mobile_api["property_list_service_send_xml_plist"](client, request) != 0:
            raise RuntimeError("The USB profile request could not be sent.")
        result = mobile_api["property_list_service_receive_plist_with_timeout"](client, c.byref(response), 120_000)
        acquire(result, response, plist_free,
                "The device did not reply in time. Check for a profile prompt on the device." if result == -5
                else "The device did not return a profile result.")
        size = c.c_uint32()
        acquire(to_xml(response, c.byref(xml), c.byref(size)), xml, plist_mem_free,
                "The device returned an unreadable profile result.")
        profile_result(plistlib.loads(c.string_at(xml, size.value)))
