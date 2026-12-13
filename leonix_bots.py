# project: TheVild
"""Боты-игроки для сервера LeoniX: python3 leonix_bots.py --count 30

Каждый бот для сервера — обычный игрок: свой UDP-адрес, вход в общую игру (CREATE с паролем общей игры),
ник в списке игроков (PRESENCE), пинг, место для области интереса (WHERE), заявка на свою машину (CLAIM),
зашифрованные кадры движения (NEAR) и позы (DATA) в том же формате, что шлёт мод. Половина ходит пешком
по кругу возле общей точки появления, половина ездит кругами. Боты подтверждают события (ACK), как мод;
у каждого есть оружие, и время от времени бот пытается застрелить игрока или сбить его машиной;
попадания по ботам снимают здоровье, при нуле бот «погибает» на 30 секунд.

Сервер ограничивает частоту пакетов и входов с одного IP, поэтому каждый бот на этой же машине шлёт со своего
адреса 127.0.0.N (весь 127.0.0.0/8 на Linux — свои адреса).
"""
import argparse
import asyncio
import hashlib
import logging
import math
import os
import random
import signal
import struct
import time

try:
    from cryptography.hazmat.primitives.ciphers.aead import AESGCM
except ImportError:
    if os.name != "nt":
        raise
    import ctypes
    from ctypes import wintypes

    class _GcmInfo(ctypes.Structure):  # BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
        _fields_ = [("cbSize", wintypes.ULONG), ("dwInfoVersion", wintypes.ULONG),
                    ("pbNonce", ctypes.c_char_p), ("cbNonce", wintypes.ULONG),
                    ("pbAuthData", ctypes.c_char_p), ("cbAuthData", wintypes.ULONG),
                    ("pbTag", ctypes.c_void_p), ("cbTag", wintypes.ULONG),
                    ("pbMacContext", ctypes.c_void_p), ("cbMacContext", wintypes.ULONG),
                    ("cbAAD", wintypes.ULONG), ("cbData", ctypes.c_ulonglong), ("dwFlags", wintypes.ULONG)]

    class AESGCM:
        """AES-GCM средствами самой Windows (как в моде): игроку не нужно ставить пакет cryptography."""

        def __init__(self, key):
            self.lib = ctypes.WinDLL("bcrypt")
            algorithm, self.key = ctypes.c_void_p(), ctypes.c_void_p()
            mode = ctypes.create_unicode_buffer("ChainingModeGCM")
            self.check(self.lib.BCryptOpenAlgorithmProvider(ctypes.byref(algorithm), ctypes.c_wchar_p("AES"), None, 0))
            self.check(self.lib.BCryptSetProperty(algorithm, ctypes.c_wchar_p("ChainingMode"), mode, ctypes.sizeof(mode), 0))
            self.check(self.lib.BCryptGenerateSymmetricKey(algorithm, ctypes.byref(self.key), None, 0, ctypes.c_char_p(key), len(key), 0))

        @staticmethod
        def check(status):
            if status:
                raise ValueError("AES-GCM failed: 0x%08X" % (status & 0xFFFFFFFF))

        def run(self, function, nonce, data, aad, tag):
            info = _GcmInfo(ctypes.sizeof(_GcmInfo), 1, nonce, len(nonce), aad, len(aad), ctypes.cast(tag, ctypes.c_void_p), 16)
            out = ctypes.create_string_buffer(max(len(data), 1))
            done = wintypes.ULONG()
            self.check(function(self.key, ctypes.c_char_p(data), len(data), ctypes.byref(info), None, 0, out, len(data), ctypes.byref(done), 0))
            return out.raw[:done.value]

        def encrypt(self, nonce, data, aad):
            tag = ctypes.create_string_buffer(16)
            return self.run(self.lib.BCryptEncrypt, nonce, data, aad, tag) + tag.raw

        def decrypt(self, nonce, data, aad):
            if len(data) < 16:
                raise ValueError("AES-GCM: too short")
            tag = ctypes.create_string_buffer(data[-16:], 16)
            return self.run(self.lib.BCryptDecrypt, nonce, data[:-16], aad, tag)

MAGIC = b"LXC1"
CREATE, DATA, PING, LEAVE, PRESENCE, WHERE, NEAR, CLAIM = 0x01, 0x03, 0x04, 0x05, 0x07, 0x0D, 0x0E, 0x0F
WELCOME, ERROR, ROSTER, PONG = 0x81, 0x82, 0x83, 0x84
LISTEN, KILL, HELLO = 0x09, 0x11, 0x8A
RTT = 0x13
E_RATE, E_GONE = 4, 5
KIND_BODY, KIND_PING, KIND_COMPACT, KIND_EVENT, KIND_ACK = 3, 5, 6, 7, 8
FLAG_READY, FLAG_VEHICLE, FLAG_DRIVER = 1, 2, 4
BODY_AIM, BODY_SHOOT, BODY_DEAD = 2, 4, 64
# Оружие, которое эта сборка игры выдаёт: AdB M350 и Klose K17.
WEAPONS = [0xD1882243, 0x5875B5DC]
# Настроения бота и как часто они выпадают: гуляет, пытается застрелить игрока, пытается сбить его машиной.
MOODS, MOOD_WEIGHTS = ("walk", "shoot", "ram"), (45, 35, 20)
RESPAWN_AFTER = 30.0  # с: убитый бот лежит столько и только потом возрождается
SAFE_JOINED, SAFE_RESPAWNED = 30.0, 12.0  # с: столько не трогают только что вошедшего и возродившегося
EV_HIT = 7
EV_KILL = 8
CLAIM_DRIVE = 1
PUBLIC_SESSION = 100000
PUBLIC_PASSWORD = "LeoniX public server game"
SPAWN = (-2718.91, -539.74, 5.07)  # общая точка появления (SPAWN_POINT в моде): ровная площадка аэропорта
PED_UP = 1.0                       # место пешехода — его середина, примерно на метр выше земли
CAR_UP = 0.5
# Только модели, которые эта сборка игры загружает (проверено: копии с ними появляются). Остальные из каталога мода
# игра отвергает — у игрока всплывает «Модель недоступна в этой сборке», а копии нет.
PEDS = ["a_f_o_aa_activewear_casual_mixed_mid_00", "a_f_o_aa_golfer_sport_mixed_mid_00", "a_f_o_aa_tourist_mixed_mixed_high_00"]
CARS = ["sultan"]


def model_key(name):
    """Ключ модели, как model_key в моде (MurmurHash3 x64-128 строки в нижнем регистре, h1 + h2)."""
    m = (1 << 64) - 1
    rot = lambda v, n: ((v << n) | (v >> (64 - n))) & m

    def fmix(v):
        v ^= v >> 33
        v = (v * 0xff51afd7ed558ccd) & m
        v ^= v >> 33
        v = (v * 0xc4ceb9fe1a85ec53) & m
        return v ^ (v >> 33)

    data = name.lower().encode()
    a, b = 0x87c37b91114253d5, 0x4cf5ad432745937f
    h1 = h2 = 0
    full = len(data) // 16 * 16
    for i in range(0, full, 16):
        k1, k2 = struct.unpack_from("<QQ", data, i)
        k1 = rot((k1 * a) & m, 31) * b & m
        h1 ^= k1
        h1 = (rot(h1, 27) + h2) & m
        h1 = (h1 * 5 + 0x52dce729) & m
        k2 = rot((k2 * b) & m, 33) * a & m
        h2 ^= k2
        h2 = (rot(h2, 31) + h1) & m
        h2 = (h2 * 5 + 0x38495ab5) & m
    tail = data[full:]
    k1 = int.from_bytes(tail[:8].ljust(8, b"\0"), "little")
    k2 = int.from_bytes(tail[8:].ljust(8, b"\0"), "little")
    if len(tail) > 8:
        h2 ^= rot((k2 * b) & m, 33) * a & m
    if tail:
        h1 ^= rot((k1 * a) & m, 31) * b & m
    h1 ^= len(data)
    h2 ^= len(data)
    h1 = (h1 + h2) & m
    h2 = (h2 + h1) & m
    h1, h2 = fmix(h1), fmix(h2)
    return (h1 + h2) & m


def derive(password, session):
    key = hashlib.pbkdf2_hmac("sha256", password.encode(), f"LeoniX coop v1 {session}".encode(), 20000, 32)
    return key, hashlib.sha256(key + b"LeoniX coop verifier").digest()


def i24(metres):
    cm = max(-(1 << 23) + 1, min((1 << 23) - 1, round(metres * 100)))
    return (cm & 0xFFFFFF).to_bytes(3, "little")


def angle(degrees):
    return round((degrees % 360.0) / 360.0 * 65536) & 0xFFFF


def compact(state, key):
    """Сжатый кадр движения — побайтно как encode_compact в моде."""
    car = state["flags"] & FLAG_VEHICLE
    out = struct.pack("<BBI", KIND_COMPACT, (state["flags"] & 0x7F) | (0x80 if key else 0), state["sent_ms"])
    if key:
        nick = state["nick"].encode()[:24]
        out += struct.pack("<QB", state["ped_model"], len(nick)) + nick
        if car:
            out += struct.pack("<Q", state["car_model"])
    if not car:
        out += b"".join(i24(v) for v in state["pos"])
        return out + struct.pack("<HH", angle(state["heading"]), round(min(max(state["speed"], 0), 300) * 100))
    out += b"".join(i24(v) for v in state["pos"])
    out += struct.pack("<HHH", *(angle(v) for v in state["rot"]))
    out += struct.pack("<hhh", *(round(min(max(v * 100, -32767), 32767)) for v in state["vel"]))
    out += struct.pack("<b", -1)
    return out + struct.pack("<IH", state["car_id"], 0)


def body(health, dead, weapon=0, aim=(0.0, 0.0, 0.0), shots=0, flags=0):
    flags = BODY_DEAD if dead else flags
    return struct.pack("<BHI3fBBH", KIND_BODY, flags, weapon, *aim, 0 if dead else health, 0, shots)


def frame_position(plain):
    """Где игрок — из его сжатого кадра движения (формат encode_compact); None — кадр не разобрать."""
    if len(plain) < 6 or plain[0] != KIND_COMPACT:
        return None
    at = 6
    if plain[1] & 0x80:  # ключевой кадр: модель, ник и модель машины перед местом
        if len(plain) < at + 9:
            return None
        at += 9 + plain[at + 8] + (8 if plain[1] & FLAG_VEHICLE else 0)
    if len(plain) < at + 9:
        return None
    return tuple(int.from_bytes(plain[at + i * 3:at + i * 3 + 3], "little", signed=True) / 100 for i in range(3))


# Ники как у живых игроков: в списке игроков, чате и списке убийств боты не отличаются от людей.
# Каждый запуск (и каждые RENAME_MINUTES) — новые, собранные из частей так, как их придумывают люди.
FIRST = ("alex max dima sasha kirill vlad nikita artem egor ivan danil misha andrey roma pasha oleg stas denis anton ilya "
         "nastya katya alina lera masha dasha polina sofia anna vika jake liam noah ethan lucas mason logan ryan tyler "
         "kevin brandon chris nick matt josh luke adam leo marco luca mateo diego carlos pablo hugo felix jonas lukas "
         "kuba bartek emma mia chloe zoe lily sara julia").split()
LAST = ("walker miller carter reed brooks hayes cooper parker novak kowalski silva garcia lopez rossi weber fischer "
        "petrov ivanov smirnov volkov morozov sokolov bondar kravets").split()
WORD = ("wolf fox raven ghost shadow storm frost blaze hawk viper tiger bear drift turbo nitro rider sniper hunter "
        "ninja panda cat duck potato toast mango waffle pickle noodle comet pixel echo vortex nova").split()
ADJECTIVE = ("dark silent crazy lazy fast cold red mad lucky sleepy sneaky wild salty tiny big quiet toxic sunny").split()
SUFFIX = ("pro yt tv xd gg off real one x qq uwu").split()


def make_nick(rnd):
    name, word = rnd.choice(FIRST), rnd.choice(WORD)
    number = rnd.choice((str(rnd.randint(1, 99)), str(rnd.randint(85, 99)), str(rnd.randint(2000, 2012)), "7", "13", "228", "777"))
    cap = str.capitalize
    return rnd.choice((
        lambda: name + number,
        lambda: cap(name) + number,
        lambda: f"{name}_{number}",
        lambda: f"{cap(name)}_{cap(rnd.choice(LAST))}",
        lambda: f"{name}.{rnd.choice(LAST)}",
        lambda: f"{name}_{word}",
        lambda: cap(name) + cap(word),
        lambda: f"{name}_{rnd.choice(SUFFIX)}",
        lambda: cap(rnd.choice(ADJECTIVE)) + cap(word),
        lambda: rnd.choice(ADJECTIVE) + "_" + word + rnd.choice(("", number)),
        lambda: cap(word) + number,
        lambda: name + rnd.choice(("ka", "ik", "chik", "y", "ok")) + rnd.choice(("", number)),
        lambda: name,
    ))()[:24]


RENAME_MINUTES = 30.0  # столько боты играют под одними никами, потом выходят и заходят «другими людьми»
WANDER = 70.0       # пешком — не дальше этого от точки появления (ровная площадка аэропорта)
DRIVE_AREA = 170.0  # на машине


class Bot(asyncio.DatagramProtocol):
    def __init__(self, fleet, index):
        self.fleet, self.index = fleet, index
        self.nick = fleet.new_nick()
        self.driver = index % 2 == 1
        rnd = self.rnd = random.Random()
        self.ped_model = model_key(PEDS[index % len(PEDS)])
        self.car_model = model_key(CARS[index // 2 % len(CARS)])
        # Как живой игрок: идёт (едет) к случайной точке, по пути меняет темп, иногда стоит; поворачивает плавно.
        area = DRIVE_AREA if self.driver else WANDER
        a, r = rnd.uniform(0, 2 * math.pi), rnd.uniform(5, area)
        self.x, self.y = SPAWN[0] + r * math.cos(a), SPAWN[1] + r * math.sin(a)
        self.yaw = rnd.uniform(-180, 180)  # курс, градусы как в игре: 0 — север (+Y)
        self.speed = 0.0
        self.goal = None
        self.cruise = 0.0
        self.rest_until = 0.0
        self.moved_at = None
        self.transport = None
        self.member = 0
        self.epoch = random.getrandbits(32)
        self.counter = self.near_counter = 0
        self.hello_at = self.ping_at = self.where_at = self.key_at = self.body_at = self.claim_at = 0.0
        self.heard = time.monotonic()
        self.health, self.dead_until, self.rtt = 200, 0.0, 0
        self.host, self.roster = 0, []
        self.stream, self.seq, self.resend = random.getrandbits(32), 0, []  # надёжные события: (когда, пакет)
        self.weapon = rnd.choice(WEAPONS)
        self.mood, self.mood_until = "walk", time.monotonic() + rnd.uniform(8, 25)
        self.aim, self.shots, self.aiming, self.shooting_until = (0.0, 0.0, 0.0), 0, False, 0.0
        self.fire_at = self.ram_wait = 0.0
        self.car_serial = 1

    # --- сеть ---
    def connection_made(self, transport):
        self.transport = transport

    def header(self, kind, member=True):
        out = MAGIC + struct.pack("<BI", kind, PUBLIC_SESSION)
        return out + struct.pack("<B", self.member) if member else out

    def raw(self, packet):
        if self.transport:
            self.transport.sendto(packet)

    def seal(self, plain, near):
        head = self.header(NEAR if near else DATA)
        if near:
            self.near_counter += 1
            nonce = struct.pack("<IQ", self.epoch ^ 0x80000000, self.near_counter)
        else:
            self.counter += 1
            nonce = struct.pack("<IQ", self.epoch, self.counter)
        self.raw(head + nonce + self.fleet.cipher.encrypt(nonce, plain, head))

    def datagram_received(self, data, addr):
        if len(data) < 6 or data[:4] != MAGIC:
            return
        self.heard = time.monotonic()
        kind = data[4]
        if kind == ERROR:
            code = data[5]
            if code == E_GONE:
                self.member = 0
                self.hello_at = 0
            elif code != E_RATE:
                logging.warning("%s: server said error %d", self.nick, code)
                self.fleet.errors += 1
            return
        if kind == PONG:
            if len(data) >= 9:
                self.rtt = (int(time.monotonic() * 1000) - struct.unpack_from("<I", data, 5)[0]) & 0xFFFFFFFF
                if self.member:  # сервер показывает пинг в списке игроков
                    self.raw(self.header(RTT) + struct.pack("<H", min(self.rtt, 9999)))
            return
        if len(data) < 9 or struct.unpack_from("<I", data, 5)[0] != PUBLIC_SESSION:
            return
        if kind == ROSTER and len(data) >= 11 and len(data) == 11 + data[10]:
            self.host, self.roster = data[9], list(data[11:])
        elif kind == WELCOME and len(data) >= 10 and data[9]:
            first = not self.member
            self.member = data[9]
            if first:
                nick = self.nick.encode()
                self.raw(self.header(PRESENCE) + struct.pack("<B", len(nick)) + nick)
                self.key_at = 0
                logging.info("%s joined as member %d", self.nick, self.member)
        elif kind == NEAR and self.index == 0 and self.member and len(data) > 10 + 12 + 16:
            # Один бот запоминает ники игроков из ключевых кадров (кто убил бота — в список убийств по нику)
            # и где стоят живые игроки.
            head, blob = data[:10], data[10:]
            try:
                plain = self.fleet.cipher.decrypt(blob[:12], blob[12:], head)
            except Exception:
                return
            where = frame_position(plain)
            if where and data[9] not in self.fleet.members():
                self.fleet.saw_player(data[9], where)
            if len(plain) >= 15 and plain[0] == KIND_COMPACT and plain[1] & 0x80:
                size = plain[14]
                self.fleet.nicks[data[9]] = plain[15:15 + size].decode("utf-8", "ignore")
        elif kind == DATA and self.member and len(data) > 10 + 12 + 16:
            # Только надёжный поток (события): кадры движения (NEAR) ботам читать незачем.
            head, blob = data[:10], data[10:]
            try:
                plain = self.fleet.cipher.decrypt(blob[:12], blob[12:], head)
            except Exception:
                return
            if self.index == 0 and len(plain) >= 3 and plain[0] == KIND_BODY:
                self.fleet.saw_body(data[9], bool(struct.unpack_from("<H", plain, 1)[0] & BODY_DEAD))
            if len(plain) >= 15 and plain[0] == KIND_EVENT:
                stream, _first, seq, etype, size = struct.unpack_from("<IIIBB", plain, 1)
                self.seal(struct.pack("<BBIBI", KIND_ACK, data[9], stream, 1, seq), False)
                payload = plain[15:15 + size]
                if etype == EV_HIT and len(payload) == 7:
                    target, amount, _weapon = struct.unpack("<BHI", payload)
                    if target == self.member and amount and time.monotonic() >= self.dead_until:
                        self.health -= amount
                        if self.health <= 0:
                            self.dead_until, self.health = time.monotonic() + RESPAWN_AFTER, 200
                            self.fleet.kills += 1
                            logging.info("%s killed by member %d", self.nick, data[9])
                            self.post(EV_KILL, struct.pack("<BI", data[9], _weapon))
                            self.fleet.report_kill(self.fleet.nicks.get(data[9], f"Player {data[9]}"), self.nick, _weapon)
                        self.body_at = 0

    def post(self, etype, payload):
        """Событие всем (список убийств): шлём сразу и ещё дважды — получатель отбрасывает повторы по номеру."""
        self.seq += 1
        plain = struct.pack("<BIIIBB", KIND_EVENT, self.stream, self.seq, self.seq, etype, len(payload)) + payload
        self.seal(plain, False)
        now = time.monotonic()
        self.resend += [(now + 0.3, plain), (now + 0.9, plain)]

    # --- поведение ---
    def change_mood(self, now):
        rnd = self.rnd
        self.mood = rnd.choices(MOODS, MOOD_WEIGHTS)[0]
        if self.mood == "ram" and any(b is not self and b.mood == "ram" for b in self.fleet.bots):
            self.mood = "walk"  # больше одной машины-тарана сразу — уже свалка
        self.mood_until = now + rnd.uniform(20, 45)
        drive = {"shoot": False, "ram": True}.get(self.mood, rnd.random() < 0.5)
        if drive != self.driver:
            self.driver = drive
            self.car_serial = self.car_serial % 0xFFFF + 1  # новая машина — новый номер
            self.speed, self.key_at, self.claim_at = 0.0, 0.0, 0.0
        self.goal, self.rest_until = None, 0.0

    def think(self, now):
        """Нападение на игрока: куда идти (ехать), когда стрелять и когда удар машиной засчитан."""
        if now >= self.mood_until:
            self.change_mood(now)
        self.aiming = False
        found = self.fleet.target(now, self.x, self.y) if self.mood != "walk" else None
        if not found:
            return
        member, (tx, ty, tz) = found
        rnd = self.rnd
        dx, dy = tx - self.x, ty - self.y
        dist = math.hypot(dx, dy)
        if self.mood == "ram" and self.driver:
            if now < self.ram_wait:
                return  # только что сбил: отъезжает и разворачивается
            # Цель — чуть дальше игрока: перед ним машина не тормозит.
            far = 25 / max(dist, 0.1)
            self.goal, self.cruise, self.rest_until = (tx + dx * far, ty + dy * far), 22.0, 0.0
            if dist < 3.5 and self.speed > 6:
                self.ram_wait, self.goal = now + 9, None
                self.post(EV_HIT, struct.pack("<BHI", member, rnd.randint(60, 110), 0))
        elif self.mood == "shoot" and not self.driver:
            if dist > 22:
                self.goal, self.cruise, self.rest_until = (tx, ty), 5.5, 0.0
            else:  # встал и повернулся к игроку
                self.goal, self.rest_until = None, now + 0.4
                self.yaw = math.degrees(math.atan2(-dx, dy))
            if dist < 45:
                self.aiming = True
                if now >= self.fire_at:
                    self.fire_at = now + rnd.uniform(0.9, 2.2)
                    hit = rnd.random() < 0.45
                    miss = 0.1 if hit else 1.8
                    self.aim = (tx + rnd.uniform(-miss, miss), ty + rnd.uniform(-miss, miss), tz + 0.3)
                    self.shots = (self.shots + 3) & 0xFFFF
                    self.shooting_until, self.body_at = now + 0.4, 0.0
                    if hit:
                        self.post(EV_HIT, struct.pack("<BHI", member, rnd.randint(6, 14), self.weapon))

    def pick_goal(self, now):
        rnd, area = self.rnd, (DRIVE_AREA if self.driver else WANDER)
        a, r = rnd.uniform(0, 2 * math.pi), rnd.uniform(0, area)
        self.goal = (SPAWN[0] + r * math.cos(a), SPAWN[1] + r * math.sin(a))
        if self.driver:
            self.cruise = rnd.uniform(9, 22)  # 30…80 км/ч
        else:
            self.cruise = rnd.choice((1.4, 1.5, 1.7, 3.2, 5.5))  # шаг, быстрый шаг, бег, спринт

    def place(self, now, dead=False):
        dt = 0.0 if self.moved_at is None else min(now - self.moved_at, 0.5)
        self.moved_at = now
        rnd = self.rnd
        if dead:
            self.speed, self.goal = 0.0, None
        elif now < self.rest_until:
            self.speed = max(0.0, self.speed - (6 if self.driver else 4) * dt)
        else:
            if self.goal is None:
                self.pick_goal(now)
            gx, gy = self.goal
            dx, dy = gx - self.x, gy - self.y
            dist = math.hypot(dx, dy)
            if dist < (6 if self.driver else 1.0):
                self.goal = None
                if rnd.random() < 0.5:  # постоять: осмотреться, «почитать чат»
                    self.rest_until = now + rnd.uniform(1.5, 8 if self.driver else 12)
            else:
                want = math.degrees(math.atan2(-dx, dy))
                diff = (want - self.yaw + 180) % 360 - 180
                rate = 55 if self.driver else 300  # град/с: машина поворачивает плавно, человек — почти сразу
                self.yaw += max(-rate * dt, min(rate * dt, diff))
                self.yaw = (self.yaw + 180) % 360 - 180
                target = self.cruise
                if self.driver:  # притормозить в повороте и перед целью
                    target *= max(0.35, 1 - abs(diff) / 120)
                    target = min(target, max(4.0, dist * 0.6))
                if self.speed < target:
                    self.speed = min(target, self.speed + (4 if self.driver else 6) * dt)
                else:
                    self.speed = max(target, self.speed - (7 if self.driver else 6) * dt)
        h = math.radians(self.yaw)
        vx, vy = -math.sin(h) * self.speed, math.cos(h) * self.speed
        self.x += vx * dt
        self.y += vy * dt
        return self.x, self.y, vx, vy, self.yaw

    def tick(self, now, t):
        if not self.member:
            if now >= self.hello_at:
                self.hello_at = now + 1.0
                self.raw(MAGIC + struct.pack("<BI", CREATE, PUBLIC_SESSION) + self.fleet.verifier)
            return
        if now - self.heard > 45:
            self.member = 0
            return
        due = [p for t, p in self.resend if now >= t]
        self.resend = [(t, p) for t, p in self.resend if now < t]
        for plain in due:
            self.seal(plain, False)
        dead = now < self.dead_until
        if not dead:
            self.think(now)
        x, y, vx, vy, heading = self.place(now, dead)
        if now >= self.ping_at:
            self.ping_at = now + 2
            self.raw(self.header(PING) + struct.pack("<I", int(now * 1000) & 0xFFFFFFFF))
            self.seal(struct.pack("<BH", KIND_PING, min(self.rtt, 9999)), False)
        if now >= self.where_at:
            self.where_at = now + 1
            self.raw(self.header(WHERE) + struct.pack("<iii", round(x), round(y), round(SPAWN[2])))
        car_id = (self.member << 16) | self.car_serial
        if self.driver and now >= self.claim_at:
            self.claim_at = now + 1
            self.raw(self.header(CLAIM) + struct.pack("<IBHiii", car_id, CLAIM_DRIVE, 0, round(x), round(y), round(SPAWN[2])))
        ground = SPAWN[2] - PED_UP
        state = {"flags": FLAG_READY | (FLAG_VEHICLE | FLAG_DRIVER if self.driver else 0), "sent_ms": int(now * 1000) & 0xFFFFFFFF,
                 "nick": self.nick, "ped_model": self.ped_model, "car_model": self.car_model, "speed": self.speed,
                 "heading": heading, "car_id": car_id}
        if self.driver:
            state["pos"] = (x, y, ground + CAR_UP)
            state["rot"] = (0.0, 0.0, heading)
            state["vel"] = (vx, vy, 0.0)
        else:
            state["pos"] = (x, y, SPAWN[2])
        key = now >= self.key_at
        if key:
            self.key_at = now + 1
        self.seal(compact(state, key), True)
        if now >= self.body_at:
            self.body_at = now + 0.5
            flags = (BODY_AIM if self.aiming else 0) | (BODY_SHOOT if now < self.shooting_until else 0)
            self.seal(body(min(100, self.health // 2), dead, self.weapon, self.aim, self.shots, flags), False)

    def leave(self, back_in=None):
        if self.member:
            self.raw(self.header(LEAVE))
        if back_in is not None:
            self.member = 0
            self.hello_at = time.monotonic() + back_in


class Chat(asyncio.DatagramProtocol):
    """Подписка флота на общий чат сервера (как у мода): через неё боты сообщают о своих смертях в список убийств."""

    def __init__(self):
        self.uid = bytes([1]) + os.urandom(15)
        self.cookie, self.listening, self.transport, self.renew_at = bytes(4), False, None, 0.0

    def connection_made(self, transport):
        self.transport = transport

    def listen(self):
        self.transport.sendto(MAGIC + bytes([LISTEN]) + self.uid + self.cookie + bytes(7))

    def datagram_received(self, data, addr):
        if len(data) == 10 and data[:4] == MAGIC and data[4] == HELLO:
            first = self.cookie != data[5:9]
            self.cookie, self.listening = data[5:9], data[9] == 1
            if first:
                self.listen()  # второй LISTEN — уже с cookie: подписка

    def tick(self, now):
        if self.transport and now >= self.renew_at:
            self.renew_at = now + (30 if self.listening else 2)
            self.listen()

    def report(self, killer, victim, weapon):
        if not self.listening:
            return
        field = lambda s: bytes([len(s.encode()[:24])]) + s.encode()[:24]
        self.transport.sendto(MAGIC + bytes([KILL]) + self.uid + self.cookie + field(killer) + field(victim) +
                              struct.pack("<I", weapon))


class Fleet:
    def __init__(self, args):
        self.args = args
        # На сервере с паролем общая игра шифруется им же (пароль — из окружения, как у сервера).
        key, self.verifier = derive(os.environ.get("LEONIX_SERVER_PASSWORD") or PUBLIC_PASSWORD, PUBLIC_SESSION)
        self.cipher = AESGCM(key)
        self.bots = []
        self.errors = self.kills = 0
        self.nicks = {}  # номер участника -> ник (из ключевых кадров игроков)
        self.names = random.SystemRandom()
        self.used = set()  # уже взятые в этом запуске ники: новым ботам они не достаются
        self.players = {}  # номер участника-человека -> где он, жив ли и с какого момента его можно трогать
        self.chat = Chat()

    def members(self):
        return {b.member for b in self.bots if b.member}

    def saw_player(self, member, where):
        now = time.monotonic()
        player = self.players.get(member)
        if not player or now - player["seen"] > 10:
            player = self.players[member] = {"dead": False, "safe_until": now + SAFE_JOINED}
        player["pos"], player["seen"] = where, now

    def saw_body(self, member, dead):
        player = self.players.get(member)
        if not player:
            return
        if player["dead"] and not dead:
            player["safe_until"] = time.monotonic() + SAFE_RESPAWNED
        player["dead"] = dead

    def target(self, now, x, y):
        """Ближайший к (x, y) живой игрок у общей площадки: (участник, место) или None."""
        ours = self.members()
        near = [(math.hypot(p["pos"][0] - x, p["pos"][1] - y), member, p["pos"]) for member, p in self.players.items()
                if member not in ours and not p["dead"] and now - p["seen"] < 3 and now >= p["safe_until"]
                and math.hypot(p["pos"][0] - SPAWN[0], p["pos"][1] - SPAWN[1]) < DRIVE_AREA + 60
                and abs(p["pos"][2] - SPAWN[2]) < 8]
        if not near:
            return None
        _, member, where = min(near)
        return member, where

    def new_nick(self):
        while True:
            nick = make_nick(self.names)
            if nick.lower() not in self.used:
                self.used.add(nick.lower())
                return nick

    def rename_all(self):
        """Все боты выходят и по одному возвращаются под новыми никами, как будто зашли другие люди."""
        if len(self.used) > 5000:
            self.used.clear()
        for bot in self.bots:
            bot.leave(back_in=self.names.uniform(3.0, 40.0))
            bot.roster = []
            bot.nick = self.new_nick()
            bot.ped_model = model_key(self.names.choice(PEDS))
            bot.health, bot.dead_until = 200, 0.0
            bot.weapon, bot.mood = self.names.choice(WEAPONS), "walk"

    def report_kill(self, killer, victim, weapon):
        self.chat.report(killer, victim, weapon)

    async def run(self):
        loop = asyncio.get_running_loop()
        if hasattr(signal, "SIGTERM") and os.name != "nt":
            loop.add_signal_handler(signal.SIGTERM, asyncio.current_task().cancel)  # finally ниже успеет сказать LEAVE
        for i in range(self.args.count):
            source = (f"127.0.0.{i + 2}", 0) if self.args.host in ("127.0.0.1", "localhost") else None
            bot = Bot(self, i)
            await loop.create_datagram_endpoint(lambda bot=bot: bot, remote_addr=(self.args.host, self.args.port), local_addr=source)
            self.bots.append(bot)
        chat_source = ("127.0.0.250", 0) if self.args.host in ("127.0.0.1", "localhost") else None
        await loop.create_datagram_endpoint(lambda: self.chat, remote_addr=(self.args.host, self.args.port), local_addr=chat_source)
        started = time.monotonic()
        step = 1.0 / self.args.rate
        report_at = started + 30
        human_since = 0.0
        every = getattr(self.args, "rename_minutes", RENAME_MINUTES) * 60
        rename_at = started + every
        try:
            while True:
                now = time.monotonic()
                if every > 0 and now >= rename_at:
                    rename_at = now + every
                    logging.info("bots leave and come back under new nicks")
                    self.rename_all()
                self.chat.tick(now)
                for bot in self.bots:
                    bot.tick(now, now - started)
                # Хозяин сессии ведёт время и погоду у всех — это должен быть человек. Хозяин — бот, а в игре есть
                # живой игрок (3 с подряд, чтобы не спутать с ботом, который только входит): все боты выходят и
                # через 2 с входят снова, хозяином становится игрок.
                ours = {b.member for b in self.bots if b.member}
                eye = next((b for b in self.bots if b.member and b.roster), None)
                human = eye and eye.host in ours and any(m not in ours for m in eye.roster)
                human_since = (human_since or now) if human else 0.0
                if human and now - human_since >= 3:
                    human_since = 0.0
                    logging.info("a player is in the game but bot member %d hosts it: bots step out for 2 s", eye.host)
                    for bot in self.bots:
                        bot.leave(back_in=2.0)
                        bot.roster = []
                if now >= report_at:
                    report_at = now + 60
                    logging.info("%d of %d bots in the game, kills %d, errors %d", sum(1 for b in self.bots if b.member),
                                 len(self.bots), self.kills, self.errors)
                await asyncio.sleep(max(0.0, step - (time.monotonic() - now)))
        finally:
            for bot in self.bots:
                bot.leave()


def main():
    parser = argparse.ArgumentParser(description="LeoniX bots that join the public game like real players")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=27015)
    parser.add_argument("--count", type=int, default=5)
    parser.add_argument("--rate", type=float, default=10.0, help="movement frames per second per bot")
    parser.add_argument("--rename-minutes", type=float, default=RENAME_MINUTES, help="bots rejoin with new nicks this often, 0 = never")
    args = parser.parse_args()
    args.count = max(1, min(args.count, 200))
    args.rate = max(1.0, min(args.rate, 30.0))
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    # systemctl stop шлёт SIGTERM: Fleet.run отменяется, и боты успевают сказать серверу LEAVE — их места
    # освобождаются сразу, а не через 15 с тишины.
    # Windows: стандартный цикл перестаёт читать UDP после «порт недоступен» (сервер перезапускается).
    if os.name == "nt":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
    try:
        asyncio.run(Fleet(args).run())
    except (KeyboardInterrupt, asyncio.CancelledError):
        pass


if __name__ == "__main__":
    main()
