#!/usr/bin/env python3
"""Fills the local test server with a small, lively team chat, for screenshots and for looking at the desktop app.

Run by `make matrix-up`. Registers its own users, so it doesn't mix with the rooms of seed-rooms.py. Sam works on the
Lighthouse project and has a private account, sammy. Sign in as either to see it. Does nothing if it ran before.
"""
import hashlib
import hmac
import importlib
import math
import os
import struct
import urllib.parse
import uuid
import zlib

seed = importlib.import_module("seed-rooms")
request, PASSWORD, SERVER = seed.request, seed.PASSWORD, seed.SERVER

# Matches registration_shared_secret in homeserver.yaml.
SHARED_SECRET = b"rsmatrix-local-test-registration-only"
SEEDED_MARKER = "rsmatrix.showcase"


def register_synapse(name):
    nonce = request("GET", "/_synapse/admin/v1/register")["nonce"]
    mac = hmac.new(SHARED_SECRET, f"{nonce}\0{name}\0{PASSWORD}\0notadmin".encode(), hashlib.sha1).hexdigest()
    body = {"nonce": nonce, "username": name, "password": PASSWORD, "admin": False, "mac": mac}
    request("POST", "/_synapse/admin/v1/register", body=body, existing_user_ok=True)


class User(seed.User):
    def __init__(self, name, display_name):
        name += os.environ.get("SEED_SUFFIX", "")
        if seed.SEED_SERVER == "synapse":
            register_synapse(name)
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


def mix(a, b, amount):
    amount = max(0.0, min(1.0, amount))
    return tuple(x + (y - x) * amount for x, y in zip(a, b))


def sunrise_png(width=960, height=500):
    """A lighthouse on a cliff by the sea at sunrise."""
    top, middle, horizon = (52, 62, 116), (214, 112, 122), (255, 196, 128)
    sun_x, sun_y, sea = 0.36, 0.60, 0.66
    aspect = width / height
    rows = bytearray()
    for row in range(height):
        rows.append(0)
        y = row / height
        for column in range(width):
            x = column / width
            sun = math.hypot((x - sun_x) * aspect, y - sun_y)
            if y < sea:
                color = mix(top, middle, y / 0.42) if y < 0.42 else mix(middle, horizon, (y - 0.42) / (sea - 0.42))
                color = mix(color, (255, 226, 160), 0.9 * max(0.0, 1 - sun / 0.42) ** 2)
                color = mix(color, (255, 246, 214), (0.066 - sun) / 0.004)
                if y > sea - 0.07 * math.sin(min(1.0, max(0.0, (x - 0.46) / 0.3)) * math.pi / 2) - 0.008 * math.sin(x * 40) * (x > 0.5):
                    color = mix(color, (126, 84, 122), 0.75)
            else:
                depth = (y - sea) / (1 - sea)
                color = mix((226, 148, 128), (44, 58, 104), depth * 1.25)
                ripple = 0.55 + 0.45 * math.sin(60 * math.sqrt(depth) + 0.8 * math.sin(x * 50 + depth * 9))
                color = mix(color, (255, 226, 168), 0.85 * ripple * max(0.0, 1 - abs(x - sun_x) / (0.05 + 0.13 * depth)))
            cliff = 0.70 - 0.13 * math.sin(min(1.0, max(0.0, (x - 0.60) / 0.26)) * math.pi / 2) + 0.006 * math.sin(x * 70)
            if x > 0.60 - 0.06 * (y - 0.70) + 0.006 * math.sin(y * 45) and y > cliff:
                color = mix((58, 46, 76), (30, 28, 52), (y - cliff) * 3)
            # The tower tapers towards the lamp room and catches the light on its left side.
            offset = x - 0.80
            half = 0.017 + 0.015 * (y - 0.25) / 0.33
            if 0.25 < y < 0.585 and abs(offset) < half:
                stripe = int((y - 0.25) / 0.067) % 2
                color = mix((250, 232, 214) if stripe == 0 else (204, 74, 74), (92, 62, 92), 0.15 + 0.6 * (offset + half) / (2 * half))
            elif 0.238 < y <= 0.25 and abs(offset) < 0.024:
                color = (52, 42, 70)
            elif 0.19 < y <= 0.238 and abs(offset) < 0.012:
                color = (255, 236, 170)
            elif 0.155 < y <= 0.19 and abs(offset) < 0.018 * (y - 0.155) / 0.035:
                color = (168, 56, 62)
            rows.extend(int(value) for value in color)

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(bytes(rows), 9)) + chunk(b"IEND", b"")


def mention(user, name):
    return f'<a href="https://matrix.to/#/{user.id}">{name}</a>', {"m.mentions": {"user_ids": [user.id]}}


def upload(user, filename, data, mimetype):
    path = f"/_matrix/media/v3/upload?filename={urllib.parse.quote(filename)}"
    return user.call("POST", path, raw=data, content_type=mimetype)["content_uri"]


def direct_chat(a, b):
    """The first user opens the chat. Returns the room ID."""
    room_id = a.create_room([b], preset="trusted_private_chat", is_direct=True)
    for user, other in ((a, b), (b, a)):
        chats = user.call("GET", user.account_data_path("m.direct"), missing_ok=True) or {}
        user.call("PUT", user.account_data_path("m.direct"), {**chats, other.id: [room_id]})
    return room_id


def seed_project(sam, maya, jonas, lena, theo, bot):
    team = [maya, jonas, lena, theo]
    roles = {"users": {maya.id: 50}}

    def add_child(parent, child, order):
        sam.call("PUT", sam.room_path(parent, f"state/m.space.child/{urllib.parse.quote(child)}"),
                 {"via": [SERVER], "order": order})

    def space(name, parent=None, order="", topic=None):
        room_id = sam.create_room(team, name=name, preset="private_chat", creation_content={"type": "m.space"},
                                  power_level_content_override=roles, **({"topic": topic} if topic else {}))
        if parent:
            add_child(parent, room_id, order)
        return room_id

    def room(parent, name, topic, order, members=team):
        room_id = sam.create_room(members, name=name, topic=topic, preset="private_chat",
                                  power_level_content_override=roles)
        add_child(parent, room_id, order)
        return room_id

    lighthouse = space("Lighthouse", topic="An open-source weather station")
    development = space("Development", lighthouse, "b")
    planning = space("Planning", development, "b")
    quality = space("Quality", development, "c")
    social = space("Social", lighthouse, "c")

    coffee = room(social, "Coffee", "Off topic", "a")
    sam.read(coffee, lena.say(coffee, "New beans in the kitchen. Proceed with caution ☕"))
    roadmap = room(planning, "Roadmap", "What comes next", "a")
    sam.read(roadmap, maya.say(roadmap, "Next up: solar charging."))

    releases = room(development, "Releases", "Builds and releases", "a", [bot, maya, jonas])
    bot.say(releases, "Build 211 passed", msgtype="m.notice", html="<b>Build 211 passed</b><br>firmware, app and docs")
    bot.say(releases, "Release 0.4.0 published\n- calibration for humidity\n- night mode for the display",
            msgtype="m.notice", html="<h3>Release 0.4.0 published</h3>"
                                     "<ul><li>calibration for humidity</li><li>night mode for the display</li></ul>")

    bench = room(quality, "Test bench", "Boards, sensors and enclosures", "a")
    enclosure = theo.say(bench, "The enclosure prints are done. The wiring diagram is up to date, too:")
    diagram = b"%PDF-1.4\n% wiring diagram placeholder\n" + b"0" * 180_000
    theo.say(bench, "wiring-v3.pdf", msgtype="m.file", url=upload(theo, "wiring-v3.pdf", diagram, "application/pdf"),
             info={"mimetype": "application/pdf", "size": len(diagram)})
    maya.say(bench, "This is what works for flashing:\n\n```shell\npio run -t upload --upload-port /dev/ttyUSB0\n```",
             "<p>This is what works for flashing:</p>"
             "<pre><code class=\"language-shell\">pio run -t upload --upload-port /dev/ttyUSB0\n</code></pre>")
    sam.read(bench, jonas.reply(bench, enclosure, "Looks super clean! Did the vents line up with the new board?"))

    # The newest message, so Desktop opens this room first.
    general = room(lighthouse, "General", "Everything about the station", "a")
    maya.say(general, "Morning! Did the station survive its first night outside?")
    theo.say(general, "It did! And it sent us this at sunrise:")
    image = sunrise_png()
    photo = theo.say(general, "first-light.png", msgtype="m.image", url=upload(theo, "first-light.png", image, "image/png"),
                     info={"mimetype": "image/png", "size": len(image), "w": 960, "h": 500})
    for user in (maya, lena, sam):
        user.react(general, photo, "😍")
    jonas.react(general, photo, "🌅")
    notes = lena.say(general, "Beautiful! Left for **0.4**:\n\n1. Humidity drifts *above 80%*\n2. Turn on `night_mode` by default",
                     "<p>Beautiful! Left for <strong>0.4</strong>:</p><ol><li>Humidity drifts <em>above 80%</em></li>"
                     "<li>Turn on <code>night_mode</code> by default</li></ol>")
    sam.call("PUT", sam.room_path(general, "state/m.room.pinned_events"), {"pinned": [notes]})
    for user in (maya, jonas, sam):
        user.react(general, notes, "👍")
    maya.in_thread(general, notes, "I can take the night mode.")
    sam.in_thread(general, notes, "Thanks, Maya!")
    link, extra = mention(sam, "Sam")
    review = jonas.say(general, "Sam, could you review the calibration fix today?",
                       f"{link}, could you review the calibration fix today?", **extra)
    last = sam.reply(general, review, "Sure, right after lunch 🍜 Then we're on track for Friday 🚀")
    for user in (sam, maya, jonas, lena, theo):
        user.read(general, last)
    # Unread, because it comes after Sam's receipt.
    theo.in_thread(general, notes, "The drift looks like a calibration issue, I'll write a test for it.")


def seed_private(sammy, ida, noah, mum):
    chat = direct_chat(noah, sammy)
    sammy.read(chat, noah.say(chat, "Found your headlamp 😄"))
    family = sammy.create_room([mum, ida], name="Family", preset="private_chat")
    ida.say(family, "Who's bringing dessert on Sunday?")
    mum.say(family, "I made plum cake 🍰")

    # The newest message, so Desktop opens this room first.
    hiking = sammy.create_room([ida, noah], name="Hiking Club", topic="Saturdays, rain or shine", preset="private_chat")
    noah.say(hiking, "Are we still on for the ridge trail?")
    plan = ida.say(hiking, "### Saturday\n\n1. **8:15** Train to Oberau\n2. **9:00** Up the *north side*, it's in the shade\n"
                           "3. **13:00** Lunch at the hut\n\n> Sunny, 18 °C, light wind",
                   "<h3>Saturday</h3><ol><li><strong>8:15</strong> Train to Oberau</li>"
                   "<li><strong>9:00</strong> Up the <em>north side</em>, it's in the shade</li>"
                   "<li><strong>13:00</strong> Lunch at the hut</li></ol><blockquote><p>Sunny, 18 °C, light wind</p></blockquote>")
    for user in (noah, sammy):
        user.react(hiking, plan, "🥾")
    sammy.react(hiking, plan, "☀️")
    noah.say(hiking, "I put the route in `ridge-trail.gpx`. It takes about ~~six~~ **five hours**.",
             "I put the route in <code>ridge-trail.gpx</code>. It takes about <del>six</del> <strong>five hours</strong>.")
    last = ida.reply(hiking, plan, "Can someone bring a stove? I'll take care of the snacks 🥨")
    for user in (sammy, noah):
        user.read(hiking, last)


def main():
    sam = User("sam", "Sam")
    if sam.call("GET", sam.account_data_path(SEEDED_MARKER), missing_ok=True) is not None:
        sam.logout()
        print(f"Using the existing showcase for {sam.id}.")
        return
    maya, jonas, lena, theo = User("maya", "Maya"), User("jonas", "Jonas"), User("lena", "Lena"), User("theo", "Theo")
    bot = User("buildbot", "Build Bot")
    sammy, ida, noah, mum = User("sammy", "Sammy"), User("ida", "Ida"), User("noah", "Noah"), User("mum", "Mum")
    try:
        seed_private(sammy, ida, noah, mum)
        seed_project(sam, maya, jonas, lena, theo, bot)

        maya.status("online", "Soldering 🔥")
        jonas.status("online")
        lena.status("unavailable", "Back on Monday")
        theo.status("online", "Printing enclosures")
        for user in (sam, sammy, ida, noah):
            user.status("online")

        sam.call("PUT", sam.account_data_path(SEEDED_MARKER), {})
    finally:
        # Leave the others signed in so their online/away presence stays live for screenshots.
        for user in (sam, sammy, bot):
            user.logout()

    print(f"Seeded the showcase on {seed.BASE}. Sign in as {sam.id} or {sammy.id} with password {PASSWORD}.")


if __name__ == "__main__":
    main()
