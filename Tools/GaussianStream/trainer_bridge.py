"""Hooks for an external trainer already consuming the same RGB-D frames.

The training process owns capture and optimization. Call on_input just before
submitting a frame. Call publish or publish_live_map on its serial export
worker. Both use the same MapState, RgbdServer and TCP listeners as map_server.
This module does not start a GPU job, import a trainer or open model files.
"""
from __future__ import annotations

from collections import OrderedDict
import logging
import operator
import threading
import time

import numpy as np

if __package__:
    from .full_map import FullMapPublisher
    from .gaussian_stream import MapState
else:
    from full_map import FullMapPublisher
    from gaussian_stream import MapState

log = logging.getLogger("trainer")


def live_map_bytes(count, limit):
    """C++ LIVE_MAP pads XYZA to 1024 rows and SH2 attributes to 256."""
    n = operator.index(count)
    if not 1 <= n <= min(limit, 3_000_000):
        raise ValueError(f"LIVE_MAP points={n} exceeds limits or is empty")
    return ((n + 1023) // 1024 * 1024 * 16 +
            (n + 255) // 256 * 256 * 72)


LIVE_MAP_LAYOUT = "gpsslam-live-map-v1-cm2-sh2"


def unpack_live_map(count, data, limit, *, layout=LIVE_MAP_LAYOUT, covariance_unit="cm2"):
    """Convert the declared GPS-SLAM LIVE_MAP layout to GSP.

    The binary payload has no self-describing header. The caller must declare
    the contract so a different trainer cannot be silently scaled by this code.
    """
    if layout != LIVE_MAP_LAYOUT or covariance_unit != "cm2":
        raise ValueError(f"unsupported LIVE_MAP contract layout={layout} covariance_unit={covariance_unit}")
    expected = live_map_bytes(count, limit)
    if memoryview(data).nbytes != expected:
        raise ValueError(f"LIVE_MAP payload must contain {expected} bytes")
    centers = np.frombuffer(data, "<f4", 4*count).reshape(count,4)
    offset = (count + 1023) // 1024 * 1024 * 16
    packed = np.frombuffer(data, "<f2", 36*count, offset).reshape(count,36).copy()
    if packed[:,33:].any():
        raise ValueError("unexpected LIVE_MAP padding or attribute layout")
    # Keep temporary float32 arrays bounded even for a multi-million-point map.
    for start in range(0, count, 32768):
        rows = packed[start:start+32768]
        cov = rows[:,:6].astype(np.float32)
        scale2 = cov[:,[0,3,5]].max(axis=1)
        if not np.isfinite(cov).all() or (scale2 <= 0).any():
            raise ValueError("invalid or unrepresentable LIVE_MAP covariance")
        rows[:,:6] = cov / scale2[:,None]
        rows[:,34] = np.sqrt(scale2) * .01
    return centers, packed


class TrainerBridge:
    """One capture callback and one serial export worker per fresh session."""

    def __init__(self, state: MapState, video, calibration, *, cell_metres=.4, history=128):
        if video is not None and video.session != state.session:
            raise ValueError("map and RGB-D sessions must match")
        if not 1 <= history <= 65536:
            raise ValueError("invalid frame metadata history")
        self.state, self.video, self.calibration = state, video, calibration
        self.exporter = FullMapPublisher(state, cell_metres)
        self._lock = threading.Lock()
        self._pending = OrderedDict()
        self._history = history
        self._step = self._frame_id = self._timestamp = self._published = -1

    def on_input(self, step, frame):
        """Use the optimizer's step ID, independent of the sensor's frame ID."""
        step = operator.index(step)
        frame_id = operator.index(frame.frame_id)
        stamp = operator.index(frame.timestamp_us)
        h, w = self.calibration.height, self.calibration.width
        if (frame.rgb.shape != (h,w,3) or frame.depth.shape != (h,w)
                or frame.rgb.dtype != np.uint8 or frame.depth.dtype != np.uint16):
            raise ValueError("expected calibrated RGB8 and aligned Z16")
        with self._lock:
            if step <= self._step or frame_id <= self._frame_id or stamp <= self._timestamp:
                raise ValueError("duplicate or out-of-order trainer input")
            if max(frame_id, stamp) >= 2**64 - 1:
                raise ValueError("out-of-range trainer metadata")
            self._pending[step] = frame_id, stamp
            self._step, self._frame_id, self._timestamp = step, frame_id, stamp
            if len(self._pending) > self._history:
                self._pending.popitem(last=False)
        if self.video is not None:
            try:
                self.video.publish_input(frame, self.calibration.units, self.state.revision)
            except (ValueError, RuntimeError, OSError) as exc:
                log.warning("trainer preview input=%d %s", frame_id, exc)

    def publish(self, step, centers, packed):
        """Publish the complete output of pack_gaussians at a known step."""
        if step <= self._published:
            raise ValueError("duplicate or out-of-order trainer map")
        with self._lock:
            source = self._pending.get(step)
        if source is None:
            raise ValueError(f"unknown or expired trainer input step={step}")
        start = time.perf_counter()
        before = self.state.revision
        rev = self.exporter.publish(centers, packed, source=source)
        self._published = step
        log.info("trainer session=%s step=%d input=%d timestampUs=%d rev=%d "
                 "updated=%s points=%d exportMs=%.2f", self.state.session.hex, step,
                 *source, rev, rev != before, len(centers), (time.perf_counter()-start)*1000)
        return rev

    def publish_live_map(self, step, count, payload, *, layout=LIVE_MAP_LAYOUT, covariance_unit="cm2"):
        """Called after reading a complete LIVE_MAP step/count payload from stdout."""
        return self.publish(step, *unpack_live_map(count, payload, self.state.max_points,
                                                  layout=layout, covariance_unit=covariance_unit))
