"""Camera-side RGB-D uplink for an optional separate mapping host."""
from __future__ import annotations

import argparse
from contextlib import ExitStack
from io import BytesIO
import ipaddress
import logging
import math
import socket
import struct
import threading
import time
import uuid

import numpy as np
from PIL import Image

if __package__:
    from .frame_source import Calibration, RgbdInput, ReplicaSource
    from .rgbd_stream import RgbdServer, read_exact, read_frame
else:
    from frame_source import Calibration, RgbdInput, ReplicaSource
    from rgbd_stream import RgbdServer, read_exact, read_frame

# Camera uplink only: calibration once per connection, followed by GSV1 pairs.
CALIBRATION = struct.Struct("<4sII5d")
log = logging.getLogger("camera")


def _is_loopback_bind(bind):
    value = str(bind).strip().lower()
    if value in ("localhost", "ip6-localhost"):
        return True
    try:
        return ipaddress.ip_address(value.split("%", 1)[0]).is_loopback
    except ValueError:
        return False


def relay_server(calibration, bind, port, fps):
    c = calibration
    preamble = CALIBRATION.pack(b"GSC1", c.width, c.height, *c.intrinsics, c.units)
    return RgbdServer(uuid.uuid4(), bind, port, fps=fps, preamble=preamble)


class RemoteCamera:
    """Drain a moving camera continuously. Only the latest complete sample is queued."""
    def __init__(self, host, port, stop_event=None):
        self.address = (host, port)
        self.ready = threading.Condition()
        self.pending = self.failure = None
        self.closing = threading.Event()
        self.sock = None
        self.calibration = None
        self.reconnects = 0
        self.stop_event = stop_event

    def _cancelled(self):
        return self.closing.is_set() or (self.stop_event is not None and self.stop_event.is_set())

    def _wait_retry(self, seconds):
        if self.stop_event is not None:
            return self.stop_event.wait(seconds) or self.closing.is_set()
        return self.closing.wait(seconds)

    def _close_socket(self):
        sock = self.sock
        if sock is not None:
            try: sock.shutdown(socket.SHUT_RDWR)
            except OSError: pass
            try: sock.close()
            except OSError: pass

    def _connect(self):
        sock = socket.create_connection(self.address, timeout=3)
        self.sock = sock
        try:
            if self._cancelled():
                raise InterruptedError("camera closing")
            sock.settimeout(5)
            magic, w, h, fx, fy, cx, cy, units = CALIBRATION.unpack(read_exact(sock, CALIBRATION.size))
            if (magic != b"GSC1" or not all(math.isfinite(x) for x in (fx, fy, cx, cy, units))
                    or min(fx, fy, units) <= 0 or not 1 <= min(w,h) <= 1440 or max(w,h)>2560):
                raise ValueError("invalid upstream calibration")
            calibration = Calibration((fx,fy,cx,cy), units, w,h)
            if self.calibration is not None and calibration != self.calibration:
                raise ValueError("upstream calibration changed, restart mapping")
            self.calibration = calibration
        except BaseException:
            sock.close()
            raise

    def __enter__(self):
        failures = 0
        while not self._cancelled():
            try:
                self._connect()
                break
            except (EOFError, OSError) as exc:
                self._close_socket()
                if self._cancelled():
                    break
                failures += 1
                log.warning("camera initial retry=%d reason=%s", failures, exc)
                if self._wait_retry(min(2.0, .25 * 2 ** min(failures - 1, 3))):
                    break
        if self._cancelled():
            # __exit__ is never called when cancellation races __enter__.
            self._close_socket()
            raise InterruptedError("camera closing")
        self.thread = threading.Thread(target=self._receive, daemon=True, name="camera-input")
        try:
            self.thread.start()
        except BaseException:
            self.sock.close()
            raise
        return self

    def _receive(self):
        session, last, last_us = None, -1, -1
        failures = 0
        connect = False
        try:
            while not self.closing.is_set():
                try:
                    if connect:
                        self._connect()
                        self.reconnects += 1
                        connect = False
                    try:
                        frame = read_frame(self.sock)
                    except ValueError as exc:
                        # The next byte boundary is unknown after a damaged
                        # GSV1 packet. Reconnect before consuming another one.
                        # Calibration and identity failures stay terminal.
                        raise ConnectionError(f"invalid camera packet: {exc}") from exc
                except (EOFError, OSError) as exc:
                    self._close_socket()
                    if self.closing.is_set():
                        return
                    failures += 1
                    if failures > 3:
                        raise ConnectionError("camera reconnect attempts exhausted") from exc
                    log.warning("camera retry=%d last=%d reason=%s", failures, last, exc)
                    self.closing.wait(.25 * 2**(failures-1))
                    connect = True
                    continue
                if session is None:
                    session = frame.session
                    log.info("camera session=%s input=%d", session.hex, frame.frame_id)
                if session != frame.session or self.calibration.units != frame.units_per_metre:
                    raise ValueError("upstream camera changed, restart mapping")
                if frame.frame_id <= last:  # relay may resend its latest pair
                    continue
                if frame.timestamp_us <= last_us:
                    raise ValueError("upstream timestamp regressed, restart mapping")
                if failures:
                    log.info("camera recovered session=%s last=%d input=%d", session.hex, last, frame.frame_id)
                    failures = 0
                last, last_us = frame.frame_id, frame.timestamp_us
                with self.ready:
                    if self._cancelled():
                        return
                    self.pending = frame
                    self.ready.notify()
        except Exception as exc:
            self._close_socket()
            with self.ready:
                self.failure = exc
                self.ready.notify()

    def read(self):
        with self.ready:
            self.ready.wait_for(lambda: self.pending is not None or self.failure is not None or self.closing.is_set())
            if self._cancelled():
                raise InterruptedError("camera capture cancelled")
            if self.pending is None:
                raise ConnectionError(f"camera link stopped: {self.failure}") from self.failure
            frame, self.pending = self.pending, None
        with Image.open(BytesIO(frame.rgb_jpeg)) as color, Image.open(BytesIO(frame.depth_png)) as z:
            if color.size != (self.calibration.width, self.calibration.height):
                raise ValueError("upstream resolution changed")
            return RgbdInput(frame.frame_id, frame.timestamp_us, np.asarray(color.convert("RGB")),
                             np.asarray(z, dtype=np.uint16), jpeg=frame.rgb_jpeg, png=frame.depth_png)

    def cancel(self):
        """Interrupt a blocked mapper read before the outer context exits."""
        self.closing.set()
        with self.ready:
            self.pending = None
            self.ready.notify_all()
        self._close_socket()

    def __exit__(self, *exc):
        self.cancel()
        if getattr(self, "thread", None) is not None:
            self.thread.join(timeout=3.5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=47651)
    parser.add_argument("--serial")
    parser.add_argument("--warmup-seconds", type=float, default=.8, help="USB exposure settling time before frame 0")
    parser.add_argument("--device-clock-only", action="store_true", help="USB: reject SDK system_time pairs")
    parser.add_argument("--shape", nargs=2, type=int, default=(640,480))
    parser.add_argument("--fps", type=int, default=15)
    parser.add_argument("--rgbd-dir", help="use a Replica sequence for a hardware-free network demo")
    args = parser.parse_args()
    if not 1 <= args.fps <= 60:
        parser.error("--fps must be in [1, 60]")
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    if not _is_loopback_bind(args.bind):
        log.warning("plaintext TCP bind=%s. Use a trusted private network or VPN, not the public internet", args.bind)
    with ExitStack() as stack:
        if args.rgbd_dir:
            camera = ReplicaSource(args.rgbd_dir, Calibration(), dataset_pose=False)
        else:
            if __package__:
                from .realsense_source import RealSenseSource
            else:
                from realsense_source import RealSenseSource
            camera = stack.enter_context(RealSenseSource(*args.shape, fps=args.fps, serial=args.serial,
                                                         require_device_clock=args.device_clock_only,
                                                         warmup_seconds=args.warmup_seconds))
        c = camera.calibration
        # Capture is already paced by the device or playback clock. A second
        # same-rate clock would coalesce pairs even when the network is idle.
        server = stack.enter_context(relay_server(c, args.bind, args.port, 120))
        log.info("GSC1 listening %s:%d  %s", args.bind, server.port, c)
        if args.rgbd_dir:
            while not server.connected.wait(.2):
                pass
        while True:
            started = time.monotonic()
            try: frame = camera.read()
            except StopIteration:
                server.flush(.5)
                return
            server.publish_input(frame, c.units)
            if frame.jpeg is not None:
                time.sleep(max(0, 1/args.fps-(time.monotonic()-started)))
            if frame.frame_id % args.fps == 0:
                log.info("capture id=%d connected=%s", frame.frame_id, server.connected.is_set())


if __name__ == "__main__":
    try: main()
    except KeyboardInterrupt: pass
