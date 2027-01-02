"""RoomXR v1 decoding and trial integrity checks, shared by live and offline consumers."""
import collections
import json
import math
import re
import zlib

KINDS = {"start", "end", "pause", "sample", "change", "select", "miss", "clear"}
CONTROL = {"start", "end", "pause"}


def reject_nonfinite(value):
    raise ValueError(f"invalid numeric constant {value}")


def finite_float(value):
    parsed = float(value)
    if not math.isfinite(parsed):
        reject_nonfinite(value)
    return parsed


def vector(row, key, axes="xyz"):
    value = row.get(key)
    if not isinstance(value, dict) or any(
        type(value.get(axis)) not in (int, float) or not math.isfinite(value[axis])
        for axis in axes
    ):
        raise ValueError(f"invalid {key}")


def validate_selection(row):
    """Match the confirmation to the exact hit recorded by PreviewPointing."""
    vector(row, "selectedWorld")
    vector(row, "selectedModel")
    source = row.get("source")
    pinch = row["byGesture"]
    if not row["ready"]:
        raise ValueError("selection before map ready")
    if source in ("LeftRay", "RightRay"):
        hand = row["left" if source == "LeftRay" else "right"]
        if pinch or not hand["tracked"] or hand.get("hit") is not True:
            raise ValueError("invalid controller confirmation")
        vector(hand, "target")
        target = hand["target"]
    elif source == "RightHandRay":
        if not pinch or not row["gestureHit"]:
            raise ValueError("invalid hand confirmation")
        target = row["handTarget"]
    elif source in ("Eyes", "HeadForward"):
        if not row["gazeHit"] or (source == "HeadForward") != (row["gazeMode"] == "head"):
            raise ValueError("invalid gaze confirmation")
        if pinch and not row["leftHand"]["tracked"]:
            raise ValueError("missing gaze confirmation hand")
        target = row["gazeTarget"]
    else:
        raise ValueError("unknown selection source")
    if any(row["selectedWorld"][axis] != target[axis] for axis in "xyz"):
        raise ValueError("selected world point differs from hit")


def validate_observation(row):
    """Check fields used for analysis, allowing early v1 without controller ray vectors."""
    for key in ("ready", "live", "gazeHit", "gestureHit", "byGesture"):
        if type(row.get(key)) is not bool:
            raise ValueError(f"invalid {key}")
    if not isinstance(row.get("map"), str) or type(row.get("revision")) is not int:
        raise ValueError("invalid map metadata")
    if row["live"] and (not re.fullmatch("[0-9a-f]{32}", row["map"]) or row["revision"] <= 0):
        raise ValueError("invalid live map identity")
    for key in ("inputFrame", "inputUs"):
        if type(row.get(key)) is not int or row[key] < -1:
            raise ValueError(f"invalid {key}")
    vector(row, "head")
    vector(row, "orientation", "xyzw")
    if row.get("gazeMode") not in ("usb", "xr", "head", "none"):
        raise ValueError("invalid gaze mode")
    if row["gazeMode"] in ("usb", "xr"):
        vector(row, "eyesLocal")
        if not .25 < sum(row["eyesLocal"][axis]**2 for axis in "xyz") < 2.25:
            raise ValueError("invalid eye direction")
    for side in ("left", "right", "leftHand", "rightHand"):
        item = row.get(side)
        if not isinstance(item, dict) or type(item.get("tracked")) is not bool:
            raise ValueError(f"invalid {side} state")
    if row["gazeHit"]:
        if row["gazeMode"] == "none":
            raise ValueError("gaze hit without a pointer")
        vector(row, "gazeTarget")
    if row["gestureHit"]:
        if not row["rightHand"]["tracked"]:
            raise ValueError("hand ray hit without a tracked hand")
        vector(row, "handTarget")
    if row["kind"] == "select":
        validate_selection(row)


def parse(data):
    if data.startswith(b"IX\x01"):
        inflater = zlib.decompressobj(-zlib.MAX_WBITS)
        try:
            data = inflater.decompress(data[3:], 32768)
        except zlib.error as exc:
            raise ValueError("invalid deflate payload") from exc
        if not inflater.eof or inflater.unused_data or inflater.unconsumed_tail:
            raise ValueError("invalid payload size")
    record = json.loads(data, parse_constant=reject_nonfinite, parse_float=finite_float)
    if not isinstance(record, dict) or record.get("schema") != "roomxr.interaction.v1":
        raise ValueError("unexpected schema")
    if not isinstance(record.get("trial"), str) or not re.fullmatch("[0-9a-f]{32}", record["trial"]):
        raise ValueError("bad trial id")
    if type(record.get("seq")) is not int or record["seq"] < 1:
        raise ValueError("bad sequence")
    if type(record.get("timeUs")) is not int or record["timeUs"] < 0:
        raise ValueError("bad time")
    if not isinstance(record.get("kind"), str) or record["kind"] not in KINDS:
        raise ValueError("bad kind")
    if type(record.get("dropped")) is not int or record["dropped"] < 0:
        raise ValueError("invalid drop counter")
    if type(record.get("simulated")) is not bool:
        raise ValueError("expected simulated flag")
    if (record["kind"] == "start") != (record["seq"] == 1):
        raise ValueError("start must be sequence 1")
    if record["kind"] not in CONTROL:
        validate_observation(record)
    return record


class Trial:
    def __init__(self, *, join_late=False):
        self.join_late = join_late
        self.before_start = 0
        self.channels = dict.fromkeys(("observations", "eyes", "controllers", "hands"), 0)
        self.id = None
        self.simulated = False
        self.max_bytes = self.dropped = 0
        self.last = self.gaps = self.old = self.foreign = self.invalid = 0
        self.last_us = -1
        self.counts = collections.Counter()
        self.sources = collections.Counter()
        self.gesture_selections = 0
        self.map_conflicts = 0
        self._map = self._revision = self._source = self._last_known = None

    def _accept_map(self, row):
        # A map update can be coalesced, or refine the same source frame.
        # Only one active map is needed, including across pause markers.
        revision = row["revision"]
        source = row["inputFrame"], row["inputUs"]
        if not row["live"]:
            return revision == 0 and source == (-1, -1)
        if self._map == row["map"]:
            if revision == self._revision:
                return source == self._source
            if revision < self._revision:
                return False
            if -1 not in source and self._last_known and source != self._last_known:
                if source[0] <= self._last_known[0] or source[1] <= self._last_known[1]:
                    return False
        else:
            self._last_known = None
        self._map, self._revision, self._source = row["map"], revision, source
        if -1 not in source:
            self._last_known = source
        return True

    def accept(self, data):
        try:
            row = parse(data)
        except (ValueError, RecursionError, OverflowError, TypeError):
            self.invalid += 1
            return None
        if self.id is None:
            if row["kind"] != "start" and not self.join_late:
                self.before_start += 1
                return None
            self.id = row["trial"]
            self.simulated = row["simulated"]
        if row["trial"] != self.id or row["simulated"] != self.simulated:
            self.foreign += 1
            return None
        if row["seq"] <= self.last or row["timeUs"] < self.last_us:
            self.old += 1
            return None
        if self.counts["end"] or row["dropped"] < self.dropped:
            self.invalid += 1
            return None
        if row["kind"] not in CONTROL and not self._accept_map(row):
            self.map_conflicts += 1
            self.invalid += 1
            return None
        self.max_bytes = max(self.max_bytes, len(data))
        self.dropped = row["dropped"]
        self.gaps += row["seq"] - self.last - 1
        self.last, self.last_us = row["seq"], row["timeUs"]
        self.counts[row["kind"]] += 1
        if row["kind"] not in CONTROL:
            self.channels["observations"] += 1
            if row["gazeMode"] in ("usb", "xr"):
                self.channels["eyes"] += 1
            if row["left"]["tracked"] or row["right"]["tracked"]:
                self.channels["controllers"] += 1
            if row["leftHand"]["tracked"] or row["rightHand"]["tracked"]:
                self.channels["hands"] += 1
        if row["kind"] == "select":
            self.sources[row["source"]] += 1
            self.gesture_selections += int(row["byGesture"])
        return row

    def summary(self):
        continuous = (self.counts["start"] == self.counts["end"] == 1
                      and not (self.gaps or self.dropped or self.old or self.foreign or self.invalid))
        return dict(trial=self.id, simulated=self.simulated, max_bytes=self.max_bytes,
                    records=sum(self.counts.values()), missing=self.gaps, dropped=self.dropped,
                    stale=self.old, foreign=self.foreign, invalid=self.invalid, before_start=self.before_start,
                    kinds=self.counts, sources=self.sources, gesture_selections=self.gesture_selections,
                    map_conflicts=self.map_conflicts, **self.channels,
                    continuous=continuous, complete=continuous and self.channels["observations"] > 0)
