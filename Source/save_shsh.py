"""Save Apple-issued SHSH signing tickets for supported USB-connected devices."""

import argparse
from contextlib import suppress
import gzip
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile


def save_ticket(restore_tool, udid, firmware, output, timeout, *, output_format="shsh"):
    if output_format not in ("shsh", "shsh2"):
        raise ValueError(f"Unsupported blob format: {output_format}")
    # A fresh working directory prevents the tool from reusing a cached ticket.
    with tempfile.TemporaryDirectory(prefix="shsh-") as work_dir:
        result = subprocess.run(
            [restore_tool, "--shsh", "--no-input", "--udid", udid, *firmware],
            cwd=work_dir,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            errors="replace",
            timeout=timeout,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        if result.returncode:
            raise RuntimeError(result.stdout.strip() or f"Tool exited with {result.returncode}.")

        blobs = list((Path(work_dir) / "shsh").glob("*.shsh"))
        if len(blobs) != 1:
            raise RuntimeError(result.stdout.strip() or "Expected one SHSH file.")

        blob = blobs[0]
        with gzip.open(blob, "rb") as compressed:
            ticket = plistlib.loads(compressed.read())
        if not isinstance(ticket, dict) or not ticket:
            raise RuntimeError("The SHSH file did not contain a TSS record.")

        if output_format == "shsh2":
            signed_ticket = ticket.get("ApImg4Ticket")
            if not isinstance(signed_ticket, bytes) or not signed_ticket:
                raise RuntimeError("Apple’s response did not contain an IMG4 ticket. Choose SHSH to save this record.")
            xml_ticket = plistlib.dumps(ticket, fmt=plistlib.FMT_XML, sort_keys=False)

        # Preserve separate requests even if the upstream filenames match.
        archive = Path(tempfile.mkdtemp(prefix="request-", dir=output))
        destination = archive / blob.with_suffix(f".{output_format}").name
        try:
            if output_format == "shsh":
                shutil.move(blob, destination)
            else:
                destination.write_bytes(xml_ticket)
        except OSError:
            with suppress(OSError):
                destination.unlink(missing_ok=True)
                archive.rmdir()
            raise
        return destination


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=Path("shsh-archive"))
    parser.add_argument("--ipsw", type=Path, help="Use this signed IPSW instead of the latest one for each model.")
    parser.add_argument("--timeout", type=int, default=1800, help="Maximum seconds per device (default: 1800).")
    args = parser.parse_args()
    if args.timeout <= 0:
        parser.error("--timeout must be positive.")
    if args.ipsw and (args.ipsw.suffix.lower() != ".ipsw" or not args.ipsw.is_file()):
        parser.error("--ipsw must point to a local .ipsw file.")

    list_tool = shutil.which("idevice_id")
    restore_tool = shutil.which("idevicerestore")
    if not list_tool or not restore_tool:
        parser.error("Put idevice_id and idevicerestore on PATH, using versions that support your devices.")

    try:
        inventory = subprocess.run(
            [list_tool, "--list"], capture_output=True, text=True, errors="replace", timeout=30
        )
        if inventory.returncode:
            raise RuntimeError(inventory.stderr.strip() or "Could not list USB devices.")

        devices = list(dict.fromkeys(line.strip() for line in inventory.stdout.splitlines() if line.strip()))
        if any(not re.fullmatch(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{16}|[0-9a-fA-F]{40}", udid) for udid in devices):
            raise RuntimeError("Unexpected output from idevice_id --list.")
        if not devices:
            raise RuntimeError("No devices detected. Connect unlocked devices by USB and accept any trust prompt.")

        output = args.output.resolve()
        output.mkdir(parents=True, exist_ok=True)
    except (OSError, subprocess.TimeoutExpired, RuntimeError) as error:
        print(error, file=sys.stderr)
        return 1

    firmware = [str(args.ipsw.resolve())] if args.ipsw else ["--latest"]
    saved = 0
    for index, udid in enumerate(devices, 1):
        print(f"Requesting ticket for device {index}/{len(devices)}...", flush=True)
        try:
            blob = save_ticket(restore_tool, udid, firmware, output, args.timeout)
        except (OSError, RuntimeError, ValueError, EOFError, subprocess.TimeoutExpired) as error:
            print(f"Device {index} returned no saved ticket. {error}", file=sys.stderr)
        else:
            saved += 1
            print(f"Saved {blob}", flush=True)

    print(f"Saved tickets for {saved}/{len(devices)} connected devices.")
    return 0 if saved == len(devices) else 1


if __name__ == "__main__":
    sys.exit(main())
