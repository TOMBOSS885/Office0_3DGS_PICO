"""Fake SDK only. Run py -3.12 -B -m unittest -v test_realsense_source."""

import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch

import numpy as np

if __package__:
    from app import realsense_source as source
    from app.frame_source import Calibration, RgbdInput
else:
    from app import realsense_source as source
    from app.frame_source import Calibration, RgbdInput


def frames(color_ms, depth_ms=None, domain="hardware_clock"):
    color, depth, aligned = Mock(), Mock(), Mock()
    color.get_timestamp.return_value = color_ms
    depth.get_timestamp.return_value = color_ms if depth_ms is None else depth_ms
    color.get_frame_timestamp_domain.return_value = depth.get_frame_timestamp_domain.return_value = domain
    color.get_frame_number.return_value = 41
    depth.get_frame_number.return_value = aligned.get_frame_number.return_value = 18
    color.get_data.return_value = np.full((3, 4, 3), [221, 12, 3], np.uint8)
    depth.get_data.return_value = np.zeros((3, 4), np.uint16)
    aligned.get_data.return_value = np.full((3, 4), 4000, np.uint16)
    return SimpleNamespace(get_color_frame=lambda: color, get_depth_frame=lambda: depth,
                           aligned=SimpleNamespace(get_color_frame=lambda: color,
                                                   get_depth_frame=lambda: aligned))


class RealSenseTests(unittest.TestCase):
    def setUp(self):
        self.rs = rs = Mock()
        rs.timestamp_domain = SimpleNamespace(hardware_clock="hardware_clock", global_time="global_time",
                                             system_time="system_time")
        self.enterContext(patch.dict(sys.modules, pyrealsense2=rs))
        self.pipe = rs.pipeline.return_value
        profile = self.pipe.start.return_value
        video = profile.get_stream.return_value.as_video_stream_profile.return_value
        video.get_intrinsics.return_value = SimpleNamespace(
            width=4, height=3, fx=3.1, fy=3.2, ppx=1.5, ppy=1.0)
        self.sensor = profile.get_device.return_value.first_depth_sensor.return_value
        self.sensor.get_depth_scale.return_value = 0.00025
        rs.align.return_value.process.side_effect = lambda pair: pair.aligned
        self.camera = source.RealSenseSource(4, 3, warmup_seconds=0)

    def feed(self, *pairs):
        self.pipe.try_wait_for_frames.side_effect = [(True, p) for p in pairs] + [(False, None)]

    def test_device_config_calibration_alignment_and_owned_arrays(self):
        pair = frames(123.456, 124)
        self.feed(pair)
        with source.RealSenseSource(4, 3, 15, "1234", warmup_seconds=0) as camera:
            rs, config = self.rs, self.rs.config.return_value
            config.enable_device.assert_called_once_with("1234")
            config.enable_stream.assert_has_calls([
                call(rs.stream.color, 4, 3, rs.format.rgb8, 15),
                call(rs.stream.depth, 4, 3, rs.format.z16, 15)], any_order=True)
            self.pipe.start.assert_called_once_with(config)
            self.pipe.start.return_value.get_stream.assert_called_once_with(rs.stream.color)
            rs.align.assert_called_once_with(rs.stream.color)
            self.assertEqual(camera.calibration, Calibration((3.1, 3.2, 1.5, 1.0), 4000, 4, 3))
            with self.assertLogs(source.log, "INFO") as logs:
                result = camera.read()
            self.assertIn("hardware_clock", logs.output[0])
            rs.align.return_value.process.assert_called_once_with(pair)
        self.pipe.stop.assert_called_once()
        pair.get_color_frame().get_data().fill(0)
        pair.aligned.get_depth_frame().get_data().fill(0)
        self.assertIsInstance(result, RgbdInput)
        self.assertEqual((result.frame_id, result.timestamp_us, result.pose), (0, 123456, None))
        np.testing.assert_array_equal(result.rgb, np.full((3, 4, 3), [221, 12, 3], np.uint8), strict=True)
        np.testing.assert_array_equal(result.depth, np.full((3, 4), 4000, np.uint16), strict=True)

    def test_initial_frame_timeout_is_retried_until_deadline(self):
        pair = frames(123.456, 124)
        self.pipe.try_wait_for_frames.side_effect = [(False, None), (True, pair), (False, None)]
        with self.camera as camera:
            result = camera.read()
        self.assertEqual(result.frame_id, 0)
        self.assertEqual(self.pipe.try_wait_for_frames.call_count, 2)

    def test_skip_missing_mixed_clocks_skew_and_reused_depth(self):
        missing, mixed = frames(10), frames(20)
        missing.get_depth_frame = lambda: None
        mixed.get_depth_frame().get_frame_timestamp_domain.return_value = "global_time"
        self.feed(missing, mixed, frames(float("nan")), frames(50, 67), frames(100, 103),
                  frames(110, 103), frames(99, 104), frames(260, 245))
        with self.camera as camera:
            self.rs.config.return_value.enable_device.assert_not_called()
            first, second = camera.read(), camera.read()
        self.assertEqual((first.frame_id, first.timestamp_us), (0, 100000))
        self.assertEqual((second.frame_id, second.timestamp_us), (1, 260000))
        self.assertEqual(self.rs.align.return_value.process.call_count, 2)

    def test_reject_bad_alignment_and_pixel_formats(self):
        stale, short, wrong = frames(10), frames(50), frames(90)
        stale.aligned.get_depth_frame().get_frame_number.return_value = 17
        short.aligned.get_depth_frame().get_data.return_value = np.zeros((2, 4), np.uint16)
        wrong.get_color_frame().get_data.return_value = np.zeros((3, 4, 3), np.float32)
        self.feed(stale, short, wrong, frames(140))
        with self.camera as camera:
            frame = camera.read()
            self.assertEqual((frame.frame_id, frame.timestamp_us), (0, 140000))

    def test_global_time_uses_device_metadata_across_counter_wrap(self):
        pair = frames(1.7e12, domain="global_time")
        for frame, stamp in ((pair.get_color_frame(), 22000), (pair.get_depth_frame(), 21000)):
            frame.supports_frame_metadata.return_value = True
            frame.get_frame_metadata.return_value = stamp
        self.feed(frames((2**32 - 11000) / 1000), pair)
        with self.camera as camera:
            self.assertEqual(camera.read().timestamp_us, 2**32 - 11000)
            self.assertEqual(camera.read().timestamp_us, 2**32 + 22000)
        pair.get_color_frame().get_frame_metadata.assert_called_once_with(
            self.rs.frame_metadata_value.frame_timestamp)

    def test_system_time_pairs_use_sdk_timestamps_and_matching_counters(self):
        t = 1_700_000_000_000
        good = frames(t+100, t+106, domain="system_time")
        good.get_color_frame().get_frame_number.return_value = 44
        good.get_depth_frame().get_frame_number.return_value = 21
        good.aligned.get_depth_frame().get_frame_number.return_value = 21
        self.feed(frames(t, t+10, domain="system_time"), frames(t+30, domain="system_time"),
                  frames(t+60, t+85, domain="system_time"), frames(250), good)
        with self.camera as camera, self.assertLogs(source.log, "WARNING") as logs:
            first, second = camera.read(), camera.read()
        self.assertIn("system_time", logs.output[0])
        self.assertEqual((first.timestamp_us, second.timestamp_us), (t*1000, (t+100)*1000))
        self.assertEqual(self.rs.align.return_value.process.call_count, 2)

    def test_device_clock_only_and_recovery_after_timeout(self):
        pair = frames(1.7e12, domain="global_time")
        pair.get_color_frame().supports_frame_metadata.return_value = False
        pair.get_depth_frame().supports_frame_metadata.return_value = False
        invalid = frames(1.7e12, domain="global_time")
        for frame in (invalid.get_color_frame(), invalid.get_depth_frame()):
            frame.supports_frame_metadata.return_value = True
            frame.get_frame_metadata.return_value = -1
        queued = iter([
            (True, frames(1.7e12, domain="system_time")), (True, pair), (True, invalid)
        ])
        def wait_for_frames(_):
            try: return next(queued)
            except StopIteration: return False, None
        self.pipe.try_wait_for_frames.side_effect = wait_for_frames
        with source.RealSenseSource(4, 3, require_device_clock=True, warmup_seconds=0) as camera:
            with self.assertRaisesRegex(TimeoutError, "device timestamps"):
                camera.read()
            self.feed(frames(34))
            self.assertEqual(camera.read().frame_id, 0)

    def test_usb_warmup_does_not_consume_map_frame_ids(self):
        self.feed(frames(200), frames(600), frames(999), frames(1000), frames(1033))
        with source.RealSenseSource(4, 3) as camera, self.assertLogs(source.log, "INFO") as logs:
            first, second = camera.read(), camera.read()
        self.assertIn("warmupPairs=3", logs.output[-1])
        self.assertEqual((first.frame_id, first.timestamp_us), (0, 1000000))
        self.assertEqual((second.frame_id, second.timestamp_us), (1, 1033000))
        for value in (float("nan"), -1, 4):
            with self.assertRaises(ValueError):
                source.RealSenseSource(warmup_seconds=value)

    def test_bad_pairs_share_a_single_read_deadline(self):
        self.feed(frames(10, 30), frames(60, 40), frames(100))
        with self.camera as camera, patch.object(source, "time") as clock:
            clock.monotonic.side_effect = [1, 1, 5.75, 6]
            with self.assertRaisesRegex(TimeoutError, "skew"):
                camera.read()
        self.assertEqual(self.pipe.try_wait_for_frames.call_args_list, [call(250), call(250)])

    def test_stop_after_invalid_calibration_or_usb_error(self):
        self.sensor.get_depth_scale.return_value = 0
        with self.assertRaises(ValueError), self.camera:
            self.fail("invalid calibration")
        self.pipe.stop.assert_called_once()
        self.sensor.get_depth_scale.return_value = 0.001
        self.pipe.try_wait_for_frames.side_effect = RuntimeError("USB disconnected")
        with self.assertRaisesRegex(RuntimeError, "USB"), self.camera as camera:
            camera.read()
        self.assertEqual(self.pipe.stop.call_count, 2)
        with self.assertRaisesRegex(RuntimeError, "not open"):
            self.camera.read()


if __name__ == "__main__":
    unittest.main()
