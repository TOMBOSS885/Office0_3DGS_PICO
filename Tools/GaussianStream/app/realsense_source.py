"""USB RealSense D4xx RGB-D capture, with raw Z16 aligned to the RGB grid."""

from __future__ import annotations

import logging
import math
import threading
import time

import numpy as np

if __package__:
    from .frame_source import Calibration, RgbdInput
else:
    from frame_source import Calibration, RgbdInput


log = logging.getLogger(__name__)
_TIMEOUT_S = 5


def _frame_us(rs, frame, domain):
    # D4xx hardware timestamps come from the UVC frame timestamp. When the
    # SDK converts to global time, take that same counter directly from metadata.
    if domain in (rs.timestamp_domain.hardware_clock, rs.timestamp_domain.system_time):
        ms = frame.get_timestamp()
        if math.isfinite(ms) and 0 <= ms < 2**64 / 1000:
            return round(ms * 1000)
    elif domain == rs.timestamp_domain.global_time:
        key = rs.frame_metadata_value.frame_timestamp
        if frame.supports_frame_metadata(key):
            stamp = frame.get_frame_metadata(key)
            if 0 <= stamp < 2**32:
                return stamp
    return None


def _unwrap_us(stamp, reference):
    # The D4xx microsecond counter wraps every 2**32 us. Use the nearest epoch.
    return reference + (stamp - reference + 2**31) % 2**32 - 2**31


class RealSenseSource:
    """One reader. IDs count accepted pairs, timestamp_us follows color capture."""

    def __init__(self, width=640, height=480, fps=30, serial=None, *,
                 require_device_clock=False, warmup_seconds=.8):
        if any(type(n) is not int or n <= 0 for n in (width, height, fps)):
            raise ValueError("width, height and fps must be positive integers")
        self.width, self.height, self.fps = width, height, fps
        self.serial = serial
        if not 0 <= warmup_seconds <= 3:
            raise ValueError("warmup_seconds must be in [0, 3]")
        self._warmup_us = round(warmup_seconds * 1_000_000)
        self.require_device_clock = require_device_clock
        self._pipeline = None
        self._cancel = threading.Event()

    def __enter__(self) -> RealSenseSource:
        if self._pipeline is not None:
            raise RuntimeError("RealSense source is already open")
        import pyrealsense2 as rs

        config = rs.config()
        if self.serial is not None:
            config.enable_device(self.serial)
        config.enable_stream(rs.stream.color, self.width, self.height, rs.format.rgb8, self.fps)
        config.enable_stream(rs.stream.depth, self.width, self.height, rs.format.z16, self.fps)
        pipeline = rs.pipeline()
        profile = pipeline.start(config)
        try:
            color = profile.get_stream(rs.stream.color).as_video_stream_profile()
            k = color.get_intrinsics()
            intrinsics = (k.fx, k.fy, k.ppx, k.ppy)
            scale = profile.get_device().first_depth_sensor().get_depth_scale()
            if ((k.width, k.height) != (self.width, self.height)
                    or not all(map(math.isfinite, intrinsics)) or min(k.fx, k.fy) <= 0
                    or not math.isfinite(scale) or scale <= 0):
                raise ValueError("Invalid RealSense color intrinsics or depth scale")
            self.calibration = Calibration(intrinsics=intrinsics, units=1 / scale,
                                           width=k.width, height=k.height)
            self._align = rs.align(rs.stream.color)
        except BaseException:
            pipeline.stop()
            raise
        self._rs, self._pipeline = rs, pipeline
        self._cancel.clear()
        self._next_id = 0
        self._last_pair = None
        self._last_numbers = None
        self._domain = None
        self._warmup_start = None
        self._priming = 0
        return self

    def __exit__(self, *exc):
        self.cancel()
        pipeline, self._pipeline = self._pipeline, None
        self._align = None
        if pipeline is not None:
            pipeline.stop()

    def cancel(self):
        """Make a blocked frame read return before pipeline teardown."""
        self._cancel.set()

    def read(self) -> RgbdInput:
        """Wait up to five seconds in total, with cancelable 250 ms slices."""
        if self._pipeline is None:
            raise RuntimeError("RealSense source is not open")
        deadline = time.monotonic() + _TIMEOUT_S
        reason = "no frameset"
        while (remaining := deadline - time.monotonic()) > 0 and not self._cancel.is_set():
            ok, frames = self._pipeline.try_wait_for_frames(math.ceil(min(remaining, .25) * 1000))
            if not ok:
                continue
            color, depth = frames.get_color_frame(), frames.get_depth_frame()
            if not color or not depth:
                reason = "incomplete frameset"
                continue
            domain = color.get_frame_timestamp_domain()
            if domain != depth.get_frame_timestamp_domain():
                reason = "different RGB and depth clock domains"
                continue
            # Some Windows UVC drivers supply only SDK system-clock frame
            # timestamps. Compare the original pair in that domain. Do not
            # synthesize capture times from when this process read the images.
            system_time = domain == self._rs.timestamp_domain.system_time
            if system_time and self.require_device_clock:
                reason = "device timestamps required, only SDK system_time available"
                continue
            if self._domain is not None and system_time != (self._domain == self._rs.timestamp_domain.system_time):
                reason = "RGB-D clock changed, restart camera session"
                continue
            rgb_us = _frame_us(self._rs, color, domain)
            depth_us = _frame_us(self._rs, depth, domain)
            if rgb_us is None or depth_us is None:
                reason = f"no device timestamps ({domain}), check UVC metadata"
                continue
            if not system_time:
                if self._last_pair is not None:
                    rgb_us = _unwrap_us(rgb_us, self._last_pair[0])
                depth_us = _unwrap_us(depth_us, rgb_us)
            if abs(rgb_us - depth_us) * self.fps > 500_000:
                reason = f"RGB-depth skew {abs(rgb_us - depth_us)} us exceeds half a frame"
                continue
            if self._last_pair and (rgb_us <= self._last_pair[0] or depth_us <= self._last_pair[1]):
                reason = "repeated or out-of-order frame"
                continue

            # Stream counters are independent. Compare each to its own input.
            numbers = color.get_frame_number(), depth.get_frame_number()
            if system_time and self._last_numbers and any(a <= b for a,b in zip(numbers, self._last_numbers)):
                reason = "repeated or out-of-order SDK frame number"
                continue
            aligned = self._align.process(frames)
            rgb_frame, z_frame = aligned.get_color_frame(), aligned.get_depth_frame()
            if (not rgb_frame or not z_frame
                    or rgb_frame.get_frame_number() != color.get_frame_number()
                    or z_frame.get_frame_number() != depth.get_frame_number()):
                reason = "missing or mismatched aligned frame"
                continue
            rgb, z = np.asarray(rgb_frame.get_data()), np.asarray(z_frame.get_data())
            if (rgb.dtype != np.uint8 or rgb.shape != (self.height, self.width, 3)
                    or z.dtype != np.uint16 or z.shape != (self.height, self.width)):
                reason = "aligned frames do not match RGB8/Z16 calibration"
                continue

            if self._domain != domain:
                if system_time:
                    log.warning("RealSense SDK system_time, no hardware sync guarantee, "
                                "max pair skew %.1f us", 500_000 / self.fps)
                else:
                    log.info("RealSense color device clock (SDK %s), max pair skew %.1f us",
                             domain, 500_000 / self.fps)
                self._domain = domain
            self._last_pair = rgb_us, depth_us
            self._last_numbers = numbers
            # Auto-exposure can change by several stops as the USB stream
            # starts. Do not anchor the map or the optical flow to a dark
            # transient. Use sensor elapsed time, not the mapping/preview FPS.
            if self._next_id == 0 and self._warmup_us:
                if self._warmup_start is None:
                    self._warmup_start = rgb_us
                elapsed = rgb_us - self._warmup_start
                if elapsed < self._warmup_us:
                    self._priming += 1
                    reason = "waiting for exposure warmup"
                    continue
                log.info("RealSense ready warmupPairs=%d elapsedMs=%.1f pairSkewMs=%.2f",
                         self._priming, elapsed/1000, abs(rgb_us-depth_us)/1000)
            # Never keep SDK frame buffers alive in the downstream queue.
            result = RgbdInput(frame_id=self._next_id, timestamp_us=rgb_us,
                               rgb=rgb.copy(), depth=z.copy())
            self._next_id += 1
            return result
        if self._cancel.is_set():
            raise InterruptedError("RealSense source cancelled")
        raise TimeoutError(f"RealSense RGB-D read timed out after {_TIMEOUT_S}s: {reason}")
