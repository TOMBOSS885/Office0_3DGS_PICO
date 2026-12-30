"""GSV1 paired RGB-D for a trusted TCP link, independent of the map socket.

    with RgbdServer(map_state.session, port=0) as video:
        # RGB HxWx3 uint8, aligned raw depth HxW uint16. Metres = raw / units.
        video.publish_arrays(frame_id, capture_us, rgb, depth, units, map_state.revision)
        # Keep the context open while viewers need the most recent pair.

Wire order: <4s16sQQIdII (56 bytes), then exactly one RGB JPEG and one
grayscale 16-bit PNG. The UUID is uuid.bytes, as in GSP1/GSP2. The source supplies
the capture clock in microseconds and frame number. Revision 0 means unknown.
Each pair is independent. Readers can skip frames and rejoin at the latest.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from io import BytesIO
import logging
import math
import operator
import select
import socket
import struct
import threading
import time
import uuid

import numpy as np
from PIL import Image


HEADER = struct.Struct("<4s16sQQIdII")
MAX_JPEG_BYTES = 12 << 20
MAX_PNG_BYTES = 8 << 20
log = logging.getLogger(__name__)


@dataclass(frozen=True, slots=True)
class RgbdFrame:
    session: uuid.UUID
    frame_id: int
    timestamp_us: int
    revision: int
    rgb_jpeg: bytes = field(repr=False)
    depth_png: bytes = field(repr=False)
    units_per_metre: float

    def chunks(self):
        yield HEADER.pack(b"GSV1", self.session.bytes, self.frame_id, self.timestamp_us,
                          self.revision, self.units_per_metre, len(self.rgb_jpeg), len(self.depth_png))
        yield self.rgb_jpeg
        yield self.depth_png


def _integer(value, low, high, name):
    if isinstance(value, (bool, np.bool_)):
        raise ValueError(f"{name} must be an integer")
    value = operator.index(value)
    if not low <= value <= high:
        raise ValueError(f"{name} must be in [{low}, {high}]")
    return value


def _metadata(frame_id, timestamp_us, revision, units):
    if isinstance(units, (bool, np.bool_)) or not math.isfinite(units) or units <= 0:
        raise ValueError("units_per_metre must be positive and finite")
    return (_integer(frame_id, 0, 2**64 - 1, "frame_id"),
            _integer(timestamp_us, 0, 2**64 - 1, "timestamp_us"),
            _integer(revision, 0, 0x7fffffff, "revision"), float(units))


def _check_lengths(jpeg_size, png_size):
    if not 4 <= jpeg_size <= MAX_JPEG_BYTES or not 45 <= png_size <= MAX_PNG_BYTES:
        raise ValueError(f"invalid GSV1 image lengths {jpeg_size}, {png_size}")


def _check_size(width, height):
    if not (1 <= min(width, height) <= 1440 and max(width, height) <= 2560):
        raise ValueError(f"invalid RGB-D size {width}x{height}, maximum 2560x1440 or portrait")


def _check_images(jpeg, png):
    # Inspect headers and PNG checksums without converting pixels or re-encoding.
    if (not jpeg.startswith(b"\xff\xd8") or not jpeg.endswith(b"\xff\xd9")
            or not png.startswith(b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR")
            or png[24:26] != b"\x10\x00"
            or not png.endswith(b"\x00\x00\x00\x00IEND\xaeB\x60\x82")):
        raise ValueError("expected complete RGB JPEG and 16-bit grayscale PNG")
    size = struct.unpack_from(">II", png, 16)
    _check_size(*size)
    try:
        with Image.open(BytesIO(jpeg), formats=["JPEG"]) as rgb:
            if rgb.mode != "RGB" or rgb.size != size:
                raise ValueError("expected RGB JPEG aligned with depth PNG")
        with Image.open(BytesIO(png), formats=["PNG"]) as depth:
            if depth.size != size or getattr(depth, "is_animated", False):
                raise ValueError("expected a single depth PNG")
            depth.verify()
    except (OSError, SyntaxError, Image.DecompressionBombError, struct.error, IndexError, KeyError) as exc:
        raise ValueError("damaged RGB-D image") from exc


def read_exact(sock, size):
    data = bytearray(size)
    view = memoryview(data)
    while view:
        n = sock.recv_into(view)
        if not n:
            raise EOFError(f"GSV1 connection closed with {len(view)} bytes missing")
        view = view[n:]
    return bytes(data)


def read_frame(sock: socket.socket) -> RgbdFrame:
    """Block for one pair, using the caller's socket timeout.

    EOFError on clean or partial EOF, OSError on transport errors (including
    TimeoutError), ValueError on malformed frames. Reconnect after any error:
    the socket may be partway through a frame. Check session against the map.
    """
    magic, sid, number, stamp, rev, units, nj, npng = HEADER.unpack(read_exact(sock, HEADER.size))
    session = uuid.UUID(bytes=sid)
    if magic != b"GSV1" or not session.int:
        raise ValueError("invalid GSV1 magic or session")
    _metadata(number, stamp, rev, units)
    _check_lengths(nj, npng)
    jpeg = read_exact(sock, nj)
    png = read_exact(sock, npng)
    _check_images(jpeg, png)
    return RgbdFrame(session, number, stamp, rev, jpeg, png, units)


@dataclass(slots=True)
class _Arrays:
    frame_id: int
    timestamp_us: int
    revision: int
    units: float
    rgb: np.ndarray
    depth: np.ndarray

    def encode(self, session):
        jpeg, png = BytesIO(), BytesIO()
        Image.fromarray(self.rgb).save(jpeg, "JPEG", quality=85)
        # Lossless 16-bit depth. Level 3 substantially reduces RGB-D traffic
        # on smooth surfaces without moving compression onto the map thread.
        Image.fromarray(self.depth).save(png, "PNG", compress_level=3)
        _check_lengths(jpeg.tell(), png.tell())
        return RgbdFrame(session, self.frame_id, self.timestamp_us, self.revision,
                         jpeg.getvalue(), png.getvalue(), self.units)


class RgbdServer:
    """One replaceable input pair, one encoder, one latest encoded pair.

    No client queues. A blocked viewer owns at most one in-flight frame and
    disconnects on its send deadline. Delivery has no application-level ACK.
    """

    def __init__(self, session: uuid.UUID, bind="127.0.0.1", port=47653, *,
                 fps=12.0, send_timeout=2.0, max_clients=2, preamble=b""):
        if not isinstance(session, uuid.UUID) or not session.int:
            raise ValueError("expected a nonzero session UUID")
        if not math.isfinite(fps) or not 0.1 <= fps <= 120:
            raise ValueError("fps must be in [0.1, 120]")
        if not math.isfinite(send_timeout) or not 0 < send_timeout <= 60:
            raise ValueError("send_timeout must be in (0, 60]")
        self.session = session
        self._preamble = preamble
        self.bind = bind
        self.port = _integer(port, 0, 65535, "port")
        self._limit = _integer(max_clients, 1, 8, "max_clients")
        self._period = 1.0 / fps
        self._timeout = send_timeout
        self.connected = threading.Event()
        self._stop = threading.Event()
        self._changed = threading.Condition()
        self._pending: _Arrays | RgbdFrame | None = None
        self._latest: RgbdFrame | None = None
        self._generation = 0
        self._offered = self._failed = 0
        self._clients: dict[socket.socket, tuple[threading.Thread, int]] = {}
        self._listener = None
        self._encoder = threading.Thread(target=self._pump, name="gsv-encode", daemon=True)
        self._acceptor = threading.Thread(target=self._accept, name="gsv-listen", daemon=True)

    def start(self) -> RgbdServer:
        if self._listener is not None or self._stop.is_set():
            raise RuntimeError("server cannot be restarted")
        self._listener = socket.create_server((self.bind, self.port), backlog=self._limit)
        try:
            self._listener.settimeout(0.2)
            self.port = self._listener.getsockname()[1]
            self._encoder.start()
            self._acceptor.start()
        except BaseException:
            self.close()
            raise
        return self

    __enter__ = start

    def __exit__(self, *exc):
        self.close()

    def flush(self, timeout=0.25):
        """Bounded shutdown aid after the final publish. Only waits for TCP writes."""
        if not math.isfinite(timeout) or timeout < 0:
            raise ValueError("invalid flush timeout")
        with self._changed:
            return self._changed.wait_for(
                lambda: not self._clients or (self._pending is None and
                    all(sent == self._generation for _, sent in self._clients.values())),
                timeout)

    def close(self):
        self._stop.set()
        if self._listener is not None:
            self._listener.close()
        with self._changed:
            self._pending = self._latest = None
            self._changed.notify_all()
            clients = list(self._clients.items())
        for conn, _ in clients:
            try:
                conn.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass  # May have disconnected already.
        for thread in (self._acceptor, self._encoder, *(t for _, (t, _) in clients)):
            if thread.is_alive():
                thread.join()

    def publish_input(self, frame, units_per_metre, revision=0):
        """Publish the same RgbdInput used by the mapper, including its capture clock."""
        if frame.jpeg is not None and frame.png is not None:
            self.publish(frame.frame_id, frame.timestamp_us, frame.jpeg, frame.png,
                         units_per_metre, revision)
        else:
            self.publish_arrays(frame.frame_id, frame.timestamp_us, frame.rgb, frame.depth,
                                units_per_metre, revision)

    def publish(self, frame_id, timestamp_us, rgb_jpeg: bytes, depth_png: bytes,
                units_per_metre: float, revision=0):
        """Publish original immutable bytes, without re-encoding either image."""
        number, stamp, rev, units = _metadata(frame_id, timestamp_us, revision, units_per_metre)
        if not isinstance(rgb_jpeg, bytes) or not isinstance(depth_png, bytes):
            raise TypeError("expected immutable JPEG and PNG bytes")
        _check_lengths(len(rgb_jpeg), len(depth_png))
        _check_images(rgb_jpeg, depth_png)
        self._offer(RgbdFrame(self.session, number, stamp, rev, rgb_jpeg, depth_png, units))

    def publish_arrays(self, frame_id, timestamp_us, rgb: np.ndarray, depth: np.ndarray,
                       units_per_metre: float, revision=0):
        """Copy aligned RGB uint8 and depth uint16 once. Encode on the worker."""
        meta = _metadata(frame_id, timestamp_us, revision, units_per_metre)
        if not isinstance(rgb, np.ndarray) or rgb.dtype != np.uint8 or rgb.ndim != 3 or rgb.shape[2] != 3:
            raise ValueError("expected RGB uint8[height,width,3]")
        if not isinstance(depth, np.ndarray) or depth.dtype != np.uint16 or depth.shape != rgb.shape[:2]:
            raise ValueError("expected aligned depth uint16[height,width]")
        _check_size(rgb.shape[1], rgb.shape[0])
        self._offer(_Arrays(*meta, rgb.copy(), depth.copy()))

    def _offer(self, pair):
        with self._changed:
            if self._stop.is_set():
                raise RuntimeError("preview server closed")
            self._offered += 1
            self._pending = pair
            self._changed.notify_all()

    def _pump(self):
        next_at = 0.0
        next_report = 0.0
        while not self._stop.is_set():
            with self._changed:
                self._changed.wait_for(lambda: self._stop.is_set()
                                        or isinstance(self._pending, RgbdFrame)
                                        or (self._pending is not None and self._clients))
            if self._stop.wait(max(0, next_at - time.perf_counter())):
                return
            with self._changed:
                pair = self._pending
            if pair is None:
                return
            started = time.perf_counter()
            next_at = started + self._period
            try:
                frame = pair.encode(self.session) if isinstance(pair, _Arrays) else pair
            except Exception:
                log.exception("RGB-D encoding failed for frame %d", pair.frame_id)
                self._failed += 1
                frame = None
            with self._changed:
                if self._pending is pair:
                    self._pending = None
                if self._stop.is_set():
                    return
                if frame is not None:
                    self._latest = frame
                    self._generation += 1
                self._changed.notify_all()
            if frame is not None and started >= next_report:
                next_report = started + 5.0
                log.info("video session=%s input=%d timestampUs=%d rev=%d offered=%d ready=%d "
                         "failed=%d mode=%s prepareMs=%.2f jpeg=%d png=%d",
                         self.session.hex, frame.frame_id, frame.timestamp_us, frame.revision,
                         self._offered, self._generation, self._failed,
                         "encode" if isinstance(pair, _Arrays) else "forward",
                         (time.perf_counter()-started)*1000, len(frame.rgb_jpeg), len(frame.depth_png))
            del pair, frame

    def _accept(self):
        while not self._stop.is_set():
            try:
                conn, _ = self._listener.accept()
            except TimeoutError:
                continue
            except OSError:
                if not self._stop.wait(0.2):
                    log.warning("preview accept failed", exc_info=True)
                continue
            with self._changed:
                if self._stop.is_set() or len(self._clients) >= self._limit:
                    conn.close()
                    continue
                # When a fresher pair is pending, wait for that encode instead
                # of flashing a cached image from before a long disconnect.
                cursor = self._generation if self._pending is not None else 0
                thread = threading.Thread(target=self._serve, args=(conn, cursor),
                                          name="gsv-send", daemon=True)
                self._clients[conn] = thread, 0
                thread.start()
                self.connected.set()
                self._changed.notify_all()

    def _serve(self, conn, last):
        pairs = skipped = sent = 0
        first_id = last_id = None
        try:
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            conn.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 128 * 1024)
            if self._preamble:
                conn.settimeout(self._timeout)
                conn.sendall(self._preamble)
            while not self._stop.is_set():
                with self._changed:
                    self._changed.wait_for(lambda: self._generation != last or self._stop.is_set(), 0.2)
                    generation, frame = self._generation, self._latest
                if self._stop.is_set() or select.select([conn], [], [], 0)[0]:
                    return  # One-way stream. Any input includes peer shutdown.
                if generation == last:
                    continue
                deadline = time.perf_counter() + self._timeout
                for chunk in frame.chunks():
                    view = memoryview(chunk)
                    for offset in range(0, len(view), 65536):
                        remaining = deadline - time.perf_counter()
                        if remaining <= 0:
                            raise TimeoutError("preview send deadline")
                        conn.settimeout(remaining)
                        conn.sendall(view[offset:offset + 65536])
                if last_id is not None:
                    skipped += generation - last - 1
                else:
                    first_id = frame.frame_id
                pairs += 1
                sent += HEADER.size + len(frame.rgb_jpeg) + len(frame.depth_png)
                last, last_id = generation, frame.frame_id
                del frame, chunk, view
                with self._changed:
                    self._clients[conn] = threading.current_thread(), last
                    self._changed.notify_all()
        except OSError as exc:
            if not self._stop.is_set():
                log.warning("video session=%s disconnected: %s", self.session.hex, exc)
        finally:
            conn.close()
            with self._changed:
                del self._clients[conn]
                if not self._clients:
                    self.connected.clear()
                self._changed.notify_all()
            log.info("video closed session=%s first=%s last=%s pairs=%d bytes=%d skippedReady=%d",
                     self.session.hex, first_id, last_id, pairs, sent, skipped)
