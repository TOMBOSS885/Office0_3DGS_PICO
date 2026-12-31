"""Inspect a RoomXR trial from local JSONL or the optional UDP mirror. No robot output."""
import argparse
import collections
import ipaddress
import json
from pathlib import Path
import re
import socket
import time
import zlib
from contextlib import ExitStack

KINDS = {"start", "end", "pause", "sample", "change", "select", "miss", "clear"}


def parse(data):
    if data.startswith(b"IX\x01"):
        inflater = zlib.decompressobj(-zlib.MAX_WBITS)
        try:
            data = inflater.decompress(data[3:], 32768)
        except zlib.error as exc:
            raise ValueError("invalid deflate payload") from exc
        if not inflater.eof or inflater.unused_data or inflater.unconsumed_tail:
            raise ValueError("invalid payload size")
    record = json.loads(data)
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
    if record["kind"] == "select" and record.get("source") not in (
            "Eyes", "HeadForward", "RightHandRay", "RightRay", "LeftRay"):
        raise ValueError("unknown point source")
    if type(record.get("dropped")) is not int or record["dropped"] < 0:
        raise ValueError("invalid drop counter")
    if type(record.get("simulated")) is not bool:
        raise ValueError("expected simulated flag")
    return record


class Trial:
    def __init__(self):
        self.id = None
        self.simulated = False
        self.max_bytes = self.dropped = 0
        self.last = self.gaps = self.old = self.foreign = self.invalid = 0
        self.last_us = -1
        self.counts = collections.Counter()
        self.sources = collections.Counter()

    def accept(self, data):
        try:
            row = parse(data)
        except (ValueError, RecursionError):
            self.invalid += 1
            return None
        if self.id is None:
            self.id = row["trial"]
            self.simulated = row["simulated"]
        if row["trial"] != self.id or row["simulated"] != self.simulated:
            self.foreign += 1
            return None
        if row["seq"] <= self.last or row["timeUs"] < self.last_us:
            self.old += 1
            return None
        if (row["kind"] == "start") != (row["seq"] == 1) or self.counts["end"]:
            self.invalid += 1
            return None
        self.max_bytes = max(self.max_bytes, len(data))
        self.dropped = max(self.dropped,row['dropped'])
        self.gaps += row["seq"] - self.last - 1
        self.last, self.last_us = row["seq"], row["timeUs"]
        self.counts[row["kind"]] += 1
        if row["kind"] == "select":
            self.sources[row["source"]] += 1
        return row

    def summary(self):
        return dict(trial=self.id, simulated=self.simulated, max_bytes=self.max_bytes, records=sum(self.counts.values()), missing=self.gaps, dropped=self.dropped,
                    stale=self.old, foreign=self.foreign, invalid=self.invalid,
                    kinds=self.counts, sources=self.sources,
                    complete=self.counts["start"]==1 and self.counts["end"]==1
                    and not (self.gaps or self.dropped or self.old or self.foreign or self.invalid))


def listen(args):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind((str(args.bind), args.port))
        print("listening", sock.getsockname(), flush=True)
        sock.settimeout(1)
        last = time.monotonic()
        while time.monotonic()-last < args.timeout:
            try:
                packet, addr = sock.recvfrom(65535)
            except socket.timeout:
                continue
            if args.sender and addr[0] != str(args.sender):
                continue
            yield packet
            last = time.monotonic()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", type=ipaddress.IPv4Address, default="127.0.0.1")
    parser.add_argument("--sender", type=ipaddress.IPv4Address)
    parser.add_argument("--port", type=int, default=47654)
    parser.add_argument("--timeout", type=int, default=90, help="UDP idle timeout, seconds")
    parser.add_argument("--replay", type=Path, help="read a single local JSONL trial")
    parser.add_argument("--save", type=Path, help="save accepted UDP records to a new file")
    args = parser.parse_args()
    if args.replay and args.save:
        parser.error("--save is only available for live UDP input")
    if not args.replay and not args.bind.is_loopback and not args.sender:
        parser.error("set --sender to the Unity computer's private IPv4 address")
    if not (1 <= args.port <= 65535 and args.timeout > 0):
        parser.error("invalid port or timeout")
    with ExitStack() as stack:
        stream = stack.enter_context(args.replay.open("rb")) if args.replay else listen(args)
        output = stack.enter_context(args.save.open("xb")) if args.save else None
        trial = Trial()
        try:
            for data in stream:
                row = trial.accept(data)
                if row is None:
                    continue
                if output:
                    output.write(json.dumps(row,ensure_ascii=False,separators=(",",":")).encode("utf-8") + b"\n")
                    output.flush()
                if row["kind"] not in ("sample","change"):
                    print(f'{row["seq"]} {row["kind"]} {row.get("source","")}', flush=True)
                if not args.replay and row["kind"] == "end":
                    break
        except KeyboardInterrupt:
            pass
        result = trial.summary()
        print(json.dumps(result, ensure_ascii=False))
        return 0 if result["complete"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
