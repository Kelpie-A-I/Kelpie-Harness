import json
import os
import re
import sys

from gi.repository import Gio, GLib


BUS = "org.freedesktop.DBus"
DBUS = "/org/freedesktop/DBus"
SHELL = "org.gnome.Shell"
PATH = "/io/github/KelpieAI/Overlay1"
IFACE = "io.github.KelpieAI.Overlay1"
FLAGS = Gio.DBusCallFlags.NO_AUTO_START


def connection(address):
    if not isinstance(address, str) or len(address) > 1024 or not address.startswith(("unix:path=", "unix:abstract=")) or ";" in address:
        raise ValueError()
    flags = Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION
    bus = Gio.DBusConnection.new_for_address_sync(address, flags, None, None)
    bus.set_exit_on_close(False)
    return bus


def invoke(bus, name, path, interface, method, sig, args, reply, timeout=350):
    return bus.call_sync(name, path, interface, method, GLib.Variant(sig, tuple(args)),
                         GLib.VariantType.new(reply), FLAGS, timeout, None).unpack()


class DesktopBus:
    def __init__(self):
        self.bus = connection(os.environ.get("DBUS_SESSION_BUS_ADDRESS"))
        result, = invoke(self.bus, BUS, DBUS, BUS, "RequestName", "(su)", ["io.github.KelpieAI.Harness", 4], "(u)")
        if result != 1:
            raise ValueError()
        self.shell, = invoke(self.bus, BUS, DBUS, BUS, "GetNameOwner", "(s)", [SHELL], "(s)")
        self.a11y = None
        version, = self.call("Version", "()", [], "(u)")
        if version != 1:
            raise ValueError()
        try:
            motion, = self.call("MotionVersion", "()", [], "(u)")
            if motion != 2:
                raise ValueError()
            self.version = 2
        except GLib.Error as error:
            if Gio.DBusError.get_remote_error(error) != "org.freedesktop.DBus.Error.UnknownMethod":
                raise
            self.version = 1

    def call(self, method, sig, args, reply, timeout=350):
        return invoke(self.bus, self.shell, PATH, IFACE, method, sig, args, reply, timeout)

    def size(self, pid, window):
        match = re.fullmatch(r"w-([0-9]+\.[0-9]+)-([a-zA-Z0-9_]+(?:-[a-zA-Z0-9_]+)*)", window)
        if not match or len(window) > 256:
            raise ValueError()
        if self.a11y is None:
            address, = invoke(self.bus, "org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", "()", [], "(s)")
            self.a11y = connection(address)
        owner = ":" + match[1]
        path = "/" + match[2].replace("-", "/")
        actual, = invoke(self.a11y, BUS, DBUS, BUS, "GetConnectionUnixProcessID", "(s)", [owner], "(u)")
        if actual != pid:
            raise ValueError()
        rect, = invoke(self.a11y, owner, path, "org.a11y.atspi.Component", "GetExtents", "(u)", [1], "((iiii))")
        x, y, w, h = rect
        if x != 0 or y != 0 or not 0 < w <= 65535 or not 0 < h <= 65535:
            raise ValueError()
        return w, h

    def run(self, message):
        match message:
            case ["hello"]:
                return [1, "kelpie-overlay-v1"]
            case ["open", session, agent, kind]:
                lease, _ = self.call("Open", "(usss)", [self.version, session, agent, kind], "(su)")
                return [lease, 2] if self.version == 2 else [lease]
            case ["bind", lease, pid, title]:
                return self.call("Bind", "(sus)", [lease, pid, title], "(s)")
            case ["map", lease, pin, pid, window]:
                try:
                    w, h = self.size(pid, window)
                except (ValueError, GLib.Error):
                    return ["source_unverified"] if self.version == 2 else []
                try:
                    mapped, dx, dy = self.call("MapWindow", "(ssuu)", [lease, pin, w, h], "(bii)")
                    if mapped:
                        return [w, h, dx, dy]
                except (ValueError, GLib.Error):
                    pass
                return ["mapping_unverified"] if self.version == 2 else []
            case ["motion", lease, seq, state, phase, pin, x, y, w, h, aim_seq] if self.version == 2:
                return self.call("Motion", "(susssddddu)", [lease, seq, state, phase, pin, x, y, w, h, aim_seq],
                                 "(ss)", 750 if phase == "aim" else 350)
            case ["update", lease, seq, state, pin, x, y]:
                return self.call("Update", "(sussdd)", [lease, seq, state, pin, x, y], "(s)")
            case ["close", lease]:
                return self.call("Close", "(s)", [lease], "()")
            case _:
                raise ValueError()


def main():
    try:
        desktop = DesktopBus()
    except (GLib.Error, ValueError):
        return 1
    while line := sys.stdin.buffer.readline(4097):
        if len(line) > 4096 or not line.endswith(b"\n"):
            return 1
        try:
            result = ["ok", *desktop.run(json.loads(line))]
        except GLib.Error as err:
            name = Gio.DBusError.get_remote_error(err) or ""
            code = name.rsplit(".", 1)[-1]
            if code in {"NameHasNoOwner", "ServiceUnknown", "Disconnected"}:
                code = "Disconnected"
            result = ["error", code if code in {"Disconnected", "NotOwner", "UnknownLease", "Unavailable", "AtCapacity", "SkyAlreadyOpen", "RoleConflict"} else "Unavailable"]
        except (ValueError, TypeError, OverflowError):
            result = ["error", "Unavailable"]
        print(json.dumps(result, separators=(",", ":")), flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
