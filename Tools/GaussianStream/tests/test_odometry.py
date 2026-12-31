"""Run directly for single-thread tests. Set OFFICE0_INPUT to include frames 0–49."""
import os
from pathlib import Path
from time import perf_counter
import unittest

import numpy as np

if __package__:
    from app.odometry import RgbdOdometry
else:
    from app.odometry import RgbdOdometry

try:
    import cv2 as cv
except ImportError:
    cv = None


@unittest.skipIf(cv is None, "OpenCV is optional for dataset-pose users")
class OdometryTests(unittest.TestCase):
    intrinsics = (280., 280., 159.5, 119.5)

    def setUp(self):
        self.odom = RgbdOdometry(self.intrinsics)
        noise = np.random.default_rng(42).integers(0, 256, (240, 320, 3), np.uint8)
        self.texture = cv.GaussianBlur(noise, (3, 3), 0)

    def frame(self, x=0., y=0., z=0., roll=0., distance=2., units=1000.):
        """Render a textured plane for a known camera translation and Z rotation."""
        f, _, cx, cy = self.intrinsics
        warp = cv.getRotationMatrix2D((cx, cy), roll, distance / (distance - z))
        warp[:, 2] -= warp[:, :2] @ np.array([x, y]) * (f / distance)
        rgb = cv.warpAffine(self.texture, warp, (320, 240))
        depth = np.full(rgb.shape[:2], round((distance - z) * units), np.uint16)
        return rgb, depth, units

    def test_requires_valid_calibration_and_usable_first_frame(self):
        for invalid in [(0, 280, 160, 120), (280, 280, np.nan, 120)]:
            with self.assertRaises(ValueError):
                RgbdOdometry(invalid)
        rgb, depth, units = self.frame()
        for args in [(rgb, depth, 0), (rgb, depth, np.nan), (rgb, depth[:-1], units),
                     (rgb, depth.astype(np.float32), units), (np.zeros_like(rgb), depth, units),
                     (rgb, np.zeros_like(depth), units), (rgb, np.full_like(depth, 65535), units)]:
            self.assertIsNone(self.odom.track(*args))
        np.testing.assert_array_equal(self.odom.track(rgb, depth, units), np.eye(4))

    def test_camera_to_map_composition_and_scale(self):
        np.testing.assert_array_equal(self.odom.track(*self.frame()), np.eye(4))
        for x, y, z, roll in [(0.05, 0.02, 0, 0), (0.08, 0.03, 0.02, 3),
                              (0.04, -0.03, 0.02, 5)]:
            pose = self.odom.track(*self.frame(x, y, z, roll, units=6553.5))
            self.assertIsNotNone(pose, self.odom.status)
            expected = np.eye(4)
            expected[:3, 3] = x, y, z
            expected[:3, :3] = cv.Rodrigues(np.array([0., 0., np.deg2rad(roll)]))[0]
            np.testing.assert_allclose(pose, expected, atol=0.004)

    def test_failed_frames_leave_last_good_reference_intact(self):
        self.odom.track(*self.frame())
        rgb, depth, units = self.frame(x=0.05)
        pose = self.odom.track(rgb, depth, units)
        self.assertIsNotNone(pose, self.odom.status)
        # Camera buffers and the returned matrix belong to the caller.
        pose.fill(0)
        rgb.fill(0)
        depth.fill(0)
        rgb, depth, units = self.frame(x=0.07)
        for bad in [(rgb, np.full_like(depth, 3000), units), (rgb, depth, None),
                    (rgb, np.zeros_like(depth), units), (np.zeros_like(rgb), depth, units),
                    (rgb[::2, ::2], depth[::2, ::2], units)]:
            self.assertIsNone(self.odom.track(*bad))
            self.assertIn("lost", self.odom.status)
        recovered = self.odom.track(*self.frame(x=0.08))
        self.assertIsNotNone(recovered, self.odom.status)
        np.testing.assert_allclose(recovered[:3, 3], [0.08, 0, 0], atol=0.004)

    def test_conflicting_motion_and_missing_depth(self):
        self.odom.track(*self.frame())
        rgb, depth, units = self.frame(x=0.05, y=0.02)
        rgb[:, :80] = self.texture[:, :80]  # Independently moving foreground.
        depth[:30] = 0
        pose = self.odom.track(rgb, depth, units)
        self.assertIsNotNone(pose, self.odom.status)
        np.testing.assert_allclose(pose[:3, 3], [0.05, 0.02, 0], atol=0.005)

    def test_scattered_depth_holes(self):
        rng = np.random.default_rng(42)
        for i in range(5):
            rgb, depth, units = self.frame(x=0.02 * i)
            depth[rng.random(depth.shape) < 0.3] = 0
            pose = self.odom.track(rgb, depth, units)
            self.assertIsNotNone(pose, self.odom.status)
            np.testing.assert_allclose(pose[:3, 3], [0.02 * i, 0, 0], atol=0.005)

    def test_unrelated_view_then_duplicate(self):
        self.odom.track(*self.frame())
        frame = self.frame(x=0.03)
        pose = self.odom.track(*frame)
        self.assertIsNotNone(pose, self.odom.status)
        other = np.random.default_rng(123).integers(0, 256, self.texture.shape, np.uint8)
        self.assertIsNone(self.odom.track(cv.GaussianBlur(other, (3, 3), 0), *frame[1:]))
        repeated = self.odom.track(*frame)
        self.assertIsNotNone(repeated, self.odom.status)
        np.testing.assert_allclose(repeated, pose, atol=1e-4)

    def test_motion_limit_and_recovery(self):
        self.odom.track(*self.frame(distance=8))
        self.assertIsNone(self.odom.track(*self.frame(x=0.5, distance=8)))
        self.assertIn("motion", self.odom.status)
        pose = self.odom.track(*self.frame(x=0.05, distance=8))
        self.assertIsNotNone(pose, self.odom.status)
        np.testing.assert_allclose(pose[:3, 3], [0.05, 0, 0], atol=0.005)

    @unittest.skipUnless(os.environ.get("OFFICE0_INPUT"), "set OFFICE0_INPUT for Office0")
    def test_office0_first_50(self):
        root = Path(os.environ["OFFICE0_INPUT"])
        odom = RgbdOdometry((600., 600., 599.5, 339.5))

        def image(path):
            return cv.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv.IMREAD_UNCHANGED)

        poses, truth, times = [], [], []
        for i in range(50):
            bgr = image(root / "camera" / f"frame{i:06d}.jpg")
            rgb = cv.cvtColor(bgr, cv.COLOR_BGR2RGB)
            depth = image(root / "depth" / f"depth{i:06d}.png")
            start = perf_counter()
            pose = odom.track(rgb, depth, 6553.5)
            times.append((perf_counter() - start) * 1000)
            self.assertIsNotNone(pose, f"frame {i} {odom.status}")
            poses.append(pose)
            truth.append(np.loadtxt(root / "camera" / f"pose{i:06d}.txt").reshape(4, 4))

        def steps(path):
            return np.linalg.inv(path[:-1]) @ path[1:]

        def rmse(errors):
            mm = 1000 * np.linalg.norm(errors[:, :3, 3], axis=1)
            deg = np.degrees([np.linalg.norm(cv.Rodrigues(e[:3, :3])[0]) for e in errors])
            return np.sqrt(np.mean(mm ** 2)), np.sqrt(np.mean(deg ** 2))

        # Only fix the first camera as origin. No trajectory fit or scale correction.
        gt = np.linalg.inv(truth[0]) @ np.asarray(truth)
        absolute = np.linalg.inv(gt) @ poses
        relative = np.linalg.inv(steps(gt)) @ steps(np.asarray(poses))
        ate, angle = rmse(absolute)
        rpe, rangle = rmse(relative)
        p50, p95, p99 = np.percentile(times[1:], [50, 95, 99])
        print(f"\nOffice0 {len(poses)}/50, absolute RMSE {ate:.3f} mm / {angle:.4f} deg, "
              f"RPE(1) RMSE {rpe:.3f} mm / {rangle:.4f} deg, "
              f"track ms init {times[0]:.2f}, P50/P95/P99 {p50:.2f}/{p95:.2f}/{p99:.2f}")
        self.assertLess(ate, 30)
        self.assertLess(rpe, 5)
        self.assertLess(angle, 1)


if __name__ == "__main__":
    if cv is not None:
        cv.setNumThreads(1)
    unittest.main()
