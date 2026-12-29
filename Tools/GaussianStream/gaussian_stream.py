"""GSP1 publisher for Python 3.12+ and NumPy. No PLY, simulator or engine required.

    pose = Pose(translation, forward, up, eye, look)  # five xyz triples
    state = MapState(pose)                          # new UUID per mapping run
    with StreamServer(state, bind="127.0.0.1", port=47652) as server:
        state.publish_snapshot([Block(42, centers, packed)])
        state.publish_delta([Block(43, more_centers, more_packed)], Tag.EXTEND)
        state.publish_delta([Block.delete(42)], Tag.CORRECT, base_revision=2)
        state.finish()
        # Keep the context open while clients can join or need the final map.
        application_stop_event.wait()

Build blocks on the mapper's export worker. Block copies the input once into
immutable wire storage. Publish commits only references and metadata, never
waits for readers, serializes the whole map, or does socket I/O. Each reader
holds at most one in-flight packet. A reader missing a delta gets the latest
snapshot. A successful send means accepted by TCP, not decoded or displayed.
Use a new MapState and listener for the next run. Bind only on trusted networks.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from enum import IntEnum
import logging
import math
import operator
import select
import socket
import struct
import threading
import time
import uuid
from collections.abc import Iterable

import numpy as np


HEADER = struct.Struct("<4sHH16sIIII")
POSE = struct.Struct("<15f")
BLOCK_HEADER = struct.Struct("<II")
POINT_BYTES = 4 * 4 + 36 * 2
MAX_BLOCKS = 65_536
MAX_REVISION = 0x7FFFFFFF
UINT32_MAX = 0xFFFFFFFF
log = logging.getLogger(__name__)


class Kind(IntEnum):
    SNAPSHOT = 1
    DELTA = 2
    COMPLETE = 3
    HEARTBEAT = 4


class Tag(IntEnum):
    NORMAL = 0
    EXTEND = 1
    RESCAN = 2
    CORRECT = 3


def _integer(value, low, high, name):
    if isinstance(value, (bool, np.bool_)):
        raise ValueError(f"{name} must be an integer")
    value = operator.index(value)
    if not low <= value <= high:
        raise ValueError(f"{name} must be in [{low}, {high}]")
    return value


@dataclass(frozen=True, slots=True)
class Pose:
    """Unity world vectors. Look is a direction with nonzero XZ projection.

    The receiver flips map Y before applying alignment. The spawn camera uses
    world Y as its up axis, independently of the alignment up vector.
    """

    translation: tuple
    forward: tuple
    up: tuple
    eye: tuple
    look: tuple

    def __post_init__(self):
        for key in ("translation", "forward", "up", "eye", "look"):
            v = np.asarray(getattr(self, key), dtype="<f4")
            if v.shape != (3,) or not np.isfinite(v).all():
                raise ValueError(f"{key} must be a finite xyz triple")
            object.__setattr__(self, key, tuple(map(float, v)))
        if np.linalg.norm(np.cross(self.forward, self.up)) < 1e-8:
            raise ValueError("degenerate alignment")
        # Spawn uses world Y as up. Test both a tiny XZ vector and a near-
        # vertical direction whose unnormalized magnitude happens to be large.
        horizontal = math.hypot(self.look[0], self.look[2])
        if horizontal <= 1e-5 * max(1.0, math.hypot(*self.look)):
            raise ValueError("look must have a nondegenerate horizontal projection")

    def encode(self) -> bytes:
        return POSE.pack(*self.translation, *self.forward, *self.up, *self.eye, *self.look)


@dataclass(frozen=True, slots=True, init=False)
class Block:
    """Stable uint32 ID and entire replacement contents. Use delete() for removal.

    centers[n,4] = raw xyz (right, down, forward, metres) and alpha in [0,1].
    packed[n,36] = normalized covariance xx xy xz yy yz zz, 9 coefficient-
    major RGB triples, 0, sqrt(max diagonal covariance), 0. See pack_gaussians.
    """

    block_id: int
    count: int
    wire: bytes = field(repr=False)

    def __init__(self, block_id: int, centers, packed):
        block_id = _integer(block_id, 0, UINT32_MAX, "block_id")
        c = np.ascontiguousarray(centers, dtype="<f4")
        p = np.ascontiguousarray(packed, dtype="<f2")
        if c.ndim != 2 or c.shape[1] != 4 or p.shape != (len(c), 36):
            raise ValueError("expected centers[n,4] and packed[n,36]")
        n = len(c)
        if BLOCK_HEADER.size + n * POINT_BYTES > UINT32_MAX:
            raise ValueError("block exceeds protocol size")
        if not np.isfinite(c).all() or not np.isfinite(p).all():
            raise ValueError("non-finite block")
        if ((c[:, 3] < 0) | (c[:, 3] > 1)).any():
            raise ValueError("alpha must be in [0,1]")
        if (np.abs(p[:, :6]) > 1).any() or (p[:, [0, 3, 5]] < 0).any():
            raise ValueError("invalid normalized covariance")
        if p[:, 33].any() or p[:, 35].any() or (p[:, 34] < 0).any():
            raise ValueError("expected SH2 tail 0, nonnegative unit, 0")
        data = b"".join((BLOCK_HEADER.pack(block_id, n), c, p))
        object.__setattr__(self, "block_id", block_id)
        object.__setattr__(self, "count", n)
        object.__setattr__(self, "wire", data)

    @classmethod
    def delete(cls, block_id: int) -> Block:
        return cls(block_id, np.empty((0, 4), "<f4"), np.empty((0, 36), "<f2"))


def pack_gaussians(xyz, opacity_logits, log_scales, rotations_wxyz, sh):
    """Convert raw splats to Block arrays. Supply sh[n,(degree+1)**2,3], DC first.

    SH0/1 is zero-padded. SH3 or higher is explicitly truncated to SH2 (9 RGB
    coefficients). For large maps call per block or in bounded batches.
    """
    xyz, a, scales, q, sh = (
        np.asarray(v, dtype=np.float32)
        for v in (xyz, opacity_logits, log_scales, rotations_wxyz, sh)
    )
    if xyz.ndim != 2 or xyz.shape[1] != 3:
        raise ValueError("expected xyz[n,3]")
    n = len(xyz)
    if (a.shape not in ((n,), (n, 1)) or scales.shape != (n, 3) or q.shape != (n, 4)
            or sh.ndim != 3 or sh.shape[0] != n or sh.shape[2] != 3
            or not sh.shape[1] or math.isqrt(sh.shape[1]) ** 2 != sh.shape[1]):
        raise ValueError("invalid opacity, log scales, wxyz or SH shape")
    if not all(np.isfinite(v).all() for v in (xyz, a, scales, q, sh)):
        raise ValueError("non-finite splat")

    centers = np.empty((n, 4), "<f4")
    centers[:, :3] = xyz
    with np.errstate(over="ignore", under="ignore", invalid="ignore"):
        centers[:, 3] = 1 / (1 + np.exp(-a.reshape(n)))
        norm2 = (q * q).sum(axis=1)
        if (norm2 < 1e-12).any() or not np.isfinite(norm2).all():
            raise ValueError("degenerate quaternion")
        w, x, y, z = (q / np.sqrt(norm2)[:, None]).T
        m = np.empty((n, 3, 3), np.float32)
        m[:, 0, 0] = 1 - 2 * (y*y + z*z)
        m[:, 0, 1] = 2 * (x*y - z*w)
        m[:, 0, 2] = 2 * (x*z + y*w)
        m[:, 1, 0] = 2 * (x*y + z*w)
        m[:, 1, 1] = 1 - 2 * (x*x + z*z)
        m[:, 1, 2] = 2 * (y*z - x*w)
        m[:, 2, 0] = 2 * (x*z - y*w)
        m[:, 2, 1] = 2 * (y*z + x*w)
        m[:, 2, 2] = 1 - 2 * (x*x + y*y)
        m *= np.exp(scales)[:, None, :]
        cov = np.einsum("nik,njk->nij", m, m)
    if not np.isfinite(cov).all():
        raise ValueError("non-finite covariance")
    norm = np.maximum(1e-20, cov.diagonal(axis1=1, axis2=2).max(axis=1))
    packed = np.zeros((n, 36), "<f2")
    packed[:, :6] = cov[:, (0, 0, 0, 1, 1, 2), (0, 1, 2, 1, 2, 2)] / norm[:, None]
    rgb = sh[:, :9].reshape(n, min(9, sh.shape[1]) * 3)
    packed[:, 6:6+rgb.shape[1]] = np.clip(rgb, -65504, 65504)
    packed[:, 34] = np.minimum(np.sqrt(norm), 65504)
    return centers, packed


@dataclass(frozen=True, slots=True)
class Packet:
    """Immutable, scatter/gather representation. Blocks are shared across clients."""

    kind: Kind
    tag: Tag
    session: uuid.UUID
    revision: int
    base_revision: int
    blocks: tuple[Block, ...] = ()
    pose: bytes = b""

    @property
    def payload_bytes(self):
        return len(self.pose) + sum(len(b.wire) for b in self.blocks)

    def chunks(self):
        yield HEADER.pack(b"GSP1", self.kind, self.tag, self.session.bytes,
                          self.revision, self.base_revision, len(self.blocks), self.payload_bytes)
        if self.pose:
            yield self.pose
        for block in self.blocks:
            yield block.wire


class MapState:
    """One bounded run, shared by a producer and any StreamServer readers.

    A full snapshot can replace the map at any time before finish(). Each
    publish returns the new revision. For competing producers, pass the
    revision you based your changes on to reject stale deltas. Errors leave
    both the current snapshot and revision unchanged. finish() is terminal.
    """

    def __init__(self, pose: Pose, *, max_points=3_000_000, session: uuid.UUID | None = None):
        if not isinstance(pose, Pose):
            raise TypeError("expected a Pose")
        self._pose = pose.encode()
        self._session = uuid.uuid4() if session is None else session
        if not isinstance(self._session, uuid.UUID) or not self._session.int:
            raise ValueError("expected a nonzero session UUID")
        self._limit = _integer(max_points, 1, UINT32_MAX // POINT_BYTES, "max_points")
        self._changed = threading.Condition()
        self._map: dict[int, Block] = {}
        self._snapshot: Packet | None = None
        self._delta: Packet | None = None
        self._done = False

    @property
    def session(self):
        return self._session

    @property
    def revision(self):
        with self._changed:
            return self._snapshot.revision if self._snapshot else 0

    def publish_snapshot(self, blocks: Iterable[Block]) -> int:
        return self._publish(blocks, Kind.SNAPSHOT, Tag.NORMAL, None)

    def publish_delta(self, blocks: Iterable[Block], tag: Tag = Tag.NORMAL,
                      *, base_revision: int | None = None) -> int:
        if base_revision is not None:
            base_revision = _integer(base_revision, 1, MAX_REVISION, "base_revision")
        return self._publish(blocks, Kind.DELTA, Tag(tag), base_revision)

    def _publish(self, blocks, kind, tag, base_revision):
        changes = {}
        points = 0
        for b in blocks:
            if not isinstance(b, Block):
                raise TypeError("expected Block values")
            if b.block_id in changes:
                raise ValueError(f"duplicate block {b.block_id}")
            if not b.count and kind == Kind.SNAPSHOT:
                raise ValueError("snapshot cannot contain deletions")
            changes[b.block_id] = b
            points += b.count
            if len(changes) > MAX_BLOCKS or points > self._limit:
                raise ValueError("update exceeds block or point limit")
        if not changes:
            raise ValueError("empty update")

        with self._changed:
            if self._done:
                raise RuntimeError("session already finished")
            base = self.revision
            if base >= MAX_REVISION:
                raise OverflowError("start a new session before revision overflow")
            if base_revision is not None and base != base_revision:
                raise ValueError(f"stale base {base_revision}, expected {base}")
            rev = base + 1
            delta = None
            if kind == Kind.DELTA:
                if not base:
                    raise ValueError("publish the initial snapshot first")
                updated = self._map.copy()
                for key, block in changes.items():
                    if block.count:
                        updated[key] = block
                    elif key in updated:
                        del updated[key]
                    else:
                        raise ValueError(f"cannot delete missing block {key}")
                delta = Packet(kind, tag, self.session, rev, base, tuple(changes.values()))
                if delta.payload_bytes > UINT32_MAX:
                    raise ValueError("delta exceeds payload size limit")
            else:
                updated = changes
            if not 1 <= len(updated) <= MAX_BLOCKS:
                raise ValueError("map must contain 1..65536 blocks")
            if sum(b.count for b in updated.values()) > self._limit:
                raise ValueError("map exceeds point limit")
            snapshot = Packet(Kind.SNAPSHOT, Tag.NORMAL, self.session, rev, 0,
                              tuple(updated.values()), self._pose)
            if snapshot.payload_bytes > UINT32_MAX:
                raise ValueError("snapshot exceeds payload size limit")
            self._map, self._snapshot, self._delta = updated, snapshot, delta
            self._changed.notify_all()
            return rev

    def finish(self) -> int:
        with self._changed:
            if not self._snapshot:
                raise ValueError("cannot finish an empty session")
            self._done = True
            self._changed.notify_all()
            return self.revision

    def packet_after(self, last: int, timeout: float = 0) -> Packet | None:
        """Read one packet for this session. Start at 0. Stop at COMPLETE.

        Before the first publish there is no valid revision, so timeout returns
        None. Once initialized, timeout returns a heartbeat at the same revision.
        """
        with self._changed:
            last = _integer(last, 0, self.revision, "last")
            self._changed.wait_for(lambda: self._done or last != self.revision, timeout)
            if self._snapshot is None:
                return None
            if last != self.revision:
                if self._delta and last == self._delta.base_revision:
                    return self._delta
                return self._snapshot
            kind = Kind.COMPLETE if self._done else Kind.HEARTBEAT
            return Packet(kind, Tag.NORMAL, self.session, last, last)


class StreamServer:
    """Bounded TCP listener. Use as a context manager, or call start()/close().

    Only viewer threads touch network I/O. Each has one cursor and no queue.
    We never abandon a partially sent frame on a live TCP connection. A slow
    viewer either catches up with a full snapshot or hits the packet deadline
    and must reconnect. There are no application-level acknowledgements.
    """

    def __init__(self, state: MapState, bind="127.0.0.1", port=47652, *,
                 max_clients=4, heartbeat=1.0, send_timeout=10.0, announce_camera=False):
        self.state = state
        self.bind = bind
        self.port = _integer(port, 0, 65535, "port")
        self._limit = _integer(max_clients, 1, 128, "max_clients")
        if not all(math.isfinite(t) and t > 0 for t in (heartbeat, send_timeout)):
            raise ValueError("timeouts must be positive and finite")
        self._heartbeat = heartbeat
        self._announce_camera = announce_camera
        self._send_timeout = send_timeout
        self._stop = threading.Event()
        self._lock = threading.Lock()
        self._clients: dict[socket.socket, threading.Thread] = {}
        self._listener = None
        self._thread = None
        self.connected = threading.Event()

    def start(self) -> StreamServer:
        if self._listener is not None or self._stop.is_set():
            raise RuntimeError("server cannot be restarted")
        listener = socket.create_server((self.bind, self.port), backlog=self._limit)
        listener.settimeout(0.2)
        self.port = listener.getsockname()[1]
        self._listener = listener
        self._thread = threading.Thread(target=self._accept, name="gsp-listen", daemon=True)
        self._thread.start()
        return self

    __enter__ = start

    def __exit__(self, *exc):
        self.close()

    def close(self):
        self._stop.set()
        if self._listener is None:
            return
        self._listener.close()
        self._thread.join()
        with self._lock:
            workers = list(self._clients.values())
        for worker in workers:
            worker.join()

    def _accept(self):
        while not self._stop.is_set():
            try:
                conn, peer = self._listener.accept()
            except TimeoutError:
                continue
            except OSError:
                if not self._stop.is_set():
                    log.exception("accept failed")
                    self._stop.wait(0.2)
                continue
            with self._lock:
                if self._stop.is_set() or len(self._clients) >= self._limit:
                    conn.close()
                    log.warning("reject peer=%s reason=capacity_or_shutdown", peer)
                    continue
                worker = threading.Thread(target=self._serve, args=(conn, peer),
                                          name=f"gsp-{peer[1]}", daemon=True)
                self._clients[conn] = worker
                self.connected.set()
                worker.start()

    def _serve(self, conn, peer):
        last = 0
        sent = 0
        log.info("connect peer=%s session=%s", peer, self.state.session.hex)
        try:
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            conn.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 256 * 1024)
            conn.settimeout(0.2)
            heartbeat_at = time.perf_counter() + (0 if self._announce_camera else self._heartbeat)
            while not self._stop.is_set():
                # Poll in short slices so close() also wakes idle connections.
                wait = min(0.2, self._heartbeat) if not last and not self._announce_camera else min(
                    0.2, max(0, heartbeat_at - time.perf_counter()))
                packet = self.state.packet_after(last, wait)
                if packet is None and self._announce_camera and time.perf_counter() >= heartbeat_at:
                    packet = Packet(Kind.HEARTBEAT, Tag.NORMAL, self.state.session, 0, 0)
                if packet is None or packet.kind == Kind.HEARTBEAT:
                    if select.select([conn], [], [], 0)[0]:
                        if conn.recv(1):
                            log.warning("unexpected input peer=%s", peer)
                        break
                    if packet is None or time.perf_counter() < heartbeat_at:
                        continue

                start = time.perf_counter()
                deadline = start + self._send_timeout
                sent = 0
                for chunk in packet.chunks():
                    view = memoryview(chunk)
                    while view:
                        if self._stop.is_set():
                            return
                        remaining = deadline - time.perf_counter()
                        if remaining <= 0:
                            raise TimeoutError("packet send deadline")
                        # Winsock can queue a whole large send despite SO_SNDBUF.
                        # Bound the individual write and poll for cancellation.
                        conn.settimeout(min(0.2, remaining))
                        try:
                            size = conn.send(view[:65536])
                        except TimeoutError:
                            continue
                        if size == 0:
                            raise ConnectionError("closed while sending")
                        sent += size
                        view = view[size:]
                del view, chunk
                now = time.perf_counter()
                heartbeat_at = now + self._heartbeat
                skipped = max(0, packet.revision - last - 1) if last else 0
                log.info("send peer=%s kind=%s rev=%d base=%d tag=%s blocks=%d "
                         "bytes=%d ms=%.2f coalesced=%d", peer, packet.kind.name,
                         packet.revision, packet.base_revision, packet.tag.name,
                         len(packet.blocks), sent, (now - start) * 1000, skipped)
                last, complete = packet.revision, packet.kind == Kind.COMPLETE
                del packet
                sent = 0
                if complete:
                    # Preserve the final frame until peer close. No repeated COMPLETE.
                    while not self._stop.is_set():
                        if select.select([conn], [], [], 0.2)[0]:
                            break
                    break
        except OSError as exc:
            if not self._stop.is_set():
                log.warning("transport error peer=%s last=%d partial_bytes=%d error=%s",
                            peer, last, sent, exc)
        finally:
            conn.close()
            with self._lock:
                del self._clients[conn]
                if not self._clients:
                    self.connected.clear()
            log.info("disconnect peer=%s last=%d", peer, last)
