#!/usr/bin/env python3
"""Fills the local test server with a small, lively team chat, for screenshots and for looking at the desktop app.

Run after `make matrix-up`. Registers its own users (sam, maya, jonas, lena, theo and a build bot), so it doesn't
mix with the rooms of seed-rooms.py. Sign in as sam to see it. Does nothing if it ran before.
"""
import hashlib
import hmac
import importlib
import math
import struct
import urllib.parse
import uuid
import zlib

seed = importlib.import_module("seed-rooms")
request, PASSWORD, SERVER = seed.request, seed.PASSWORD, seed.SERVER

# Matches registration_shared_secret in homeserver.yaml.
SHARED_SECRET = b"rsmatrix-local-test-registration-only"
SEEDED_MARKER = "rsmatrix.showcase"


def register(name):
    nonce = request("GET", "/_synapse/admin/v1/register")["nonce"]
    mac = hmac.new(SHARED_SECRET, f"{nonce}\0{name}\0{PASSWORD}\0notadmin".encode(), hashlib.sha1).hexdigest()
    body = {"nonce": nonce, "username": name, "password": PASSWORD, "admin": False, "mac": mac}
    try:
        request("POST", "/_synapse/admin/v1/register", body=body)
    except SystemExit as error:
        if "M_USER_IN_USE" not in str(error):
            raise


class User(seed.User):
    def __init__(self, name, display_name):
        register(name)
        super().__init__(name)
        self.call("PUT", f"/_matrix/client/v3/profile/{urllib.parse.quote(self.id)}/displayname",
                  {"displayname": display_name})

    def room_path(self, room_id, rest):
        return f"/_matrix/client/v3/rooms/{urllib.parse.quote(room_id)}/{rest}"

    def event(self, room_id, type, content):
        return self.call("PUT", self.room_path(room_id, f"send/{type}/{uuid.uuid4().hex}"), content)["event_id"]

    def say(self, room_id, body, html=None, msgtype="m.text", **extra):
        content = {"msgtype": msgtype, "body": body, **extra}
        if html is not None:
            content["format"] = "org.matrix.custom.html"
            content["formatted_body"] = html
        return self.event(room_id, "m.room.message", content)

    def reply(self, room_id, to, body):
        return self.say(room_id, body, **{"m.relates_to": {"m.in_reply_to": {"event_id": to}}})

    def in_thread(self, room_id, root, body):
        return self.say(room_id, body, **{"m.relates_to": {
            "rel_type": "m.thread", "event_id": root, "is_falling_back": True, "m.in_reply_to": {"event_id": root}}})

    def react(self, room_id, to, key):
        self.event(room_id, "m.reaction", {"m.relates_to": {"rel_type": "m.annotation", "event_id": to, "key": key}})

    def edit(self, room_id, original, body):
        self.say(room_id, f"* {body}", **{"m.new_content": {"msgtype": "m.text", "body": body},
                                         "m.relates_to": {"rel_type": "m.replace", "event_id": original}})

    def read(self, room_id, event_id):
        self.call("POST", self.room_path(room_id, f"receipt/m.read/{urllib.parse.quote(event_id)}"), {})

    def join(self, room_id):
        self.call("POST", f"/_matrix/client/v3/join/{urllib.parse.quote(room_id)}", {})

    def status(self, presence, message=None):
        body = {"presence": presence, **({"status_msg": message} if message else {})}
        self.call("PUT", f"/_matrix/client/v3/presence/{urllib.parse.quote(self.id)}/status", body)


def sunrise_png(width=640, height=400):
    rows = bytearray()
    for y in range(height):
        rows.append(0)
        t = y / height
        for x in range(width):
            sun = math.hypot(x - width * 0.68, y - height * 0.58) / width
            far = 0.6 + 0.05 * math.sin(x / width * 7 + 1)
            near = 0.72 + 0.07 * math.sin(x / width * 4)
            if t > near:
                rows.extend((38, 52, 60))
            elif t > far:
                rows.extend((70, 88, 104))
            else:
                glow = max(0.0, 1 - sun * 4)
                rows.extend((min(255, int(90 + 150 * t + 120 * glow)), min(255, int(120 + 80 * t + 90 * glow)),
                             min(255, int(190 - 60 * t + 20 * glow))))

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(bytes(rows), 9)) + chunk(b"IEND", b"")


def main():
    sam = User("sam", "Sam")
    if sam.call("GET", sam.account_data_path(SEEDED_MARKER), missing_ok=True) is not None:
        print("The showcase was seeded before. Recreate the server with make matrix-down matrix-up.")
        return
    maya, jonas, lena, theo = User("maya", "Maya"), User("jonas", "Jonas"), User("lena", "Lena"), User("theo", "Theo")
    bot = User("buildbot", "Build Bot")
    team = [maya, jonas, lena, theo]
    everyone = [sam, *team, bot]
    try:
        roles = {"users": {maya.id: 50}}
        space = sam.create_room(team, name="Lighthouse", topic="An open-source weather station",
                                preset="private_chat", creation_content={"type": "m.space"},
                                power_level_content_override=roles)

        def space_room(name, topic, members, order):
            room_id = sam.create_room(members, name=name, topic=topic, preset="private_chat",
                                      power_level_content_override=roles)
            sam.call("PUT", sam.room_path(space, f"state/m.space.child/{urllib.parse.quote(room_id)}"),
                     {"via": [SERVER], "order": order})
            return room_id

        # Rooms with unread messages come first, so they end up lower in the list, which sorts by activity.
        releases = space_room("Releases", "Builds and releases", [bot, maya, jonas], "c")
        bot.say(releases, "Build 211 passed", msgtype="m.notice",
                html="<b>Build 211 passed</b><br>firmware, app and docs")
        bot.say(releases, "Release 0.4.0 published\n- calibration for humidity\n- night mode for the display",
                msgtype="m.notice", html="<h3>Release 0.4.0 published</h3>"
                                         "<ul><li>calibration for humidity</li><li>night mode for the display</li></ul>")

        hiking = sam.create_room([maya, lena, theo], name="Hiking Club", topic="Saturdays, rain or shine",
                                 preset="private_chat")
        lena.say(hiking, "Who's in for the ridge trail on Saturday?")
        theo.say(hiking, "Me! I'll bring the station prototype and log the weather on the way up.")
        maya.say(hiking, "Sam, you still have my headlamp 😄",
                 f"<a href=\"https://matrix.to/#/{sam.id}\">Sam</a>, you still have my headlamp 😄",
                 **{"m.mentions": {"user_ids": [sam.id]}})

        hardware = space_room("Hardware", "Boards, sensors and enclosures", team, "b")
        enclosure = theo.say(hardware, "The enclosure prints are done. Took a test picture at sunrise:")
        image = sunrise_png()
        upload = theo.call("POST", "/_matrix/media/v3/upload?filename=first-light.png", raw=image,
                           content_type="image/png")
        photo = theo.say(hardware, "first-light.png", msgtype="m.image", url=upload["content_uri"],
                         info={"mimetype": "image/png", "size": len(image), "w": 640, "h": 400})
        maya.react(hardware, photo, "😍")
        lena.react(hardware, photo, "😍")
        jonas.react(hardware, photo, "🌄")
        diagram = b"%PDF-1.4\n% wiring diagram placeholder\n" + b"0" * 180_000
        upload = maya.call("POST", "/_matrix/media/v3/upload?filename=wiring-v3.pdf", raw=diagram,
                           content_type="application/pdf")
        maya.say(hardware, "wiring-v3.pdf", msgtype="m.file", url=upload["content_uri"],
                 info={"mimetype": "application/pdf", "size": len(diagram)})
        jonas.reply(hardware, enclosure, "Looks super clean! Did the vents line up with the new board?")

        general = space_room("General", "Everything about the station", team, "a")
        maya.say(general, "Morning! The new sensor boards arrived 📦")
        question = jonas.say(general, "Nice! Did flashing the firmware work on the first try?")
        answer = maya.reply(general, question, "Second try. I had the wrong baud rate 🙈")
        jonas.react(general, answer, "😂")
        theo.react(general, answer, "😂")
        theo.say(general, "For the record, this is what works:\n\npio run -t upload --upload-port /dev/ttyUSB0",
                 "<p>For the record, this is what works:</p>"
                 "<pre><code class=\"language-shell\">pio run -t upload --upload-port /dev/ttyUSB0\n</code></pre>")
        notes = lena.say(general, "Notes from yesterday's call:\n1. Humidity drifts above 80%\n2. Display needs a night mode\n"
                                  "3. Release 0.4 on Friday",
                         "<p>Notes from yesterday's call:</p><ol><li>Humidity drifts <b>above 80%</b></li>"
                         "<li>Display needs a <i>night mode</i></li><li>Release 0.4 on Friday</li></ol>")
        sam.call("PUT", sam.room_path(general, "state/m.room.pinned_events"), {"pinned": [notes]})
        for user in (maya, jonas, sam):
            user.react(general, notes, "👍")
        lena.react(general, notes, "🎉")
        maya.in_thread(general, notes, "I can take the night mode.")
        theo.in_thread(general, notes, "The drift looks like a calibration issue, I'll write a test for it.")
        lena.in_thread(general, notes, "Thanks both! I'll put it on the board.")
        review = jonas.say(general, "Sam, could you review the calibration PR today?",
                           f"<a href=\"https://matrix.to/#/{sam.id}\">Sam</a>, could you review the calibration PR today?",
                           **{"m.mentions": {"user_ids": [sam.id]}})
        reply = sam.reply(general, review, "Sure, after lunch")
        sam.edit(general, reply, "Sure, right after lunch 🍜")
        last = maya.say(general, "Then we're on track for Friday 🚀")
        for user in (sam, jonas, lena, theo):
            user.read(general, last)
        sam.read(hardware, photo)

        dm_maya = maya.create_room([sam], preset="trusted_private_chat", is_direct=True)
        dm_jonas = jonas.create_room([sam], preset="trusted_private_chat", is_direct=True)
        sam.call("PUT", sam.account_data_path("m.direct"), {maya.id: [dm_maya], jonas.id: [dm_jonas]})
        maya.call("PUT", maya.account_data_path("m.direct"), {sam.id: [dm_maya]})
        jonas.call("PUT", jonas.account_data_path("m.direct"), {sam.id: [dm_jonas]})
        jonas.say(dm_jonas, "Thanks for the review yesterday!")
        sam.say(dm_jonas, "Anytime 🙂")
        maya.say(dm_maya, "Coffee before the call?")

        maya.status("online", "Soldering 🔥")
        jonas.status("online")
        lena.status("unavailable", "Back on Monday")
        theo.status("online", "Printing enclosures")
        sam.status("online")

        sam.call("PUT", sam.account_data_path(SEEDED_MARKER), {})
    finally:
        # Leave the team members signed in so their online/away presence stays live for screenshots.
        sam.logout()
        bot.logout()

    print(f"Seeded the showcase on {seed.BASE}. Sign in as @sam:{SERVER} with password {PASSWORD}.")


if __name__ == "__main__":
    main()
