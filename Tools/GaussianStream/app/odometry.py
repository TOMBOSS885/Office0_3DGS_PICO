"""Sparse frame-to-frame odometry for registered, rectified RGB-D images."""
from __future__ import annotations

import numpy as np


class RgbdOdometry:
    """Track in the first usable camera's frame (+X right, +Y down, +Z forward)."""

    _MIN_POINTS = 16
    _MAX_POINTS = 360
    _REFRESH_BELOW = 60
    _LK_WINDOW = (15, 15)
    _MAX_REPROJECTION_PX = 1.5
    _MAX_STEP_M = 0.35
    _MAX_STEP_RAD = np.deg2rad(25)

    def __init__(self, intrinsics):
        import cv2  # Dataset-pose users can import this module without OpenCV.

        self._cv = cv2
        fx, fy, cx, cy = map(float, intrinsics)
        if not np.isfinite([fx, fy, cx, cy]).all() or min(fx, fy) <= 0:
            raise ValueError("Expected finite (fx, fy, cx, cy) with positive focal lengths")
        self._K = np.array([[fx, 0, cx], [0, fy, cy], [0, 0, 1]])
        self._reference = None
        self.status = "waiting"

    def _lost(self, reason):
        self.status = f"lost: {reason}"
        return None

    def track(self, rgb, depth, units_per_metre) -> np.ndarray | None:
        """Return camera_to_map in metres or None. Never integrate a failed frame.

        Input is RGB uint8 and matching uint16 optical-axis depth (0.1–10 m,
        excluding 0 and 65535). The last accepted reference survives failures.
        Start a new instance for a new map.
        """
        if (not isinstance(rgb, np.ndarray) or rgb.dtype != np.uint8
                or not isinstance(depth, np.ndarray) or depth.dtype != np.uint16
                or depth.ndim != 2 or rgb.shape != (*depth.shape, 3)
                or min(depth.shape) < 8):
            return self._lost("invalid RGB-D")
        if self._reference is not None and depth.shape != self._reference[0].shape:
            return self._lost("resolution changed")
        try:
            units = float(units_per_metre)
        except (ValueError, TypeError, OverflowError):
            return self._lost("depth scale")
        if not np.isfinite(units) or units <= 0:
            return self._lost("depth scale")

        try:
            gray = self._cv.cvtColor(rgb, self._cv.COLOR_RGB2GRAY)
            if self._reference is None:
                uv, z = self._detect(gray, depth, units)
                if not self._supported(uv, gray.shape):
                    return self._lost("no RGB-D features")
                pose = np.eye(4)
                self.status = f"origin {len(uv)}"
            else:
                result = self._estimate(gray, depth, units)
                if result is None:
                    return None
                pose, uv, z = result
                # Reuse verified tracks while plentiful, avoiding a corner
                # detector pass over every frame.
                if len(uv) < self._REFRESH_BELOW:
                    fresh, fresh_z = self._detect(gray, depth, units)
                    if len(fresh) > len(uv) and self._supported(fresh, gray.shape):
                        uv, z = fresh, fresh_z
        except self._cv.error as exc:
            return self._lost(f"OpenCV {exc.code}")

        xy = (uv - self._K[:2, 2]) / self._K.diagonal()[:2]
        xyz = np.column_stack((xy * z[:, None], z))
        self._reference = gray, uv, xyz, pose
        return pose.copy()

    @classmethod
    def _supported(cls, uv, shape):
        if len(uv) < cls._MIN_POINTS:
            return False
        # Reject a single small patch or nearly collinear correspondences.
        normalized = uv / shape[::-1]
        return np.linalg.eigvalsh(np.cov(normalized.T))[0] >= 0.04 ** 2

    @staticmethod
    def _depth_at(uv, depth, units):
        """Sample only tracked pixels. Reject holes and mixed-depth edges."""
        z = np.zeros(len(uv))
        r = 3  # Check the neighbourhood, not just the centre of the LK patch.
        inside = ((uv >= r) & (uv < np.array(depth.shape[::-1]) - r - 1)).all(axis=1)
        u, v = np.rint(uv[inside]).astype(np.int32).T
        samples = depth[v[:, None] + [0, 0, 0, -r, r], u[:, None] + [0, -r, r, 0, 0]]
        # Require a measured centre and three neighbours. Ignore one missing
        # neighbour in the spread test without interpolating the point depth.
        missing = (samples == 0) | (samples == 65535)
        centre = samples[:, 0] / units
        samples = np.where(missing, samples[:, :1], samples)
        valid = (~missing[:, 0] & (missing.sum(axis=1) <= 1)
                 & (centre >= 0.1) & (centre <= 10)
                 & (np.ptp(samples, axis=1) / units < 0.03 + 0.03 * centre))
        z[inside] = np.where(valid, centre, 0)
        return z

    def _detect(self, gray, depth, units):
        points = self._cv.goodFeaturesToTrack(
            gray, self._MAX_POINTS, qualityLevel=0.01, minDistance=max(6, min(gray.shape) / 50))
        if points is None:
            return np.empty((0, 2), np.float32), np.empty(0)
        uv = points.reshape(-1, 2)
        z = self._depth_at(uv, depth, units)
        return uv[z > 0], z[z > 0]

    def _estimate(self, gray, depth, units):
        cv = self._cv
        previous, pixels, xyz, pose = self._reference
        uv, found, error = cv.calcOpticalFlowPyrLK(
            previous, gray, pixels, None, winSize=self._LK_WINDOW)
        z = self._depth_at(uv, depth, units)
        good = (found.ravel() != 0) & (error.ravel() < 25) & (z > 0)
        if good.sum() < self._MIN_POINTS:
            return self._lost("optical flow")
        uv, z, xyz = uv[good], z[good], xyz[good]
        back, found, _ = cv.calcOpticalFlowPyrLK(gray, previous, uv, None, winSize=self._LK_WINDOW)
        consistent = (found.ravel() != 0) & (np.linalg.norm(back - pixels[good], axis=1) < 1)
        uv, z, xyz = uv[consistent], z[consistent], xyz[consistent]
        if len(uv) < len(pixels) * 0.2 or not self._supported(uv, gray.shape):
            return self._lost("too few consistent tracks")

        ok, rvec, tvec, inliers = cv.solvePnPRansac(
            xyz, uv, self._K, None, iterationsCount=80,
            reprojectionError=self._MAX_REPROJECTION_PX, confidence=0.995)
        required = max(self._MIN_POINTS, len(uv) * 0.5)
        if not ok or inliers is None or len(inliers) < required:
            return self._lost("PnP consensus")

        # A low pixel error alone can hide a wrong pose on a planar surface.
        # Refit once if the joint depth/pixel check removed PnP inliers.
        for attempt in range(2):
            if not (np.linalg.norm(tvec) <= self._MAX_STEP_M
                    and np.linalg.norm(rvec) <= self._MAX_STEP_RAD):
                return self._lost("motion limit")
            rotation = cv.Rodrigues(rvec)[0]
            predicted = xyz @ rotation.T + tvec.ravel()
            projected = (predicted @ self._K.T)[:, :2] / predicted[:, 2:].clip(min=1e-6)
            reprojection = np.linalg.norm(projected - uv, axis=1)
            keep = ((reprojection <= self._MAX_REPROJECTION_PX)
                    & (np.abs(predicted[:, 2] - z) < 0.03 + 0.02 * z))
            if keep.sum() < required or not self._supported(uv[keep], gray.shape):
                return self._lost("RGB-D consensus")
            if attempt or keep[inliers].all():
                break
            rvec, tvec = cv.solvePnPRefineLM(xyz[keep], uv[keep], self._K, None, rvec, tvec)

        # PnP maps reference coordinates into the current camera. Invert that
        # motion before composing with the reference camera-to-map transform.
        current_to_previous = np.eye(4)
        current_to_previous[:3, :3] = rotation.T
        current_to_previous[:3, 3] = -rotation.T @ tvec.ravel()
        self.status = f"tracking {keep.sum()}/{len(uv)}"
        return pose @ current_to_previous, uv[keep], z[keep]
