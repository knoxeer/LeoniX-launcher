#!/usr/bin/env python3
# project: TheVild
# LeoniX co-op relay. Python 3.8+, standard library only.
#
# Сервер только сводит игроков одной сессии и пересылает их пакеты друг другу. Он не знает пароль сессии
# (хранит только проверочный хеш), не может расшифровать игровые данные и чат и никогда не показывает
# список сессий: войти можно, только зная номер и пароль. Ник игрока сервер видит, только если игрок сам
# разрешил показывать его в списке игроков лаунчера (пакет PRESENCE).
#
#   python3 leonix_coop_server.py --port 27015 --name "Мой сервер" --mode "Свободная игра" --language "Русский"
#
# Протокол (little-endian), каждый пакет начинается с b"LXC1" и типа:
#   0x01 CREATE   session u32, verifier[32]       -> 0x81 WELCOME или 0x82 ERROR
#   0x02 JOIN     session u32, verifier[32]       -> 0x81 WELCOME или 0x82 ERROR
#   0x03 DATA     session u32, member u8, blob    -> пересылается остальным участникам как есть
#   0x04 PING     session u32, member u8, t u32   -> 0x84 PONG t u32
#   0x05 LEAVE    session u32, member u8
#   0x06 QUERY    what u8, дополнение нулями до размера запроса: ответ никогда не больше запроса
#                 what 0 -> 0x86 INFO (запрос 64 байта), 1 -> 0x88 RULES (512), 2 -> 0x87 PLAYERS (1200),
#                 3 -> 0x89 ONLINE (32 байта: what, затем случайный номер запуска игры id[16])
#                 4 -> 0x91 SKIN (256 байт: what, ключ игрока key[16]): какую модель персонажа запомнили за этим ключом
#                 5 -> 0x92 SAVED (256 байт: what, key[16], model u64, count u8, count × item u32): запомнить модель
#                      и надетые вещи. Ключ — постоянный секрет мода игрока, не номер запуска.
#   0x07 PRESENCE session u32, member u8, nick_len u8, nick: показывать ник в списке игроков
#   0x14 IDENT    session u32, member u8, machine[16]: номер компьютера игрока (хеш от MAC); пишется в журнал
#                 сервера вместе с ником и IP, другим игрокам не отдаётся
#   0x09 LISTEN   id[16], cookie[4], voice u8, нули до 32 байт  -> 0x8A HELLO; с верным cookie адрес слушает общий
#                 чат, а с voice = 1 ещё и голос (лаунчер подписывается без голоса: не слышит и не говорит)
#   0x0A SAY      id[16], cookie[4], nick (len u8 + UTF-8), text (len u8 + UTF-8)  -> 0x8B LINE всем слушателям
#   0x0B VOICE    id[16], cookie[4], seq u16, nick (len u8 + UTF-8), кадр Opus 20 мс  -> 0x8C VOICE остальным слушателям
#   0x11 KILL     id[16], cookie[4], killer (len u8 + UTF-8, пусто — погиб сам), victim (len u8 + UTF-8), weapon u32
#                 -> 0x93 KILLED всем слушателям; сервер хранит последние KILLS_KEEP (с --chat-file — в kills.jsonl рядом)
#   0x0C HISTORY  id[16], cookie[4], before u32, count u8, нули до 32 байт  -> до count строк 0x8B LINE с номерами
#                 меньше before (0xFFFFFFFF — самые новые), от старых к новым, затем 0x8E RANGE
#   0x0D WHERE    session u32, member u8, x i32, y i32, z i32: где игрок, в целых метрах (для области интереса)
#   0x0E NEAR     session u32, member u8, blob: как DATA, но только тем, кто ближе INTEREST_RADIUS; дальним —
#                 не чаще раза в FAR_INTERVAL секунд (метка на карте и список игроков не пропадают)
#   0x0F CLAIM    session u32, member u8, object u32, flags u8, epoch u16, x i32, y i32, z i32:
#                 flags 0 — владелец сообщает, где объект; 1 — игрок за рулём, забирает объект; 2 — объекта больше нет
#   0x10 REPORT   session u32, member u8, len u16, текст: кусок журнала синхронизации игрока (до 1000 байт). С --report-dir
#                 сервер дописывает его в файл <день>.jsonl (время, сессия, участник, текст) — для разбора
#                 расхождений; адрес игрока туда не пишется. Без --report-dir куски отбрасываются.
#   0x8F OWNER    session u32, count u8, count × (object u32, owner u8, epoch u16): владелец 0 — объект ничей
#                 (никого рядом, ждёт), 255 — объект удалён из реестра
#   0x91 SKIN     found u8, model u64, count u8, count × item u32 (до SKIN_ITEMS)
#   0x92 SAVED    ok u8
#   0x90 TUNE     session u32, set u32, count u8, count × (id u8, value f32): настройки синхронизации (набор №1043).
#                 Мод зажимает каждое значение в свои границы; чего нет — по умолчанию
#   0x12 ANNOUNCE cookie[4], нули до 16 байт: игровой сервер просит каталог (--master) внести его в список; шлётся раз в
#                 ANNOUNCE_EVERY секунд с того же порта, на котором сервер принимает игроков
#   0x06 QUERY 6  (1200 байт) -> 0x95 SERVERS, отвечает только каталог
#   0x94 LISTED   cookie[4], listed u8, IPv4[4], port u16: listed = 0 — повторить ANNOUNCE с этим cookie (проверка
#                 адреса), 1 — внесён в список под этим адресом
#   0x95 SERVERS  count u8, count × (IPv4[4], port u16)
#   0x81 WELCOME  session u32, member u8, max u8
#   0x82 ERROR    code u8 (1 номер занят, 2 неверный номер или пароль, 3 сессия заполнена, 4 слишком часто,
#                 6 сервер заполнен: игроков во всех сессиях уже --max-players,
#                 5 вас нет в сессии, 7 нет своего ника (пусто или Player), 8 ник уже занят)
#   0x83 ROSTER   session u32, host u8, count u8, members[count] u8
#   0x86 INFO     version u8 = 3, max_members u8, sessions u16, players u16, затем строки name, mode, language
#                 (каждая: len u8 + UTF-8), затем max_players u16 (0 — без ограничения)
#   0x87 PLAYERS  total u16, count u8, count × (nick: len u8 + UTF-8, seconds online u32)
#   0x88 RULES    count u8, count × (key, value: len u8 + UTF-8)
#   0x89 ONLINE   online u32: сколько игр с модом отметились за последние ONLINE_TIMEOUT секунд
#   0x8A HELLO    cookie[4], listening u8
#   0x8B LINE     seq u32, time u32 (Unix, UTC), nick (len u8 + UTF-8), text (len u8 + UTF-8)
#   0x8C VOICE    speaker u16, seq u16, nick (len u8 + UTF-8), кадр Opus
#   0x8D DENIED   what u8 (1 слишком часто, 2 эфир занят), для SAY, VOICE и HISTORY
#   0x8E RANGE    first u32, last u32: номера самой старой и самой новой строки истории (0, 0 — истории нет)
#   0x93 KILLED   seq u32, time u32, killer, victim (len u8 + UTF-8 каждый), weapon u32: строка списка убийств.
#                 Новому слушателю — последние KILLS_RECENT, от старых к новым.
#
# Общий чат и голос: игрок сначала шлёт LISTEN без cookie и получает cookie, вычисленный из его адреса и
# номера запуска; второй LISTEN с этим cookie подписывает адрес на чат и голос. Так сервер шлёт сообщения
# только адресам, которые действительно получают его ответы (подменить адрес отправителя и направить
# поток на чужой компьютер нельзя). Подписка живёт LISTEN_TIMEOUT секунд, мод обновляет её раз в 30 секунд.
# История чата хранится вся: с --chat-file каждое сообщение (номер, время, ник, текст) дописывается в файл
# JSON Lines и переживает перезапуск сервера; без файла — только в памяти. Новый слушатель сразу получает
# последние CHAT_RECENT строк, более старые клиент подгружает запросом HISTORY. Голос не хранится вовсе.
#
# Реестр объектов (машин): сервер не знает, что это за машины, — только номер, владельца, эпоху и примерное
# место. Владелец считает физику объекта в своей игре и рассылает его состояние; остальные держат копии.
# Сервер решает споры (у кого эпоха выше, при равной — у меньшего номера) и передаёт владение: ушёл
# владелец или отошёл от стоящей машины дальше HANDOFF_FAR — её получает ближайший игрок не дальше
# HANDOFF_NEAR; никого рядом нет — машина ничья и ждёт, пока кто-то подойдёт.
#
# Счётчик онлайн: мод раз в 30 секунд присылает QUERY 3 со случайным номером своего запуска (не ник и не
# данные игры). Сервер держит номера в памяти, пока они обновляются, и ничего не пишет на диск. С одного
# адреса учитывается не больше ONLINE_PER_IP номеров, чтобы счётчик нельзя было накрутить.
import argparse
import asyncio
import collections
import hashlib
import hmac
import json
import logging
import os
import re
import socket
import struct
import time

MAGIC = b"LXC1"
CREATE, JOIN, DATA, PING, LEAVE, QUERY, PRESENCE = 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07
WHERE, NEAR, CLAIM, REPORT, OWNER, TUNE = 0x0D, 0x0E, 0x0F, 0x10, 0x8F, 0x90
WELCOME, ERROR, ROSTER, PONG, INFO, PLAYERS, RULES, ONLINE = 0x81, 0x82, 0x83, 0x84, 0x86, 0x87, 0x88, 0x89
QUERY_SIZES = {0: 64, 1: 512, 2: 1200, 3: 32, 4: 256, 5: 256, 6: 1200, 7: 1200}
RTT, PINGS = 0x13, 0x96  # игрок сообщает свой пинг (session u32, member u8, мс u16); QUERY 7 -> count × (ник, пинг u16)
ANNOUNCE, LISTED, SERVERS = 0x12, 0x94, 0x95
IDENT = 0x14  # номер компьютера игрока (16 байт: отпечаток MAC-адреса, сам адрес не передаётся)
ANNOUNCE_EVERY = 30     # секунд между отметками игрового сервера в каталоге
ANNOUNCE_TIMEOUT = 100.0  # три пропущенные отметки — сервер исчезает из списка
DIRECTORY_MAX, DIRECTORY_PER_IP = 1000, 8
DIRECTORY_SHOWN = 190   # столько адресов помещается в один ответ
SKIN, SAVED = 0x91, 0x92
SKIN_ITEMS = 48       # столько же вещей, сколько мод шлёт друзьям (LOOK_MAX)
SKINS_MAX = 100000
LISTEN, SAY, VOICE, HISTORY, KILL = 0x09, 0x0A, 0x0B, 0x0C, 0x11
KILLED = 0x93
KILLS_KEEP = 200        # убийств в памяти и в файле после перезапуска
KILLS_RECENT = 6        # сразу новому слушателю — столько видно в списке убийств мода
HELLO, LINE, VOICE_OUT, DENIED, RANGE = 0x8A, 0x8B, 0x8C, 0x8D, 0x8E
DENY_RATE, DENY_BUSY = 1, 2
E_TAKEN, E_WRONG, E_FULL, E_RATE, E_GONE, E_SERVER_FULL = 1, 2, 3, 4, 5, 6
E_NICK, E_NICK_TAKEN = 7, 8
NICK_TIMEOUT = 10.0   # без своего ника дольше не держим
NICK_STALE = 4.0      # столько молчит прежнее соединение того же игрока, чтобы его можно было заменить
VERSION = "1.9.0"
GAME = "1.0.2.1"

MAX_PACKET = 1400
MEMBER_TIMEOUT = 15.0
ONLINE_TIMEOUT = 75.0   # мод отмечается раз в 30 с: две потерянные отметки подряд ещё не выкидывают игрока
ONLINE_PER_IP = 3       # несколько компьютеров за одним роутером; больше с одного адреса — накрутка
ONLINE_MAX = 200000
LISTEN_TIMEOUT = 75.0
LISTEN_PER_IP = 8
SESSION_LIMIT = 50  # игроков в одной сессии — не больше (--max-members выше этого урезается)
LISTEN_MAX = 5000
CHAT_RECENT = 50        # строк истории сразу при подписке
HISTORY_PAGE = 50       # строк за один запрос HISTORY
CHAT_MEMORY = 50000     # последних строк в памяти; старые читаются из файла
CHAT_TEXT = 120         # знаков в сообщении
VOICE_SPEAKERS = 4      # одновременно говорящих: каждый говорящий — это поток всем слушателям
VOICE_HOLD = 0.6        # секунд тишины, после которых место в эфире освобождается
VOICE_FRAME = 400       # байт кадра Opus 20 мс — с большим запасом
INTEREST_RADIUS = 424.0 # м: ближе — кадры движения целиком
FAR_INTERVAL = 1.0      # с: дальним — один кадр в секунду
WHERE_TIMEOUT = 5.0     # с: место игрока устарело — шлём ему всё, как без области интереса
OBJECTS_MAX = 256       # объектов в сессии
HANDOFF_NEAR = 150.0    # м: ничья или брошенная машина достаётся игроку не дальше этого
HANDOFF_FAR = 300.0     # м: владелец ушёл от стоящей машины дальше — её отдают ближайшему
DRIVE_CONTEST = 2.0     # с: две заявки «за рулём» чаще этого — спор, решает эпоха
ORPHAN_TIMEOUT = 600.0  # с: ничья машина без вестей удаляется из реестра
REPORT_TEXT = 1000      # байт в одном куске журнала
REPORT_DAY_MAX = 200 * 1024 * 1024  # байт журналов в день: дальше не пишем, чтобы не забить диск


def text(value, limit):
    raw = str(value).encode("utf-8")[:limit]
    return raw.decode("utf-8", "ignore").encode("utf-8")


def field(raw):
    return bytes([len(raw)]) + raw


class Bucket:
    def __init__(self, rate, burst):
        self.rate, self.burst, self.tokens, self.at = rate, burst, burst, time.monotonic()

    def take(self, cost=1.0):
        now = time.monotonic()
        self.tokens = min(self.burst, self.tokens + (now - self.at) * self.rate)
        self.at = now
        if self.tokens < cost:
            return False
        self.tokens -= cost
        return True


class Member:
    def __init__(self, addr):
        self.addr, self.seen, self.joined, self.nick = addr, time.monotonic(), time.monotonic(), b""
        self.rtt = 0xFFFF  # пинг, который сообщил сам игрок; 0xFFFF — ещё не сообщал
        self.machine = ""  # номер компьютера (IDENT); пусто — мод старой версии или запуск без лаунчера
        self.pos, self.pos_at = None, 0.0
        self.reports = Bucket(3.0, 16)  # кусков журнала в секунду
        self.far_sent = {}  # от кого -> когда переслали последний дальний кадр
        self.stats = Stats()


class Stats:
    """Что сервер видел от игрока и переслал ему за 10 с — для журнала сервера (сверка с журналами игроков)."""

    def __init__(self):
        self.frames = self.bytes = self.where = self.claims = self.gaps = 0
        self.gap_max = self.gap_sum = self.gap_sq = 0.0
        self.frame_at = 0.0
        self.full = self.far = self.skipped = 0  # кадры других игроков: переслано полностью, редким дальним, пропущено

    def frame(self, size):
        now = time.monotonic()
        if self.frame_at:
            gap = (now - self.frame_at) * 1000
            self.gap_max = max(self.gap_max, gap)
            self.gap_sum += gap
            self.gap_sq += gap * gap
            self.gaps += gap > 250
        self.frame_at = now
        self.frames += 1
        self.bytes += size


class Thing:
    """Объект реестра: владелец (0 — ничей), эпоха, примерное место, едет ли кто-то за рулём."""

    def __init__(self, owner, epoch, pos):
        self.owner, self.epoch, self.pos, self.driven = owner, epoch, pos, False
        self.seen = self.drive_at = time.monotonic()


def newer(a, b):
    """Эпоха a новее b (16 бит по кругу)."""
    d = (a - b) & 0xFFFF
    return 0 < d < 0x8000


def wins(epoch_a, member_a, epoch_b, member_b):
    return newer(epoch_a, epoch_b) or (epoch_a == epoch_b and member_a < member_b)


def distance(a, b):
    return ((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2) ** 0.5


class Session:
    def __init__(self, sid, verifier):
        self.sid, self.verifier = sid, verifier
        self.members = {}  # member id -> Member
        self.host = 1
        self.things = {}   # номер объекта -> Thing

    def member_of(self, addr):
        for mid, member in self.members.items():
            if member.addr == addr:
                return mid
        return 0


def own_nick(nick):
    """Свой ли это ник: пустой и «Player» с номером или без - нет."""
    return bool(nick) and not re.fullmatch(r"player[ _-]?\d*", nick, re.IGNORECASE)


def clean(raw, limit):
    value = raw.decode("utf-8", "ignore")
    value = "".join(c for c in value if c.isprintable()).strip()
    return value[:limit]


# Настройки синхронизации копий — один постоянный набор №1043, его получает каждый игрок. Порядок значений — как TuneId
# в моде: delay_min, jitter_k, predict_car, walk_glide, blend_time, car_gain, car_bias, car_snap, near_rate, walk_lead,
# walk_stuck, walk_pull.
SYNC_SET = 1043
SYNC_VALUES = (0.07, 1.5, 0.05, 0.3, 0.45, 1.1, 0.0, 3.5, 10.0, 0.28, 1.9, 7.0)


def sync_packet(sid):
    body = b"".join(struct.pack("<Bf", i, value) for i, value in enumerate(SYNC_VALUES))
    return struct.pack("<IIB", sid, SYNC_SET, len(SYNC_VALUES)) + body


class Skins:
    """Модель персонажа и надетые вещи по постоянному ключу игрока: при входе в игру мод одевает игрока так же."""

    def __init__(self, path):
        self.path, self.items, self.dirty_at = path, {}, 0.0
        if path and os.path.exists(path):
            try:
                with open(path, encoding="utf-8") as f:
                    for key, entry in json.load(f).items():
                        if len(key) == 32 and isinstance(entry, dict):
                            self.items[key] = {"model": int(entry["model"]) & 0xFFFFFFFFFFFFFFFF,
                                               "look": [int(x) & 0xFFFFFFFF for x in entry.get("look", [])][:SKIN_ITEMS],
                                               "time": int(entry.get("time", 0))}
            except (OSError, ValueError, KeyError, TypeError) as error:
                logging.warning("skins: %s", error)

    def get(self, key):
        return self.items.get(key.hex())

    def put(self, key, model, look):
        if len(self.items) >= SKINS_MAX and key.hex() not in self.items:  # самый давний уступает место
            del self.items[min(self.items, key=lambda k: self.items[k]["time"])]
        self.items[key.hex()] = {"model": model, "look": look[:SKIN_ITEMS], "time": int(time.time())}
        if not self.dirty_at:
            self.dirty_at = time.monotonic()

    def flush(self, force=False):
        if not self.path or not self.dirty_at or (not force and time.monotonic() - self.dirty_at < 5):
            return
        self.dirty_at = 0.0
        try:
            with open(self.path + ".tmp", "w", encoding="utf-8") as f:
                json.dump(self.items, f)
            os.replace(self.path + ".tmp", self.path)
        except OSError as error:
            logging.warning("skins: %s", error)


class KillLog:
    """Список убийств: последние KILLS_KEEP. В файле — по строке JSON на убийство, переживает перезапуск сервера."""

    def __init__(self, path):
        self.path = path
        self.items = collections.deque(maxlen=KILLS_KEEP)  # готовые пакеты KILLED
        self.last = 0
        if path and os.path.exists(path):
            with open(path, "rb") as f:
                for raw in f:
                    try:
                        entry = json.loads(raw)
                        self.last = int(entry["seq"])
                        self.items.append(self.pack(self.last, int(entry["time"]), str(entry["killer"]), str(entry["victim"]),
                                                    int(entry["weapon"])))
                    except (ValueError, KeyError, TypeError):
                        continue
            logging.info("kill log: %d kills from %s", len(self.items), path)

    @staticmethod
    def pack(seq, stamp, killer, victim, weapon):
        return (struct.pack("<II", seq, stamp & 0xFFFFFFFF) + field(text(killer, 24)) + field(text(victim, 24)) +
                struct.pack("<I", weapon & 0xFFFFFFFF))

    def append(self, killer, victim, weapon):
        self.last += 1
        stamp = int(time.time())
        if self.path:
            with open(self.path, "a", encoding="utf-8") as f:
                f.write(json.dumps({"seq": self.last, "time": stamp, "killer": killer, "victim": victim, "weapon": weapon},
                                   ensure_ascii=False) + "\n")
            if len(self.items) == KILLS_KEEP and self.last % KILLS_KEEP == 0:
                self.compact()
        packet = self.pack(self.last, stamp, killer, victim, weapon)
        self.items.append(packet)
        return packet

    def compact(self):
        """Файл не растёт без конца: раз в KILLS_KEEP убийств в нём остаются только последние KILLS_KEEP."""
        rows = []
        for packet in self.items:
            seq, stamp = struct.unpack_from("<II", packet)
            at = 8
            killer = packet[at + 1:at + 1 + packet[at]].decode("utf-8", "ignore")
            at += 1 + packet[at]
            victim = packet[at + 1:at + 1 + packet[at]].decode("utf-8", "ignore")
            at += 1 + packet[at]
            weapon = struct.unpack_from("<I", packet, at)[0]
            rows.append(json.dumps({"seq": seq, "time": stamp, "killer": killer, "victim": victim, "weapon": weapon},
                                   ensure_ascii=False))
        with open(self.path + ".tmp", "w", encoding="utf-8") as f:
            f.write("\n".join(rows) + "\n")
        os.replace(self.path + ".tmp", self.path)

    def recent(self, count):
        return list(self.items)[-count:]


class ChatLog:
    """Вся история чата. Номера строк идут подряд с 1; в файле — по строке JSON на сообщение."""

    def __init__(self, path):
        self.path = path
        self.offsets = []    # номер - 1 -> смещение строки в файле
        self.recent = collections.OrderedDict()  # номер -> готовый пакет, последние CHAT_MEMORY
        self.first, self.last = 0, 0
        self.file = None
        if path:
            self.load()
            self.file = open(path, "ab")

    @staticmethod
    def pack(seq, stamp, nick, message):
        return struct.pack("<II", seq, stamp & 0xFFFFFFFF) + field(text(nick, 24)) + field(text(message, 255))

    def remember(self, seq, packet):
        self.recent[seq] = packet
        while len(self.recent) > CHAT_MEMORY:
            self.recent.popitem(last=False)

    def load(self):
        if not os.path.exists(self.path):
            return
        good = 0
        with open(self.path, "rb") as f:
            while True:
                at = f.tell()
                raw = f.readline()
                if not raw:
                    break
                try:
                    entry = json.loads(raw)
                    if not raw.endswith(b"\n"):
                        raise ValueError("unfinished line")
                    seq = len(self.offsets) + 1
                    self.offsets.append(at)
                    self.remember(seq, self.pack(seq, int(entry["time"]), str(entry["nick"]), str(entry["text"])))
                    good = f.tell()
                except (ValueError, KeyError, TypeError):
                    logging.warning("chat log: dropping a damaged tail at byte %d", at)
                    break
        if good != os.path.getsize(self.path):
            with open(self.path, "r+b") as f:
                f.truncate(good)  # оборванная запись (сервер выключили посреди строки)
        self.last = len(self.offsets)
        self.first = 1 if self.last else 0
        logging.info("chat log: %d messages from %s", self.last, self.path)

    def append(self, nick, message):
        seq = self.last + 1
        stamp = int(time.time())
        if self.file:
            raw = (json.dumps({"seq": seq, "time": stamp, "nick": nick, "text": message}, ensure_ascii=False) + "\n").encode()
            self.offsets.append(self.file.tell())
            self.file.write(raw)
            self.file.flush()
            os.fsync(self.file.fileno())
        self.last = seq
        if not self.first:
            self.first = 1
        packet = self.pack(seq, stamp, nick, message)
        self.remember(seq, packet)
        if not self.file:
            self.first = next(iter(self.recent))  # без файла старое вытесняется из памяти
        return packet

    def lines(self, low, high):
        out, missing = [], []
        for seq in range(max(low, self.first), min(high, self.last) + 1):
            packet = self.recent.get(seq)
            if packet is None:
                missing.append(seq)
            out.append((seq, packet))
        if missing and self.path:
            with open(self.path, "rb") as f:
                read = {}
                for seq in missing:
                    f.seek(self.offsets[seq - 1])
                    entry = json.loads(f.readline())
                    read[seq] = self.pack(seq, int(entry["time"]), str(entry["nick"]), str(entry["text"]))
            out = [(seq, packet or read.get(seq)) for seq, packet in out]
        return [packet for _, packet in out if packet]


class Listener:
    def __init__(self, uid, number):
        self.uid, self.number, self.seen = uid, number, time.monotonic()
        self.voice_on = False
        self.say = Bucket(0.5, 4)        # сообщение в 2 секунды, до 4 подряд
        self.history = Bucket(1.0, 5)    # страниц истории в секунду
        self.kills = Bucket(0.5, 5)      # сообщений об убийстве: смерть раз в 2 с, до 5 подряд
        self.voice = Bucket(60.0, 120)   # кадров голоса в секунду
        self.spoke = 0.0


class Relay(asyncio.DatagramProtocol):
    def __init__(self, args):
        self.max_members, self.max_sessions = max(2, min(args.max_members, SESSION_LIMIT)), args.max_sessions
        self.max_players = max(0, min(args.max_players, 65535))  # 0 — без ограничения
        self.name, self.mode, self.language = text(args.name, 48), text(args.mode, 32), text(args.language, 24)
        self.url = text(args.url, 64)
        self.password = getattr(args, "password", "")
        self.verifiers = {}  # session -> проверочный хеш пароля сервера
        self.started = time.monotonic()
        self.sessions = {}
        self.traffic = {}  # ip -> Bucket for all packets
        self.auth = {}     # ip -> Bucket for CREATE / JOIN (against password guessing)
        self.online = {}   # ip -> {id: last seen}: игры с модом, которые сейчас отмечаются
        self.online_total = 0
        self.secret = os.urandom(32)
        self.listeners = {}  # addr -> Listener: подтверждённые адреса общего чата и голоса
        self.numbers = 0
        self.log = ChatLog(args.chat_file)
        chat_file = args.chat_file
        self.kills = KillLog(os.path.join(os.path.dirname(chat_file) or ".", "kills.jsonl") if chat_file else "")
        self.chat_rate = Bucket(20, 40)  # на весь сервер: защита от лавины сообщений
        self.transport = None
        self.report_dir = args.report_dir
        if self.report_dir:
            os.makedirs(self.report_dir, exist_ok=True)
        skin_file = getattr(args, "skin_file", "") or (os.path.join(self.report_dir, "skins.json") if self.report_dir else "")
        self.skins = Skins(skin_file)
        self.skin_saves = {}  # ip -> Bucket: запоминаний скина
        self.master = getattr(args, "master", False)  # ещё и каталог: принимает отметки других серверов и отдаёт список
        self.public_address = None  # под каким адресом нас видит каталог
        self.directory = {}  # (ip, port) -> когда сервер отмечался
        self.announce_to = None  # адрес каталога, в котором отмечаемся мы сами
        self.announce_cookie = bytes(4)

    def announce(self):
        if self.announce_to:
            self.send(self.announce_to, ANNOUNCE, self.announce_cookie + bytes(7))

    def announced(self, data, addr):
        cookie = self.cookie(addr, b"announce")
        if not hmac.compare_digest(bytes(data[5:9]), cookie):
            return self.send(addr, LISTED, cookie + bytes(7))
        if addr not in self.directory:
            if len(self.directory) >= DIRECTORY_MAX or sum(1 for ip, _ in self.directory if ip == addr[0]) >= DIRECTORY_PER_IP:
                return
            logging.info("directory: %s:%d added", addr[0], addr[1])
        self.directory[addr] = time.monotonic()
        self.send(addr, LISTED, cookie + b"\x01" + socket.inet_aton(addr[0]) + struct.pack("<H", addr[1]))

    def server_list(self, addr):
        now = time.monotonic()
        alive = [a for a, seen in self.directory.items() if now - seen <= ANNOUNCE_TIMEOUT][:DIRECTORY_SHOWN]
        self.send(addr, SERVERS, bytes([len(alive)]) + b"".join(socket.inet_aton(ip) + struct.pack("<H", port) for ip, port in alive))

    def bots(self):
        # Боты (leonix_bots.py) работают на машине сервера, каждый со своего адреса 127.0.0.2 и дальше.
        # Игра самого хозяина заходит с 127.0.0.1 и ботом не считается.
        return sum(1 for session in self.sessions.values() for member in session.members.values()
                   if member.addr[0].startswith("127.") and member.addr[0] != "127.0.0.1")

    def wrong_password(self, sid, verifier):
        # Сервер с паролем: пускаем только тех, у кого проверочный хеш выведен из этого пароля (как в моде).
        if not self.password:
            return False
        if not 100000 <= sid <= 999999:
            return True
        expected = self.verifiers.get(sid)
        if expected is None:
            key = hashlib.pbkdf2_hmac("sha256", self.password.encode(), b"LeoniX coop v1 %d" % sid, 20000, 32)
            expected = hashlib.sha256(key + b"LeoniX coop verifier").digest()
            if len(self.verifiers) < 64:
                self.verifiers[sid] = expected
        return not hmac.compare_digest(expected, bytes(verifier))

    def connection_made(self, transport):
        self.transport = transport

    def send(self, addr, kind, payload=b""):
        self.transport.sendto(MAGIC + bytes([kind]) + payload, addr)

    def players(self):
        return sum(len(s.members) for s in self.sessions.values())

    def roster(self, session):
        ids = sorted(session.members)
        packet = struct.pack("<IBB", session.sid, session.host, len(ids)) + bytes(ids)
        for member in session.members.values():
            self.send(member.addr, ROSTER, packet)

    def refuse(self, session, mid, code, why):
        member = session.members.get(mid)
        if member:
            self.send(member.addr, ERROR, bytes([code]))
            self.drop(session, mid, why)

    def claim_nick(self, session, mid, nick):
        """Свободен ли ник на всём сервере. Замолчавшее соединение с того же IP - это он же, переподключается."""
        me, now, wanted = session.members[mid], time.monotonic(), nick.casefold()
        for other in list(self.sessions.values()):
            for number, member in list(other.members.items()):
                if member is me or member.nick.decode("utf-8", "ignore").casefold() != wanted:
                    continue
                if member.addr[0] != me.addr[0] or now - member.seen <= NICK_STALE:
                    return False
                self.drop(other, number, "replaced")
        return True

    def drop(self, session, mid, why):
        if mid not in session.members:
            return
        del session.members[mid]
        for other in session.members.values():
            other.far_sent.pop(mid, None)
        logging.info("session %06d: member %d left (%s), %d left", session.sid, mid, why, len(session.members))
        self.trace(session, "leave", member=mid, why=why)
        if not session.members:
            del self.sessions[session.sid]
            return
        if session.host == mid:
            session.host = min(session.members)
        self.roster(session)

    def admit(self, session, addr):
        mid = session.member_of(addr)
        if not mid:
            if self.max_players and self.players() >= self.max_players:
                return self.send(addr, ERROR, bytes([E_SERVER_FULL]))  # лишний игрок не входит ни в одну сессию
            if len(session.members) >= self.max_members:
                return self.send(addr, ERROR, bytes([E_FULL]))
            mid = next(i for i in range(1, 256) if i not in session.members)
            session.members[mid] = Member(addr)
            logging.info("session %06d: member %d joined, %d in", session.sid, mid, len(session.members))
            self.trace(session, "join", member=mid)
        session.members[mid].seen = time.monotonic()
        self.send(addr, WELCOME, struct.pack("<IBB", session.sid, mid, self.max_members))
        self.roster(session)
        self.send(addr, TUNE, sync_packet(session.sid))
        if session.things:  # новичку — весь реестр: чьи машины где
            self.owners(session, [(n, t.owner, t.epoch) for n, t in session.things.items()], addr)

    def where_of(self, member):
        now = time.monotonic()
        return member.pos if member.pos is not None and now - member.pos_at < WHERE_TIMEOUT else None

    def near(self, session, mid, data):
        sender = session.members[mid]
        origin = self.where_of(sender)
        now = time.monotonic()
        for other, peer in session.members.items():
            if other == mid:
                continue
            target = self.where_of(peer)
            if origin is None or target is None or distance(origin, target) <= INTEREST_RADIUS:
                self.transport.sendto(data, peer.addr)
                peer.stats.full += 1
            elif now - peer.far_sent.get(mid, 0.0) >= FAR_INTERVAL:
                peer.far_sent[mid] = now
                self.transport.sendto(data, peer.addr)
                peer.stats.far += 1
            else:
                peer.stats.skipped += 1

    def owners(self, session, items, to=None):
        """Сообщить владельцев: всем в сессии или одному адресу. items — [(номер, владелец, эпоха)]."""
        for start in range(0, len(items), 100):
            chunk = items[start:start + 100]
            packet = struct.pack("<IB", session.sid, len(chunk)) + b"".join(struct.pack("<IBH", *item) for item in chunk)
            for target in ([to] if to else [m.addr for m in session.members.values()]):
                self.send(target, OWNER, packet)

    def give(self, session, number, thing, owner, changes, why):
        if owner != thing.owner:
            self.trace(session, "owner", car=number, owner=owner, before=thing.owner, epoch=(thing.epoch + 1) & 0xFFFF, why=why,
                       pos=[round(v) for v in thing.pos])
            thing.owner = owner
            thing.epoch = (thing.epoch + 1) & 0xFFFF
            thing.driven = False
            changes.append((number, owner, thing.epoch))

    def claim(self, session, mid, data):
        number, flags, epoch, x, y, z = struct.unpack_from("<IBHiii", data, 10)
        if not number or flags > 2:
            return
        pos = (float(x), float(y), float(z))
        thing = session.things.get(number)
        now = time.monotonic()
        changes = []
        if flags == 2:
            if thing and thing.owner == mid:
                del session.things[number]
                changes.append((number, 255, thing.epoch))
        elif not thing:
            if len(session.things) >= OBJECTS_MAX:
                return
            thing = session.things[number] = Thing(mid, epoch, pos)
            thing.driven = flags == 1
            changes.append((number, mid, epoch))
        elif flags == 1:
            if thing.owner == mid:
                if newer(epoch, thing.epoch):
                    thing.epoch = epoch
                    changes.append((number, mid, epoch))
            else:
                # Двое за рулём одновременно — как у клиентов: выше эпоха, при равной меньший номер.
                contest = thing.driven and thing.owner in session.members and now - thing.drive_at < DRIVE_CONTEST
                if not contest or wins(epoch, mid, thing.epoch, thing.owner):
                    thing.owner = mid
                    thing.epoch = epoch if newer(epoch, thing.epoch) else (thing.epoch + 1) & 0xFFFF
                    changes.append((number, mid, thing.epoch))
                else:
                    self.trace(session, "refused", car=number, by=mid, asked=epoch, owner=thing.owner, epoch=thing.epoch)
                    self.owners(session, [(number, thing.owner, thing.epoch)], session.members[mid].addr)
                    return
            thing.driven = True
            thing.drive_at = now
        elif thing.owner == mid:
            thing.driven = False
        elif thing.owner == 0:
            thing.owner, thing.driven = mid, False  # ничью машину подобрал тот, кто о ней сообщил
            thing.epoch = (thing.epoch + 1) & 0xFFFF
            changes.append((number, mid, thing.epoch))
        else:
            return
        if thing and number in session.things and thing.owner == mid:
            thing.pos, thing.seen = pos, now
        for car, owner, new_epoch in changes:
            self.trace(session, "owner", car=car, owner=owner, by=mid, epoch=new_epoch, flags=flags, asked=epoch,
                       why=("gone" if owner == 255 else "claim"), pos=[round(v) for v in pos])
        if changes:
            self.owners(session, changes)

    def balance(self, session):
        """Раз в секунду: машины ушедших и брошенных — ближайшему, ничьи — подошедшему, старые ничьи — из реестра."""
        now = time.monotonic()
        changes = []
        for number, thing in list(session.things.items()):
            def nearest(skip, limit):
                best, best_d = 0, limit
                for mid, member in session.members.items():
                    place = self.where_of(member)
                    if mid != skip and place is not None:
                        d = distance(place, thing.pos)
                        if d <= best_d:
                            best, best_d = mid, d
                return best
            owner = session.members.get(thing.owner)
            if thing.owner and not owner:
                self.give(session, number, thing, nearest(0, HANDOFF_NEAR), changes, "owner left")
                thing.seen = now
            elif thing.owner and not thing.driven:
                place = self.where_of(owner)
                if place is not None and distance(place, thing.pos) > HANDOFF_FAR:
                    heir = nearest(thing.owner, HANDOFF_NEAR)
                    if heir:
                        self.give(session, number, thing, heir, changes, "left far behind")
            elif not thing.owner:
                heir = nearest(0, HANDOFF_NEAR)
                if heir:
                    self.give(session, number, thing, heir, changes, "picked up")
                elif now - thing.seen > ORPHAN_TIMEOUT:
                    self.trace(session, "owner", car=number, owner=255, before=0, epoch=thing.epoch, why="orphan timeout")
                    del session.things[number]
                    changes.append((number, 255, thing.epoch))
        if changes:
            self.owners(session, changes)

    def trace(self, session, kind, **fields):
        """Строка журнала сервера: события (вход, выход, владельцы машин) и раз в 10 с — статистика каждого игрока.
        Пишется рядом с журналами игроков, в server-ДАТА.jsonl, с временем в мс UTC — для сверки с ними."""
        if not self.report_dir:
            return
        path = os.path.join(self.report_dir, "server-" + time.strftime("%Y-%m-%d", time.gmtime()) + ".jsonl")
        try:
            if os.path.exists(path) and os.path.getsize(path) > REPORT_DAY_MAX:
                return
            entry = {"t": int(time.time() * 1000), "session": session.sid, "kind": kind}
            entry.update(fields)
            with open(path, "a", encoding="utf-8") as f:
                f.write(json.dumps(entry, ensure_ascii=False) + "\n")
        except OSError as error:
            logging.warning("trace: %s", error)

    def trace_stats(self):
        for session in self.sessions.values():
            for mid, member in session.members.items():
                st, place = member.stats, self.where_of(member)
                count = max(st.frames - 1, 1)
                mean = st.gap_sum / count
                jitter = max(st.gap_sq / count - mean * mean, 0.0) ** 0.5
                apart = {}
                for other, peer in session.members.items():
                    there = self.where_of(peer)
                    if other != mid and place is not None and there is not None:
                        apart[str(other)] = round(distance(place, there))
                self.trace(session, "stats", member=mid, nick=member.nick.decode("utf-8", "ignore"),
                           pos=[round(v) for v in place] if place else None, frames=st.frames, kb=round(st.bytes / 1024, 1),
                           gap_avg=round(mean), gap_max=round(st.gap_max), jitter=round(jitter), gaps=st.gaps, where=st.where,
                           claims=st.claims, got_full=st.full, got_far=st.far, skipped=st.skipped, apart=apart,
                           cars=sum(1 for t in session.things.values() if t.owner == mid))
                frame_at = st.frame_at
                member.stats = Stats()
                member.stats.frame_at = frame_at

    def report(self, session, mid, data):
        size = struct.unpack_from("<H", data, 10)[0]
        member = session.members[mid]
        if not self.report_dir or size > REPORT_TEXT or len(data) != 12 + size or not member.reports.take():
            return
        body = data[12:].decode("utf-8", "replace")
        body = "".join(c for c in body if c.isprintable() or c == "\n")
        path = os.path.join(self.report_dir, time.strftime("%Y-%m-%d", time.gmtime()) + ".jsonl")
        try:
            if os.path.exists(path) and os.path.getsize(path) > REPORT_DAY_MAX:
                return
            entry = {"time": int(time.time()), "t": int(time.time() * 1000), "session": session.sid, "member": mid, "nick": member.nick.decode("utf-8", "ignore"), "text": body}
            with open(path, "a", encoding="utf-8") as f:
                f.write(json.dumps(entry, ensure_ascii=False) + "\n")
        except OSError as error:
            logging.warning("report: %s", error)

    def mark_online(self, ip, uid):
        ids = self.online.get(ip)
        if ids is None:
            if self.online_total >= ONLINE_MAX:
                return
            ids = self.online[ip] = {}
        if uid not in ids:
            if len(ids) >= ONLINE_PER_IP or self.online_total >= ONLINE_MAX:
                return
            self.online_total += 1
        ids[uid] = time.monotonic()

    def cookie(self, addr, uid):
        return hmac.new(self.secret, f"{addr[0]}:{addr[1]}".encode() + uid, hashlib.sha256).digest()[:4]

    def listener(self, data, addr):
        # id[16] и cookie[4] сразу после типа; подписанный адрес с тем же номером запуска или None.
        uid, cookie = bytes(data[5:21]), bytes(data[21:25])
        if uid == bytes(16) or not hmac.compare_digest(cookie, self.cookie(addr, uid)):
            return None
        item = self.listeners.get(addr)
        return item if item and item.uid == uid else None

    def listen(self, data, addr):
        uid, cookie = bytes(data[5:21]), bytes(data[21:25])
        if uid == bytes(16):
            return
        expected = self.cookie(addr, uid)
        listening = False
        if hmac.compare_digest(cookie, expected):
            item = self.listeners.get(addr)
            if item and item.uid == uid:
                item.seen = time.monotonic()
                item.voice_on = data[25] == 1
                listening = True
            elif len(self.listeners) < LISTEN_MAX and sum(1 for a in self.listeners if a[0] == addr[0]) < LISTEN_PER_IP:
                self.numbers = self.numbers % 65535 + 1
                item = self.listeners[addr] = Listener(uid, self.numbers)
                item.voice_on = data[25] == 1
                listening = True
                self.send_history(addr, self.log.last + 1, CHAT_RECENT)  # последние сообщения новому слушателю
                for packet in self.kills.recent(KILLS_RECENT):  # и последние убийства — список не пустеет после перезапуска
                    self.send(addr, KILLED, packet)
        self.send(addr, HELLO, expected + bytes([1 if listening else 0]))

    def say(self, data, addr):
        item = self.listener(data, addr)
        if not item:
            return
        at = 25
        if len(data) <= at:
            return
        size = data[at]
        at += 1
        if len(data) < at + size + 1:
            return
        nick = data[at:at + size]
        at += size
        size = data[at]
        at += 1
        if len(data) != at + size:
            return
        message = clean(data[at:], CHAT_TEXT)
        nick = clean(nick, 24) or "Player"
        if not message:
            return
        if not item.say.take() or not self.chat_rate.take():
            return self.send(addr, DENIED, bytes([DENY_RATE]))
        line = self.log.append(nick, message)  # в журнал сервера текст не пишется, только в историю чата
        for target in self.listeners:
            self.send(target, LINE, line)

    def kill(self, data, addr):
        item = self.listener(data, addr)
        if not item:
            return
        at = 25
        names = []
        for _ in range(2):
            if len(data) <= at:
                return
            size = data[at]
            if size > 24 or len(data) < at + 1 + size:
                return
            names.append(clean(data[at + 1:at + 1 + size], 24))
            at += 1 + size
        if len(data) != at + 4 or not names[1]:
            return
        weapon = struct.unpack_from("<I", data, at)[0]
        if not item.kills.take():
            return self.send(addr, DENIED, bytes([DENY_RATE]))
        packet = self.kills.append(names[0], names[1], weapon)
        for target in self.listeners:
            self.send(target, KILLED, packet)

    def send_history(self, addr, before, count):
        for line in self.log.lines(max(1, before - count), before - 1):
            self.send(addr, LINE, line)
        self.send(addr, RANGE, struct.pack("<II", self.log.first, self.log.last))

    def history(self, data, addr):
        item = self.listener(data, addr)
        if not item or len(data) != 32:
            return
        before, count = struct.unpack_from("<IB", data, 25)
        if not item.history.take():
            return self.send(addr, DENIED, bytes([DENY_RATE]))
        self.send_history(addr, min(before, self.log.last + 1), max(1, min(count, HISTORY_PAGE)))

    def voice(self, data, addr):
        item = self.listener(data, addr)
        if not item or not item.voice_on or len(data) < 28:
            return
        size = data[27]
        if size > 24 or len(data) < 29 + size or len(data) > 28 + size + VOICE_FRAME:
            return
        if not item.voice.take():
            return
        now = time.monotonic()
        if now - item.spoke > VOICE_HOLD:
            speaking = sum(1 for other in self.listeners.values() if other is not item and now - other.spoke <= VOICE_HOLD)
            if speaking >= VOICE_SPEAKERS:
                return self.send(addr, DENIED, bytes([DENY_BUSY]))
        item.spoke = now
        nick = text(clean(data[28:28 + size], 24), 24)
        packet = struct.pack("<HH", item.number, struct.unpack_from("<H", data, 25)[0]) + field(nick) + bytes(data[28 + size:])
        for target, other in self.listeners.items():
            if other is not item and other.voice_on:
                self.send(target, VOICE_OUT, packet)

    def answer_query(self, what, addr, data):
        size = len(data)
        if what in (4, 5):
            key = bytes(data[6:22])
            if key == bytes(16):
                return
            if what == 4:
                entry = self.skins.get(key)
                if not entry:
                    return self.send(addr, SKIN, b"\x00" + struct.pack("<QB", 0, 0))
                look = entry["look"]
                return self.send(addr, SKIN, b"\x01" + struct.pack("<QB", entry["model"], len(look)) + struct.pack("<%dI" % len(look), *look))
            model, count = struct.unpack_from("<QB", data, 22)
            if not model or count > SKIN_ITEMS:
                return self.send(addr, SAVED, b"\x00")
            if not self.skin_saves.setdefault(addr[0], Bucket(0.2, 6)).take():
                return self.send(addr, SAVED, b"\x00")
            look = list(struct.unpack_from("<%dI" % count, data, 31))
            self.skins.put(key, model, look)
            return self.send(addr, SAVED, b"\x01")
        if what == 7:
            listed = sorted(((m.nick, m.rtt) for s in self.sessions.values() for m in s.members.values() if m.nick),
                            key=lambda item: item[0].lower())
            payload = b""
            count = 0
            for nick, rtt in listed:
                entry = field(nick) + struct.pack("<H", rtt)
                if count == 255 or 6 + len(payload) + len(entry) > size:
                    break
                payload += entry
                count += 1
            return self.send(addr, PINGS, bytes([count]) + payload)
        if what == 3:
            uid = bytes(data[6:22])
            if uid != bytes(16):
                self.mark_online(addr[0], uid)
            return self.send(addr, ONLINE, struct.pack("<I", min(self.online_total, 0xFFFFFFFF)))
        if what == 0:
            payload = struct.pack("<BBHH", 3, self.max_members, min(len(self.sessions), 65535), min(self.players(), 65535))
            payload += field(self.name) + field(self.mode) + field(self.language) + struct.pack("<H", self.max_players)
            return self.send(addr, INFO, payload)
        if what == 1:
            rules = [("game", GAME), ("version", VERSION), ("password", int(bool(self.password))), ("bots", self.bots()), ("session_size", self.max_members),
                     ("sessions", len(self.sessions)), ("players", self.players()), ("max_players", self.max_players or "∞"), ("online", self.online_total),
                     ("uptime", int(time.monotonic() - self.started)), ("mode", self.mode.decode()),
                     ("language", self.language.decode()), ("weburl", self.url.decode())]
            payload = b""
            count = 0
            for key, value in rules:
                entry = field(text(key, 24)) + field(text(value, 64))
                if 5 + 1 + len(payload) + len(entry) > size:
                    break
                payload += entry
                count += 1
            return self.send(addr, RULES, bytes([count]) + payload)
        now = time.monotonic()
        listed = [(m.nick, int(now - m.joined)) for s in self.sessions.values() for m in s.members.values() if m.nick]
        listed.sort(key=lambda item: item[0].lower())
        payload = b""
        count = 0
        for nick, seconds in listed:
            entry = field(nick) + struct.pack("<I", seconds)
            if count == 255 or 5 + 3 + len(payload) + len(entry) > size:
                break
            payload += entry
            count += 1
        self.send(addr, PLAYERS, struct.pack("<HB", min(self.players(), 65535), count) + payload)

    def datagram_received(self, data, addr):
        ip = addr[0]
        if not self.traffic.setdefault(ip, Bucket(300, 600)).take():
            return
        if len(data) < 6 or len(data) > MAX_PACKET or data[:4] != MAGIC:
            return
        kind = data[4]
        if kind == ANNOUNCE:
            if self.master and len(data) == 16:
                self.announced(data, addr)
            return
        if kind == LISTED:
            if addr == self.announce_to and len(data) == 16:
                if data[9] == 0:
                    self.announce_cookie = bytes(data[5:9])
                    self.announce()
                else:
                    public = (socket.inet_ntoa(bytes(data[10:14])), struct.unpack("<H", data[14:16])[0])
                    if public != self.public_address:
                        self.public_address = public
                        logging.info("listed as %s:%d", *public)
            return
        if kind == LISTEN:
            if len(data) == 32:
                self.listen(data, addr)
            return
        if kind == SAY:
            return self.say(data, addr)
        if kind == VOICE:
            return self.voice(data, addr)
        if kind == HISTORY:
            return self.history(data, addr)
        if kind == KILL:
            return self.kill(data, addr)
        if kind == QUERY:
            what = data[5]
            if QUERY_SIZES.get(what) == len(data):
                if what != 6:
                    self.answer_query(what, addr, data)
                elif self.master:
                    self.server_list(addr)
            return
        if len(data) < 9:
            return
        sid = struct.unpack_from("<I", data, 5)[0]
        session = self.sessions.get(sid)
        if kind in (CREATE, JOIN):
            if len(data) != 41:
                return
            if not self.auth.setdefault(ip, Bucket(0.2, 8)).take():
                return self.send(addr, ERROR, bytes([E_RATE]))
            verifier = data[9:41]
            if self.wrong_password(sid, verifier):
                return self.send(addr, ERROR, bytes([E_WRONG]))
            if kind == CREATE:
                if session and not hmac.compare_digest(session.verifier, verifier):
                    return self.send(addr, ERROR, bytes([E_TAKEN]))
                if not session:
                    if self.max_players and self.players() >= self.max_players:
                        return self.send(addr, ERROR, bytes([E_SERVER_FULL]))  # пустую сессию не создаём
                    if not 100000 <= sid <= 999999 or len(self.sessions) >= self.max_sessions:
                        return self.send(addr, ERROR, bytes([E_TAKEN]))
                    session = self.sessions[sid] = Session(sid, verifier)
                    logging.info("session %06d created", sid)
                return self.admit(session, addr)
            if not session or not hmac.compare_digest(session.verifier, verifier):
                return self.send(addr, ERROR, bytes([E_WRONG]))
            return self.admit(session, addr)
        if len(data) < 10 or not session:
            return self.send(addr, ERROR, bytes([E_GONE])) if kind == PING else None
        mid = data[9]
        member = session.members.get(mid)
        if not member or member.addr != addr:
            return self.send(addr, ERROR, bytes([E_GONE])) if kind == PING else None
        member.seen = time.monotonic()
        if kind == DATA:
            member.stats.bytes += len(data)
            for other, peer in session.members.items():
                if other != mid:
                    self.transport.sendto(data, peer.addr)
        elif kind == NEAR:
            member.stats.frame(len(data))
            self.near(session, mid, data)
        elif kind == WHERE and len(data) == 22:
            x, y, z = struct.unpack_from("<iii", data, 10)
            if max(abs(x), abs(y)) <= 100000 and abs(z) <= 10000:
                member.pos, member.pos_at = (float(x), float(y), float(z)), time.monotonic()
                member.stats.where += 1
        elif kind == CLAIM and len(data) == 29:
            member.stats.claims += 1
            self.claim(session, mid, data)
        elif kind == REPORT and len(data) >= 12:
            self.report(session, mid, data)
        elif kind == PING and len(data) == 14:
            self.send(addr, PONG, data[10:14])
        elif kind == RTT and len(data) == 12:
            member.rtt = min(struct.unpack_from("<H", data, 10)[0], 9999)
        elif kind == PRESENCE and len(data) >= 11 and len(data) == 11 + data[10] and data[10] <= 24:
            nick = data[11:].decode("utf-8", "ignore")
            nick = "".join(c for c in nick if c.isprintable()).strip()
            if not own_nick(nick):
                return self.refuse(session, mid, E_NICK, "no nickname of its own")
            if not self.claim_nick(session, mid, nick):
                return self.refuse(session, mid, E_NICK_TAKEN, "nickname taken")
            member.nick = text(nick, 24)
        elif kind == IDENT and len(data) == 26:
            machine = data[10:26].hex()
            if machine != member.machine:  # приходит постоянно, в журнал - один раз
                member.machine = machine
                logging.info("session %06d: member %d is %r, ip %s, machine %s", session.sid, mid,
                             member.nick.decode("utf-8", "ignore"), addr[0], machine)
                self.trace(session, "ident", member=mid, nick=member.nick.decode("utf-8", "ignore"), machine=machine)
        elif kind == LEAVE:
            self.drop(session, mid, "left")

    async def sweep(self):
        tick = 0
        while True:
            await asyncio.sleep(1)
            for session in list(self.sessions.values()):
                if session.things:
                    self.balance(session)
            tick += 1
            self.skins.flush()
            if tick % 10 == 0:
                self.trace_stats()
            if tick % 600 == 0:
                self.skin_saves.clear()
            if tick % ANNOUNCE_EVERY == 1:
                self.announce()
                for addr, seen in list(self.directory.items()):
                    if time.monotonic() - seen > ANNOUNCE_TIMEOUT:
                        del self.directory[addr]
                        logging.info("directory: %s:%d removed", addr[0], addr[1])
            if tick % 2:
                continue
            now = time.monotonic()
            for session in list(self.sessions.values()):
                for mid, member in list(session.members.items()):
                    if now - member.seen > MEMBER_TIMEOUT:
                        self.drop(session, mid, "timeout")
                    elif not member.nick and now - member.joined > NICK_TIMEOUT:
                        self.refuse(session, mid, E_NICK, "no nickname")
            for addr, item in list(self.listeners.items()):
                if now - item.seen > LISTEN_TIMEOUT:
                    del self.listeners[addr]
            for ip, ids in list(self.online.items()):
                for uid, seen in list(ids.items()):
                    if now - seen > ONLINE_TIMEOUT:
                        del ids[uid]
                        self.online_total -= 1
                if not ids:
                    del self.online[ip]
            for table in (self.traffic, self.auth):
                for ip, bucket in list(table.items()):
                    if now - bucket.at > 120:
                        del table[ip]


async def main():
    parser = argparse.ArgumentParser(description="LeoniX co-op relay server")
    parser.add_argument("--bind", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=27015)
    parser.add_argument("--max-members", type=int, default=5, help="players per session, up to 50")
    parser.add_argument("--max-sessions", type=int, default=500)
    parser.add_argument("--max-players", type=int, default=0, help="players on the whole server, 0 = no limit")
    parser.add_argument("--name", default="LeoniX server", help="name shown in the launcher's server list")
    parser.add_argument("--mode", default="Co-op", help="mode column in the launcher")
    parser.add_argument("--language", default="", help="language column in the launcher")
    parser.add_argument("--url", default="", help="website shown in the launcher's rules")
    parser.add_argument("--chat-file", default="", help="keep the whole chat history in this JSON Lines file")
    parser.add_argument("--report-dir", default="", help="save players' sync logs here, one JSON Lines file per day")
    parser.add_argument("--skin-file", default="", help="remember players' character models here (default: skins.json in the report dir)")
    parser.add_argument("--tune", action="store_true", help=argparse.SUPPRESS)  # старые команды запуска: ничего не делает
    parser.add_argument("--password", default=os.environ.get("LEONIX_SERVER_PASSWORD", ""),
                        help="players need this password to join (or set LEONIX_SERVER_PASSWORD)")
    parser.add_argument("--master", action="store_true", help="also keep the public server list that other servers announce to")
    parser.add_argument("--announce", default="", help="list this server in the directory at host[:port]")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s")
    loop = asyncio.get_running_loop()
    _, relay = await loop.create_datagram_endpoint(lambda: Relay(args), local_addr=(args.bind, args.port))
    logging.info("LeoniX co-op relay%s on udp %s:%d", " and server list" if args.master else "", args.bind, args.port)
    if args.announce:
        host, _, port = args.announce.partition(":")
        found = await loop.getaddrinfo(host, int(port or 27015), family=socket.AF_INET, type=socket.SOCK_DGRAM)
        relay.announce_to = found[0][4]
        logging.info("listing this server in %s:%d", *relay.announce_to)
    await relay.sweep()


if __name__ == "__main__":
    # Windows: стандартный цикл перестаёт читать UDP после первого «порт недоступен» (мастер-сервер выключен
    # или игрок закрыл игру). Цикл на select это переживает.
    if os.name == "nt":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
