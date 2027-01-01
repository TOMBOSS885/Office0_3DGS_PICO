"""Connect one RGB-D capture callback and a serial map exporter to GSP.

Use on_input(step, frame), then either publish(step, centers, packed) for
complete maps or publish_blocks(step, blocks) for stable-ID block updates.
An optimizer can refine the same source frame more than once.
"""
from __future__ import annotations

from collections import OrderedDict
import logging
import operator
import threading
import time

if __package__:
    from .frame_source import validate_input
    from .full_map import FullMapPublisher
    from .gaussian_stream import MapState, Tag
else:
    from frame_source import validate_input
    from full_map import FullMapPublisher
    from gaussian_stream import MapState, Tag

log = logging.getLogger("trainer")


class TrainerBridge:
    """One capture callback and one serial export worker per fresh session."""

    def __init__(self, state: MapState, video, calibration, *, cell_metres=.4, history=128):
        if video is not None and video.session != state.session:
            raise ValueError("map and RGB-D sessions must match")
        if not 1 <= history <= 65536:
            raise ValueError("invalid frame metadata history")
        self.state, self.video, self.calibration = state, video, calibration
        self._full = FullMapPublisher(state, cell_metres)
        self._mode = None
        self._lock = threading.Lock()
        self._pending = OrderedDict()
        self._history = history
        self._step = self._frame_id = self._timestamp = self._published = -1

    def on_input(self, step, frame):
        """Use the optimizer's step ID, independent of the sensor's frame ID."""
        step = operator.index(step)
        with self._lock:
            if step <= self._step:
                raise ValueError("duplicate or out-of-order trainer input")
            frame_id, stamp = validate_input(frame, self.calibration, self._frame_id, self._timestamp)
            self._pending[step] = frame_id, stamp
            self._step, self._frame_id, self._timestamp = step, frame_id, stamp
            if len(self._pending) > self._history:
                self._pending.popitem(last=False)
        if self.video is not None:
            try:
                self.video.publish_input(frame, self.calibration.units, self.state.revision)
            except (ValueError, RuntimeError, OSError) as exc:
                log.warning("trainer preview input=%d %s", frame_id, exc)

    def _source(self, step, mode):
        if self._mode is not None and self._mode != mode:
            raise ValueError("use one map update mode per session")
        if step < self._published:
            raise ValueError("out-of-order map source step")
        with self._lock:
            source = self._pending.get(operator.index(step))
        if source is None:
            raise ValueError(f"unknown or expired trainer input step={step}")
        return source

    def publish(self, step, centers, packed, *, tag=Tag.NORMAL):
        """Diff a complete map. Byte-identical exports retain the same revision."""
        source = self._source(step, "full")
        start = time.perf_counter()
        before = self.state.revision
        rev = self._full.publish(centers, packed, source=source, tag=tag)
        self._mode, self._published = "full", step
        log.info("trainer session=%s step=%d input=%d timestampUs=%d rev=%d "
                 "updated=%s points=%d exportMs=%.2f", self.state.session.hex, step,
                 *source, rev, rev != before, len(centers), (time.perf_counter()-start)*1000)
        return rev

    def publish_blocks(self, step, blocks, *, tag=Tag.NORMAL, base_revision=None):
        """First send all blocks. Then send replacements and Block.delete(id).

        Pass base_revision for edits computed asynchronously against an older map.
        """
        source = self._source(step, "blocks")
        if self.state.revision:
            rev = self.state.publish_delta(blocks, tag, base_revision=base_revision, source=source)
        else:
            rev = self.state.publish_snapshot(blocks, base_revision=base_revision, source=source)
        self._mode, self._published = "blocks", step
        log.info("trainer session=%s step=%d input=%d timestampUs=%d rev=%d",
                 self.state.session.hex, step, *source, rev)
        return rev
