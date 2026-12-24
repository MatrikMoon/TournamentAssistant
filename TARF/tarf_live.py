#!/usr/bin/env python3
"""Replay-stream TARF recordings the way a TournamentAssistant server streams a live play.

Each recording is served at ws://HOST:PORT/live/u/{player id}, as binary ReplayStreamPacket messages
(TournamentAssistantProtos/replay_stream.proto). All recordings start at the same moment, like a match
started with "wait for all players". Chunks go out at the pace of the song, the same size the plugin
sends them, and a viewer that joins mid-song gets the start packet first, as the server does.

    python3 TARF/tarf_live.py red.tarf blue.tarf
    python3 TARF/tarf_live.py play.tarf --player-id 123456789 --loop --jitter 120

Only the Python standard library is needed.
"""

import argparse
import asyncio
import base64
import hashlib
import json
import random
import struct
import time
import uuid
import zlib
from dataclasses import dataclass, field
from pathlib import Path


# Protobuf reading

VARINT, FIXED64, LENGTH, FIXED32 = 0, 1, 2, 5


def read_varint(data, at):
    value = 0
    shift = 0

    while True:
        byte = data[at]
        at += 1
        value |= (byte & 0x7F) << shift
        if byte < 0x80:
            return value, at
        shift += 7


def zigzag(value):
    return (value >> 1) ^ -(value & 1)


def fields(data):
    """Yields (field number, wire type, value) for each field of a message."""
    at = 0

    while at < len(data):
        tag, at = read_varint(data, at)
        number, wire = tag >> 3, tag & 7

        if wire == VARINT:
            value, at = read_varint(data, at)
        elif wire == FIXED64:
            value, at = data[at:at + 8], at + 8
        elif wire == LENGTH:
            length, at = read_varint(data, at)
            value, at = data[at:at + length], at + length
        elif wire == FIXED32:
            value, at = data[at:at + 4], at + 4
        else:
            raise ValueError(f"unsupported wire type {wire}")

        yield number, wire, value


def as_float(raw):
    return struct.unpack("<f", raw)[0]


def as_signed(value):
    return value - (1 << 64) if value >= 1 << 63 else value


def message(data, schema):
    """Decodes a message into a dict, by a schema of {number: (name, kind)}. Unknown fields are skipped."""
    out = {}

    for number, _, value in fields(data):
        if number not in schema:
            continue

        name, kind = schema[number]
        repeated = kind.startswith("*")
        kind = kind.lstrip("*")

        if kind == "float":
            value = as_float(value)
        elif kind == "int":
            value = as_signed(value)
        elif kind == "sint":
            value = zigzag(value)
        elif kind == "bool":
            value = value != 0
        elif kind == "str":
            value = value.decode("utf-8", "replace")
        elif kind == "entry":
            entry = message(value, {1: ("key", "str"), 2: ("value", "str")})
            out.setdefault(name, {})[entry.get("key", "")] = entry.get("value", "")
            continue
        elif isinstance(SCHEMAS.get(kind), dict):
            value = message(value, SCHEMAS[kind])

        if repeated:
            out.setdefault(name, []).append(value)
        else:
            out[name] = value

    return out


# The parts of TARF/tarf.proto this tool reads

SCHEMAS = {
    "Header": {
        3: ("player", "Player"),
        4: ("map", "Map"),
        5: ("settings", "PlaySettings"),
        6: ("colors", "ColorScheme"),
        7: ("hsv", "HsvProfile"),
        10: ("motion_encoding", "MotionEncoding"),
        14: ("custom_fields", "entry"),
    },
    "Player": {1: ("id", "str"), 2: ("name", "str"), 3: ("platform", "str"), 4: ("game_version", "str")},
    "Map": {
        1: ("hash", "str"),
        2: ("level_id", "str"),
        3: ("characteristic", "str"),
        4: ("difficulty", "int"),
        9: ("environment", "str"),
    },
    "PlaySettings": {
        1: ("modifiers", "*str"),
        2: ("left_handed", "bool"),
        3: ("player_height", "float"),
        4: ("jump_distance", "float"),
        5: ("note_spawn_offset", "float"),
        6: ("song_speed", "float"),
        10: ("environment_effects_filter_default_preset", "int"),
        11: ("environment_effects_filter_expert_plus_preset", "int"),
        12: ("environment_effects_filter_preset", "int"),
        13: ("no_texts_and_huds", "bool"),
        14: ("saber_trail_intensity", "float"),
        15: ("hide_note_spawn_effect", "bool"),
        16: ("arcs_haptic_feedback", "bool"),
        17: ("arc_visibility", "int"),
    },
    "ColorScheme": {
        1: ("saber_a", "Color"),
        2: ("saber_b", "Color"),
        3: ("obstacle", "Color"),
        4: ("environment_0", "Color"),
        5: ("environment_1", "Color"),
        6: ("environment_white", "Color"),
        7: ("environment_0_boost", "Color"),
        8: ("environment_1_boost", "Color"),
        9: ("environment_white_boost", "Color"),
        10: ("supports_environment_boost", "bool"),
    },
    "Color": {1: ("r", "float"), 2: ("g", "float"), 3: ("b", "float"), 4: ("a", "float")},
    "Vector3": {1: ("x", "float"), 2: ("y", "float"), 3: ("z", "float")},
    "Quaternion": {1: ("x", "float"), 2: ("y", "float"), 3: ("z", "float"), 4: ("w", "float")},
    "HsvProfile": {1: ("json", "str")},
    "MotionEncoding": {1: ("position_step_nm", "int"), 2: ("rotation_step_nano", "int")},
    "MotionBlock": {2: ("frame_count", "int"), 3: ("frames", "bytes")},
    "EventBatch": {1: ("events", "*Event")},
    "Event": {
        1: ("time_us", "sint"),
        2: ("note", "NoteEvent"),
        4: ("height", "HeightEvent"),
        5: ("pause", "PauseEvent"),
        6: ("score", "ScoreEvent"),
        7: ("combo", "ComboEvent"),
        8: ("multiplier", "MultiplierEvent"),
        9: ("energy", "EnergyEvent"),
    },
    "NoteEvent": {
        1: ("note", "NoteIdentity"),
        2: ("kind", "int"),
        3: ("cut", "NoteCut"),
        4: ("unity_timescale", "float"),
        5: ("time_sync_timescale", "float"),
        6: ("world_rotation", "Quaternion"),
        7: ("inverse_world_rotation", "Quaternion"),
        8: ("note_rotation", "Quaternion"),
        9: ("note_position", "Vector3"),
    },
    "NoteIdentity": {
        1: ("time", "float"),
        2: ("line_index", "int"),
        3: ("line_layer", "int"),
        4: ("color_type", "int"),
        5: ("cut_direction", "int"),
        6: ("scoring_type", "int"),
        7: ("gameplay_type", "int"),
        8: ("cut_direction_angle_offset", "float"),
    },
    "NoteCut": {
        2: ("direction_ok", "bool"),
        5: ("saber_speed", "float"),
        6: ("saber_direction", "Vector3"),
        7: ("saber_type", "int"),
        8: ("time_deviation", "float"),
        9: ("cut_direction_deviation", "float"),
        10: ("cut_point", "Vector3"),
        11: ("cut_normal", "Vector3"),
        12: ("cut_distance_to_center", "float"),
        13: ("cut_angle", "float"),
        14: ("before_cut_rating", "float"),
        15: ("after_cut_rating", "float"),
    },
    "HeightEvent": {1: ("height", "float")},
    "PauseEvent": {1: ("duration_ms", "int")},
    "ScoreEvent": {1: ("score", "int"), 2: ("immediate_max_possible_score", "int")},
    "ComboEvent": {1: ("combo", "int")},
    "MultiplierEvent": {1: ("multiplier", "int"), 2: ("next_multiplier_progress", "float")},
    "EnergyEvent": {1: ("energy", "float")},
    "Footer": {1: ("completion", "int"), 2: ("end_time_us", "sint"), 3: ("final_score", "int")},
}


# Protobuf writing

class Writer:
    """Builds a message field by field. Zero values are left out, as proto3 does."""

    def __init__(self):
        self.out = bytearray()

    def _varint(self, value):
        value &= (1 << 64) - 1
        while value >= 0x80:
            self.out.append((value & 0x7F) | 0x80)
            value >>= 7
        self.out.append(value)

    def _tag(self, number, wire):
        self._varint(number << 3 | wire)

    def int(self, number, value):
        if value:
            self._tag(number, VARINT)
            self._varint(int(value))
        return self

    def bool(self, number, value):
        return self.int(number, 1 if value else 0)

    def float(self, number, value):
        if value:
            self._tag(number, FIXED32)
            self.out += struct.pack("<f", value)
        return self

    def bytes(self, number, value):
        if value:
            self._tag(number, LENGTH)
            self._varint(len(value))
            self.out += value
        return self

    def str(self, number, value):
        return self.bytes(number, (value or "").encode())

    def message(self, number, writer):
        if writer is not None:
            self._tag(number, LENGTH)
            self._varint(len(writer.out))
            self.out += writer.out
        return self

    def done(self):
        return bytes(self.out)


def vector(value):
    if not value:
        return None
    return Writer().float(1, value.get("x", 0)).float(2, value.get("y", 0)).float(3, value.get("z", 0))


def quaternion(value):
    if not value:
        return None
    writer = Writer()
    for number, key in enumerate("xyzw", 1):
        writer.float(number, value.get(key, 0))
    return writer


def color(value):
    if not value:
        return None
    writer = Writer()
    for number, key in enumerate("rgba", 1):
        writer.float(number, value.get(key, 0))
    return writer


# TARF reading

HEADER, MOTION, EVENTS, FOOTER = 1, 2, 3, 4
FRAME_VALUES = 23


@dataclass
class Frame:
    time: float
    fps: int
    poses: list


@dataclass
class Recording:
    path: Path
    header: dict
    frames: list = field(default_factory=list)
    events: list = field(default_factory=list)
    footer: dict = field(default_factory=dict)

    @property
    def player_id(self):
        return self.header.get("player", {}).get("id", "")

    @property
    def player_name(self):
        return self.header.get("player", {}).get("name", "")


def read_records(data):
    if data[:4] != b"TARF":
        raise ValueError("not a TARF file")

    major = struct.unpack_from("<H", data, 4)[0]
    if major != 1:
        raise ValueError(f"unsupported TARF version {major}")

    at = 8
    while at + 16 <= len(data):
        kind, codec, _, stored, decoded, crc = struct.unpack_from("<BBHIII", data, at)
        payload = data[at + 16:at + 16 + stored]
        if len(payload) < stored:
            break

        if codec == 1:
            payload = zlib.decompress(payload, -15)
        if len(payload) != decoded or zlib.crc32(payload) != crc:
            raise ValueError(f"record at {at} failed its checksum")

        yield kind, payload
        at += 16 + stored


def unpack_motion(block, encoding):
    data = block.get("frames", b"")
    count = block.get("frame_count", 0)
    position_step = encoding.get("position_step_nm", 10000) / 1e9
    rotation_step = encoding.get("rotation_step_nano", 1000) / 1e9

    previous = [0] * FRAME_VALUES
    before_previous = [0] * FRAME_VALUES
    frames = []
    at = 0

    for index in range(count):
        current = []
        for value in range(FRAME_VALUES):
            if index == 0:
                predicted = 0
            elif index == 1:
                predicted = previous[value]
            else:
                predicted = 2 * previous[value] - before_previous[value]

            delta, at = read_varint(data, at)
            current.append(predicted + zigzag(delta))

        poses = []
        for start in (2, 9, 16):
            position = [v * position_step for v in current[start:start + 3]]
            rotation = [v * rotation_step for v in current[start + 3:start + 7]]
            poses.append((position, rotation))

        frames.append(Frame(time=current[0] / 1e6, fps=current[1], poses=poses))
        before_previous, previous = previous, current

    return frames


def read_tarf(path):
    header = None
    recording = None

    for kind, payload in read_records(Path(path).read_bytes()):
        if kind == HEADER:
            header = message(payload, SCHEMAS["Header"])
            recording = Recording(path=Path(path), header=header)
        elif recording is None:
            raise ValueError("the TARF file does not start with a header")
        elif kind == MOTION:
            block = message(payload, SCHEMAS["MotionBlock"])
            recording.frames += unpack_motion(block, header.get("motion_encoding", {}))
        elif kind == EVENTS:
            recording.events += message(payload, SCHEMAS["EventBatch"]).get("events", [])
        elif kind == FOOTER:
            recording.footer = message(payload, SCHEMAS["Footer"])

    if recording is None:
        raise ValueError("the TARF file has no header")

    recording.events.sort(key=lambda event: event.get("time_us", 0))
    return recording


# ReplayStreamPacket building (TournamentAssistant/Behaviors/ReplayStreamer.cs)

MAX_EVENTS_PER_CHUNK = 64
MAX_CHUNK_SECONDS = 0.25
DIFFICULTY_NAMES = ["", "Easy", "Normal", "Hard", "Expert", "ExpertPlus"]
COMPLETIONS = {1: 1, 2: 2, 3: 3}
GOOD_CUT, BAD_CUT = 1, 2


def unix_ms():
    return int(time.time() * 1000)


def play_settings(header):
    """The ta.play-settings extension: little endian values in ReplayPlaySettings.cs's order."""
    settings = header.get("settings", {})
    colors = header.get("colors", {})
    out = bytearray()

    def single(value):
        out.extend(struct.pack("<f", value or 0))

    def integer(value):
        out.extend(struct.pack("<i", value or 0))

    def flag(value):
        out.append(1 if value else 0)

    single(1)
    single(settings.get("jump_distance", 0))

    for name in ("saber_a", "saber_b", "obstacle", "environment_0", "environment_1", "environment_white",
                 "environment_0_boost", "environment_1_boost", "environment_white_boost"):
        value = colors.get(name)
        flag(value is not None)
        if value is not None:
            for channel in "rgba":
                single(value.get(channel, 0))

    flag(colors.get("supports_environment_boost", True))
    environment = header.get("map", {}).get("environment", "").encode()
    integer(len(environment))
    out.extend(environment)
    integer(settings.get("environment_effects_filter_default_preset", 0))
    integer(settings.get("environment_effects_filter_expert_plus_preset", 0))
    integer(settings.get("environment_effects_filter_preset", 0))
    flag(settings.get("no_texts_and_huds"))
    single(settings.get("saber_trail_intensity", 0))
    flag(settings.get("hide_note_spawn_effect"))
    flag(settings.get("arcs_haptic_feedback"))
    integer(settings.get("arc_visibility", 0))
    return bytes(out)


def saber_reference(header, override):
    """The ta:saber extension's JSON (SaberReference.ToJson), from the header's sabers fields or an override URL."""
    if override:
        guid = str(uuid.UUID(bytes=hashlib.sha256(override.encode()).digest()[:16]))
        return {"guid": guid, "url": override}

    custom = header.get("custom_fields", {})
    if not custom.get("sabers"):
        return None

    reference = {"guid": custom["sabers"]}
    if custom.get("sabers_url"):
        reference["url"] = custom["sabers_url"]
    if custom.get("sabers_endpoint"):
        reference["endpoint"] = custom["sabers_endpoint"]
    return reference


def extension(identifier, payload):
    return Writer().str(1, identifier).int(2, 1).bytes(3, payload)


def start_packet(recording, stream_id, player_id, saber_override, share_saber):
    header = recording.header
    player = header.get("player", {})
    beatmap = header.get("map", {})
    settings = header.get("settings", {})
    colors = header.get("colors", {})

    difficulty = beatmap.get("difficulty", 0)
    stream_difficulty = (difficulty - 1) * 2 + 1 if difficulty > 0 else 0
    level_id = beatmap.get("level_id") or f"custom_level_{beatmap.get('hash', '')}"
    characteristic = beatmap.get("characteristic") or "Standard"
    modifiers = settings.get("modifiers", [])
    quest = any(word in player.get("platform", "").lower() for word in ("quest", "oculus", "android"))

    identity = (
        Writer()
        .str(1, player_id)
        .int(2, 3 if quest else 1)
        .str(3, player.get("game_version"))
        .str(4, "tarf-live")
    )

    beatmap_identity = (
        Writer()
        .str(1, beatmap.get("hash", "").upper())
        .str(2, level_id)
        .int(3, stream_difficulty)
        .str(4, DIFFICULTY_NAMES[difficulty] if 0 < difficulty < len(DIFFICULTY_NAMES) else "")
        .str(5, characteristic)
    )
    for modifier in modifiers:
        beatmap_identity.str(7, modifier)

    metadata = (
        Writer()
        .str(1, "ta-live-1")
        .str(2, level_id)
        .int(3, stream_difficulty)
        .str(4, characteristic)
        .str(5, beatmap.get("environment"))
    )
    for modifier in modifiers:
        metadata.str(6, modifier)
    (
        metadata
        .float(7, settings.get("note_spawn_offset", 0))
        .bool(8, settings.get("left_handed"))
        .float(9, settings.get("player_height", 0) or 1.7)
        .str(13, player.get("game_version"))
        .str(14, "tarf-live")
        .str(15, "Quest" if quest else "PC")
        .float(16, settings.get("song_speed", 0) or 1)
        .float(17, settings.get("jump_distance", 0))
        .message(18, color(colors.get("saber_a")))
        .message(19, color(colors.get("saber_b")))
    )

    start = (
        Writer()
        .int(1, 1)
        .message(2, identity)
        .message(3, beatmap_identity)
        .int(9, unix_ms())
        .int(10, unix_ms())
        .str(11, uuid.uuid4().hex)
        .message(13, metadata)
        .message(14, extension("ta.play-settings", play_settings(header)))
    )

    hsv = header.get("hsv", {}).get("json")
    if hsv:
        start.message(14, extension("ta.hsv-profile", hsv.encode()))

    saber = saber_reference(header, saber_override) if share_saber else None
    if saber:
        start.message(14, extension("ta:saber", json.dumps(saber).encode()))

    return Writer().str(1, stream_id).str(3, player_id).message(10, start).done()


def pose(position, rotation):
    x, y, z = position
    rx, ry, rz, rw = rotation
    return Writer().message(1, vector({"x": x, "y": y, "z": z})).message(2, quaternion({"x": rx, "y": ry, "z": rz, "w": rw}))


def note_event(event, time_seconds):
    note = event.get("note", {})
    identity = note.get("note", {})
    cut = note.get("cut", {})

    note_id = (
        Writer()
        .float(1, identity.get("time", 0))
        .int(2, identity.get("line_layer", 0))
        .int(3, identity.get("line_index", 0))
        .int(4, identity.get("color_type", 0))
        .int(5, identity.get("cut_direction", 0))
        .int(6, identity.get("gameplay_type", 0))
        .int(7, identity.get("scoring_type", 0))
        .float(8, identity.get("cut_direction_angle_offset", 0))
    )

    return (
        Writer()
        .message(1, note_id)
        .int(2, note.get("kind", 0))
        .message(3, vector(cut.get("cut_point")))
        .message(4, vector(cut.get("cut_normal")))
        .message(5, vector(cut.get("saber_direction")))
        .int(6, cut.get("saber_type", 0))
        .bool(7, cut.get("direction_ok"))
        .float(8, cut.get("saber_speed", 0))
        .float(9, cut.get("cut_angle", 0))
        .float(10, cut.get("cut_distance_to_center", 0))
        .float(11, cut.get("cut_direction_deviation", 0))
        .float(12, cut.get("before_cut_rating", 0))
        .float(13, cut.get("after_cut_rating", 0))
        .float(14, time_seconds)
        .float(15, note.get("unity_timescale", 0) or 1)
        .float(16, note.get("time_sync_timescale", 0) or 1)
        .float(17, cut.get("time_deviation", 0))
        .message(18, quaternion(note.get("world_rotation")))
        .message(19, quaternion(note.get("inverse_world_rotation")))
        .message(20, quaternion(note.get("note_rotation")))
        .message(21, vector(note.get("note_position")))
    )


@dataclass
class Item:
    """One thing the plugin would add to a chunk: a pose frame or an event, at the song time it is sent."""
    sent_at: float
    group: int
    writer: Writer
    time: float
    starts_chunk: bool = False


# StreamReplayEventBatch field numbers
POSES, HEIGHTS, NOTES, SCORES, COMBOS, MULTIPLIERS, ENERGIES, PAUSES = 1, 2, 3, 4, 5, 6, 7, 10
COUNT_FIELDS = {POSES: 1, HEIGHTS: 2, NOTES: 3, SCORES: 4, COMBOS: 5, MULTIPLIERS: 6, ENERGIES: 7, PAUSES: 8}


def stream_items(recording, note_delay):
    """Everything the stream sends, in sending order, and the pauses as (song time, seconds)."""
    items = []
    pauses = []

    for frame in recording.frames:
        writer = Writer().message(1, pose(*frame.poses[0])).message(2, pose(*frame.poses[1]))
        writer.message(3, pose(*frame.poses[2])).int(4, frame.fps).float(5, frame.time)
        items.append(Item(frame.time, POSES, writer, frame.time))

    for event in recording.events:
        at = event.get("time_us", 0) / 1e6

        if "note" in event:
            # A cut is sent once its swing has been scored, a little after the cut itself
            kind = event["note"].get("kind", 0)
            sent_at = at + note_delay if kind in (GOOD_CUT, BAD_CUT) else at
            items.append(Item(sent_at, NOTES, note_event(event, at), at))
        elif "height" in event:
            writer = Writer().float(1, event["height"].get("height", 0)).float(2, at)
            items.append(Item(at, HEIGHTS, writer, at))
        elif "score" in event:
            score = event["score"]
            writer = Writer().int(1, score.get("score", 0)).float(2, at).int(3, score.get("immediate_max_possible_score", 0))
            items.append(Item(at, SCORES, writer, at))
        elif "combo" in event:
            writer = Writer().int(1, event["combo"].get("combo", 0)).float(2, at)
            items.append(Item(at, COMBOS, writer, at))
        elif "multiplier" in event:
            multiplier = event["multiplier"]
            writer = Writer().int(1, multiplier.get("multiplier", 0)).float(2, multiplier.get("next_multiplier_progress", 0)).float(3, at)
            items.append(Item(at, MULTIPLIERS, writer, at))
        elif "energy" in event:
            writer = Writer().float(1, event["energy"].get("energy", 0)).float(2, at)
            items.append(Item(at, ENERGIES, writer, at))
        elif "pause" in event:
            # TARF writes a pause when the player resumes; the song stood still at this time for its duration
            seconds = event["pause"].get("duration_ms", 0) / 1000
            pauses.append((at, seconds))
            items.append(Item(at, PAUSES, Writer().bool(1, True).float(2, at), at))
            items.append(Item(at + 1e-6, PAUSES, Writer().bool(1, False).float(2, at), at, starts_chunk=True))

    items.sort(key=lambda item: item.sent_at)
    return items, pauses


@dataclass
class Chunk:
    sent_at: float
    items: list


def group_chunks(items):
    chunks = []
    current = []

    for item in items:
        full = len(current) >= MAX_EVENTS_PER_CHUNK or item.sent_at - current[0].sent_at >= MAX_CHUNK_SECONDS if current else False
        if current and (full or item.starts_chunk):
            chunks.append(Chunk(current[-1].sent_at, current))
            current = []
        current.append(item)

    if current:
        chunks.append(Chunk(current[-1].sent_at, current))
    return chunks


class Counts:
    def __init__(self):
        self.values = {group: 0 for group in COUNT_FIELDS}

    def add(self, group):
        self.values[group] += 1

    def writer(self):
        writer = Writer()
        for group, number in COUNT_FIELDS.items():
            writer.int(number, self.values[group])
        return writer


def cursor(sequence, song_time):
    return Writer().int(1, sequence).int(2, round(song_time * 1000)).int(4, unix_ms())


def chunk_packet(stream_id, player_id, sequence, chunk, counts):
    batch = Writer()
    for item in chunk.items:
        batch.message(item.group, item.writer)
        counts.add(item.group)

    times = [item.time for item in chunk.items]
    batch.float(8, min(times)).float(9, max(times))

    body = Writer().message(1, cursor(sequence, max(times))).message(2, batch).message(3, counts.writer())
    return Writer().str(1, stream_id).str(3, player_id).message(11, body).done()


def end_packet(recording, stream_id, player_id, sequence, chunk_count, counts):
    footer = recording.footer
    end_time = footer.get("end_time_us", 0) / 1e6 or (recording.frames[-1].time if recording.frames else 0)
    score = max(0, footer.get("final_score", 0))

    summary = Writer().int(1, score).int(2, score)
    body = (
        Writer()
        .message(1, cursor(sequence, end_time))
        .int(2, COMPLETIONS.get(footer.get("completion", 0), 4))
        .message(3, summary)
        .int(5, chunk_count)
        .message(6, counts.writer())
    )
    return Writer().str(1, stream_id).str(3, player_id).message(13, body).done()


# A minimal WebSocket server (RFC 6455): binary frames out, close and ping handled

WEBSOCKET_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class Viewer:
    def __init__(self, writer):
        self.writer = writer
        self.open = True

    async def send(self, payload):
        if not self.open:
            return

        length = len(payload)
        if length < 126:
            head = struct.pack("!BB", 0x82, length)
        elif length < 1 << 16:
            head = struct.pack("!BBH", 0x82, 126, length)
        else:
            head = struct.pack("!BBQ", 0x82, 127, length)

        try:
            self.writer.write(head + payload)
            await self.writer.drain()
        except (ConnectionError, RuntimeError):
            self.open = False


async def read_frames(reader, writer):
    """Reads a viewer's frames until it closes; viewers send nothing else to a TA live socket."""
    while True:
        head = await reader.readexactly(2)
        opcode = head[0] & 0x0F
        length = head[1] & 0x7F

        if length == 126:
            length = struct.unpack("!H", await reader.readexactly(2))[0]
        elif length == 127:
            length = struct.unpack("!Q", await reader.readexactly(8))[0]

        mask = await reader.readexactly(4) if head[1] & 0x80 else b"\0\0\0\0"
        payload = bytes(b ^ mask[i % 4] for i, b in enumerate(await reader.readexactly(length)))

        if opcode == 0x8:
            writer.write(b"\x88\x00")
            return
        if opcode == 0x9:
            writer.write(struct.pack("!BB", 0x8A, len(payload)) + payload)


# Streaming

@dataclass
class Prepared:
    stream_id: str
    chunks: list
    pauses: list


@dataclass
class Player:
    recording: Recording
    player_id: str
    viewers: set = field(default_factory=set)
    start: bytes = None


class LiveServer:
    def __init__(self, recordings, options):
        self.options = options
        self.players = {}

        for recording in recordings:
            player_id = options.player_id or recording.player_id or recording.path.stem
            if player_id in self.players:
                raise SystemExit(f"two recordings are for player {player_id}; give one with --player-id")
            self.players[player_id] = Player(recording, player_id)

    async def connection(self, reader, writer):
        try:
            request = (await reader.readuntil(b"\r\n\r\n")).decode("latin-1")
        except (asyncio.IncompleteReadError, asyncio.LimitOverrunError):
            writer.close()
            return

        lines = request.split("\r\n")
        path = lines[0].split(" ")[1] if len(lines[0].split(" ")) > 1 else "/"
        headers = {k.strip().lower(): v.strip() for k, _, v in (line.partition(":") for line in lines[1:] if line)}
        key = headers.get("sec-websocket-key")

        if not key or not path.startswith("/live/u/"):
            body = json.dumps({id: p.recording.path.name for id, p in self.players.items()}).encode()
            writer.write(b"HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\n")
            writer.write(f"Content-Length: {len(body)}\r\n\r\n".encode() + body)
            await writer.drain()
            writer.close()
            return

        accept = base64.b64encode(hashlib.sha1((key + WEBSOCKET_GUID).encode()).digest()).decode()
        writer.write(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            f"Sec-WebSocket-Accept: {accept}\r\n\r\n".encode()
        )
        await writer.drain()

        player_id = path[len("/live/u/"):].split("?")[0]
        player = self.players.get(player_id)
        viewer = Viewer(writer)
        print(f"viewer joined {player_id}" + ("" if player else " (no recording for this player)"))

        if player:
            # A late viewer gets the current start packet first, as the server bootstraps it
            if player.start:
                await viewer.send(player.start)
            player.viewers.add(viewer)

        try:
            await read_frames(reader, writer)
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        finally:
            viewer.open = False
            if player:
                player.viewers.discard(viewer)
            writer.close()

    async def broadcast(self, player, payload):
        await asyncio.gather(*(viewer.send(payload) for viewer in list(player.viewers)))

    def prepare(self, player):
        """The stream's chunks, built before the start so a long recording does not hold the others up."""
        items, pauses = stream_items(player.recording, self.options.note_delay)
        return Prepared(f"ta-sim-{uuid.uuid4().hex}", group_chunks(items), pauses)

    async def stream(self, player, prepared, started_at):
        options = self.options
        recording = player.recording
        stream_id, chunks, pauses = prepared.stream_id, prepared.chunks, prepared.pauses
        counts = Counts()

        player.start = start_packet(recording, stream_id, player.player_id, options.saber_url, not options.no_saber)
        await self.broadcast(player, player.start)

        sent_at = 0
        sequence = 1
        for chunk in chunks:
            paused = sum(seconds for at, seconds in pauses if at < chunk.items[0].sent_at)
            due = started_at + (chunk.sent_at + paused) / options.speed
            due += random.uniform(0, options.jitter / 1000)

            # Jitter delays chunks but never reorders them
            sent_at = max(sent_at, due)
            await asyncio.sleep(max(0, sent_at - time.monotonic()))

            await self.broadcast(player, chunk_packet(stream_id, player.player_id, sequence, chunk, counts))
            sequence += 1

        await self.broadcast(player, end_packet(recording, stream_id, player.player_id, sequence, len(chunks), counts))
        print(f"{player.player_id}: stream ended after {len(chunks)} chunks")

    async def run(self):
        server = await asyncio.start_server(self.connection, self.options.host, self.options.port)

        for player in self.players.values():
            recording = player.recording
            duration = recording.frames[-1].time if recording.frames else 0
            print(
                f"ws://{self.options.host}:{self.options.port}/live/u/{player.player_id}  "
                f"{recording.player_name or 'unknown player'}, {recording.path.name}, {duration:.0f} s"
            )

        async with server:
            while True:
                if self.options.wait:
                    print(f"starting in {self.options.wait} s")
                    await asyncio.sleep(self.options.wait)

                players = list(self.players.values())
                prepared = [self.prepare(player) for player in players]

                # Every recording starts at the same moment, like a match with "wait for all players"
                started_at = time.monotonic()
                await asyncio.gather(*(self.stream(player, ready, started_at) for player, ready in zip(players, prepared)))

                if not self.options.loop:
                    break
                await asyncio.sleep(self.options.loop_gap)

            print("all streams ended; viewers stay connected until you stop the server (Ctrl+C)")
            await asyncio.Event().wait()


def main():
    parser = argparse.ArgumentParser(description="Replay-stream TARF recordings like a TournamentAssistant server.")
    parser.add_argument("recordings", nargs="+", type=Path, help=".tarf files, one per player")
    parser.add_argument("--host", default="localhost")
    parser.add_argument("--port", type=int, default=1520)
    parser.add_argument("--player-id", help="serve a single recording at this player id instead of its own")
    parser.add_argument("--wait", type=float, default=3, help="seconds before the streams start (default 3)")
    parser.add_argument("--speed", type=float, default=1, help="playback speed (default 1)")
    parser.add_argument("--jitter", type=float, default=0, help="random extra delay per chunk, in ms")
    parser.add_argument("--note-delay", type=float, default=0.3,
                        help="seconds a cut is sent after it happened, once its swing is scored (default 0.3)")
    parser.add_argument("--saber-url", help="share this saber file instead of the recording's own")
    parser.add_argument("--no-saber", action="store_true", help="share no saber")
    parser.add_argument("--loop", action="store_true", help="start the streams again after they end")
    parser.add_argument("--loop-gap", type=float, default=5, help="seconds between loops (default 5)")
    options = parser.parse_args()

    if options.player_id and len(options.recordings) > 1:
        parser.error("--player-id needs a single recording")

    recordings = [read_tarf(path) for path in options.recordings]

    try:
        asyncio.run(LiveServer(recordings, options).run())
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
