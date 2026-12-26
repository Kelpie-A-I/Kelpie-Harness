import json
import os
from pathlib import Path
import sys

from gi.repository import Gio, GLib


def service(directory):
    directory = Path(directory)
    address = (directory / "address").read_text()
    bus = Gio.DBusConnection.new_for_address_sync(address, Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT |
                                                   Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION, None, None)

    def daemon(method, sig, args, reply):
        return bus.call_sync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", method,
                             GLib.Variant(sig, args), GLib.VariantType.new(reply), Gio.DBusCallFlags.NONE, 500, None).unpack()[0]

    for name in ("org.gnome.Shell", "org.a11y.Bus"):
        assert daemon("RequestName", "(su)", (name, 4), "(u)") == 1
    methods = {"Version": ("", "u"), "Open": ("usss", "su"), "Bind": ("sus", "s"), "MapWindow": ("ssuu", "bii"),
               "Update": ("sussdd", "s"), "Close": ("s", "")}
    motion = (directory / "motion").exists()
    if motion:
        methods.update(MotionVersion=("", "u"), Motion=("susssddddu", "ss"))
    pid, path = os.getpid(), "/org/kelpie/Fixture"
    window = "w-" + bus.get_unique_name()[1:] + "-" + path[1:].replace("/", "-")
    second_path = path + "Other"
    other_window = "w-" + bus.get_unique_name()[1:] + "-" + second_path[1:].replace("/", "-")
    events = directory / "events"
    leases = {}
    next_lease = 0

    def log(row):
        with events.open("a") as sink:
            sink.write(json.dumps(row) + "\n")

    def call(conn, sender, object_path, interface, method, parameters, inv):
        nonlocal next_lease
        args = parameters.unpack()
        try:
            if object_path == "/org/a11y/bus" and method == "GetAddress":
                inv.return_value(GLib.Variant("(s)", (address,)))
                return
            if object_path in (path, second_path) and method == "GetExtents" and args == (1,):
                inv.return_value(GLib.Variant("((iiii))", ((0, 0, 320, 200),)))
                return
            if method != "Version" and sender != daemon("GetNameOwner", "(s)", ("io.github.KelpieAI.Harness",), "(s)"):
                raise ValueError()
            if method == "Version":
                result = (1,)
            elif method == "MotionVersion":
                result = (2,)
            elif method == "Open":
                assert args[0] == (2 if motion else 1)
                next_lease += 1
                lease = "lease" + str(next_lease)
                leases[lease] = {"seq": 0, "role": args[3]}
                result = (lease, 0)
                log(["open", args[3]])
            elif args[0] not in leases:
                raise ValueError()
            elif method == "Bind":
                result = ("fixturepin" if args[1] == pid and args[2] in ("Synthetic Workshop", "Synthetic Workshop Other") else "",)
            elif method == "MapWindow":
                ok = args[1:] == ("fixturepin", 320, 200) and not (directory / "no-map").exists()
                result = (ok, -5 if ok else 0, -4 if ok else 0)
            elif method == "Motion":
                lease, seq, state, phase, pin, x, y, w, h, aim = args
                row = leases[lease]
                assert seq > row["seq"]
                row["seq"] = seq
                if phase == "aim":
                    assert (pin, x, y, w, h, aim) == ("fixturepin", 25, 26, 20, 10, 0)
                    row["anchor"], row["aim"] = True, seq
                    result = ("cursor", "arrived")
                else:
                    assert (pin, x, y, w, h) == ("", 0, 0, 0, 0)
                    if phase == "delivered":
                        assert aim and row.pop("aim", None) == aim
                        result = ("cursor", "pulsed")
                    elif phase == "hold" and not aim:
                        result = ("cursor", "held") if row.get("anchor") else ("indicator", "no_anchor")
                    elif phase == "clear" and not aim:
                        row["anchor"] = False
                        row.pop("aim", None)
                        result = ("indicator", "cleared")
                    else:
                        raise ValueError()
                log(["phase", row["role"], phase, result[1]])
                log(["visual", row["role"], state, result[0]])
            elif method == "Update":
                assert not motion
                lease, seq, state, pin, x, y = args
                assert seq > leases[lease]["seq"]
                leases[lease]["seq"] = seq
                if pin:
                    assert (pin, x, y) == ("fixturepin", 25, 26)
                result = ("cursor" if pin else "indicator",)
                log(["visual", leases[lease]["role"], state, result[0]])
            elif method == "Close":
                log(["close", leases.pop(args[0])["role"]])
                result = ()
            else:
                raise ValueError()
            inv.return_value(GLib.Variant("(" + methods[method][1] + ")", result))
        except (KeyError, ValueError, AssertionError):
            inv.return_dbus_error("io.github.KelpieAI.Overlay1.Error.Unavailable", "Unavailable")

    def register(object_path, interface, schema):
        xml = '<node><interface name="' + interface + '">'
        for name, (inputs, outputs) in schema.items():
            xml += '<method name="' + name + '">'
            for d, types in (("in", inputs), ("out", outputs)):
                for typ in types:
                    xml += '<arg type="' + typ + '" direction="' + d + '"/>'
            xml += "</method>"
        info = Gio.DBusNodeInfo.new_for_xml(xml + "</interface></node>")
        assert bus.register_object(object_path, info.interfaces[0], call, None, None)

    register("/io/github/KelpieAI/Overlay1", "io.github.KelpieAI.Overlay1", methods)
    register("/org/a11y/bus", "org.a11y.Bus", {"GetAddress": ("", "s")})
    for fixture_path in (path, second_path):
        register(fixture_path, "org.a11y.atspi.Component", {"GetExtents": ("u", ["(iiii)"])})
    (directory / "service").write_text(json.dumps({"pid": pid, "window": window, "otherWindow": other_window, "events": str(events)}))
    GLib.MainLoop().run()


if __name__ == "__main__":
    service(sys.argv[1])
