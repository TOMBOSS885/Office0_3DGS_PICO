"""Inspect a RoomXR trial from local JSONL or the optional UDP mirror. No robot output."""
import argparse
from contextlib import ExitStack
import ipaddress
import json
from pathlib import Path
import socket
import time

if __package__:
    from .interaction_protocol import Trial, parse
else:
    from interaction_protocol import Trial, parse


def listen(args, trial):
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
            row = trial.accept(packet)
            if row is not None:
                last = time.monotonic()
                yield row
                if row["kind"] == "end":
                    return


def consume(rows, save=None, reference=None):
    """Only create a file when there is data. Never overwrite an earlier run."""
    with ExitStack() as stack:
        output = None
        differences = 0
        for row in rows:
            if row is None:
                continue
            if reference is not None:
                expected = next(reference, None)
                if expected is None or row != parse(expected):
                    differences += 1
            if save and output is None:
                save.parent.mkdir(parents=True, exist_ok=True)
                output = stack.enter_context(save.open("x", encoding="utf-8", newline="\n"))
            if output:
                output.write(json.dumps(row, ensure_ascii=False, separators=(",", ":")) + "\n")
                output.flush()
            if row["kind"] not in ("sample", "change"):
                print(f'{row["seq"]} {row["kind"]} {row.get("source", "")}', flush=True)
        if reference is not None:
            differences += sum(1 for _ in reference)
        return differences


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", type=ipaddress.IPv4Address, default="127.0.0.1")
    parser.add_argument("--sender", type=ipaddress.IPv4Address)
    parser.add_argument("--port", type=int, default=47654)
    parser.add_argument("--timeout", type=int, default=90, help="UDP idle timeout, seconds")
    parser.add_argument("--replay", type=Path, help="read a single local JSONL trial")
    parser.add_argument("--save", type=Path, help="save accepted UDP records to a new file")
    parser.add_argument("--compare", type=Path, help="compare replay with another JSONL file in order")
    parser.add_argument("--join-late", action="store_true", help="accept partial UDP trials without start")
    args = parser.parse_args()
    if args.compare and not args.replay:
        parser.error("--compare requires --replay")
    if args.replay and args.save:
        parser.error("--save is only available for live UDP input")
    if not args.replay and not args.bind.is_loopback and not args.sender:
        parser.error("set --sender to the Unity computer's private IPv4 address")
    if not (1 <= args.port <= 65535 and args.timeout > 0):
        parser.error("invalid port or timeout")
    if args.save and args.save.exists():
        parser.error(f"output already exists: {args.save}")
    trial = Trial(join_late=bool(args.replay or args.join_late))
    differences = None
    interrupted = False
    try:
        if args.replay:
            with ExitStack() as stack:
                stream = stack.enter_context(args.replay.open("rb"))
                expected = stack.enter_context(args.compare.open("rb")) if args.compare else None
                differences = consume(map(trial.accept, stream), reference=expected)
        else:
            consume(listen(args, trial), args.save)
    except KeyboardInterrupt:
        interrupted = True
    except (OSError, ValueError, RecursionError, OverflowError) as exc:
        parser.error(str(exc))
    result = trial.summary()
    if interrupted:
        result.update(interrupted=True, complete=False)
    if args.compare:
        result["different_rows"] = differences
        result["match"] = differences == 0 and result["complete"]
    print(json.dumps(result, ensure_ascii=False))
    return 0 if result.get("match", result["complete"]) else 1


if __name__ == "__main__":
    raise SystemExit(main())
