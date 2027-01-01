"""Source contract: aligned RGB uint8 and optical-Z uint16, supplied pose optional."""
from __future__ import annotations

from dataclasses import dataclass
from io import BytesIO
import operator
from pathlib import Path
import time

import numpy as np
from PIL import Image

if __package__:
    from .gaussian_stream import Pose
else:
    from gaussian_stream import Pose

# In odometry mode the first optical frame defines the map. No gravity assumption.
IDENTITY = Pose((0, 1.6, 0), (0, 0, 1), (0, 1, 0), (0, 1.6, 0), (0, 0, 1))


@dataclass(frozen=True)
class Calibration:
    intrinsics: tuple = (600., 600., 599.5, 339.5)
    units: float = 6553.5
    width: int = 1200
    height: int = 680


@dataclass(frozen=True, slots=True)
class RgbdInput:
    frame_id: int
    timestamp_us: int
    rgb: np.ndarray
    depth: np.ndarray
    pose: np.ndarray | None = None
    jpeg: bytes | None = None
    png: bytes | None = None


def validate_input(frame: RgbdInput, calibration: Calibration, previous_id: int,
                   previous_stamp: int) -> tuple[int, int]:
    """Validate before odometry, publishing or updating any input counters."""
    h, w = calibration.height, calibration.width
    if (not isinstance(frame.rgb, np.ndarray) or not isinstance(frame.depth, np.ndarray)
            or frame.rgb.shape != (h, w, 3) or frame.depth.shape != (h, w)
            or frame.rgb.dtype != np.uint8 or frame.depth.dtype != np.uint16):
        raise ValueError(f"expected calibrated RGB8 and aligned Z16 at {w}x{h}")
    if any(isinstance(v, (bool, np.bool_)) for v in (frame.frame_id, frame.timestamp_us)):
        raise ValueError("invalid RGB-D frame number or timestamp")
    number, stamp = operator.index(frame.frame_id), operator.index(frame.timestamp_us)
    if number <= previous_id or stamp <= previous_stamp:
        raise ValueError("duplicate or out-of-order RGB-D frame number or timestamp")
    if max(number, stamp) >= 2**64 - 1:  # GSP2 reserves UINT64_MAX for unknown.
        raise ValueError("out-of-range RGB-D frame metadata")
    return number, stamp


class ReplicaSource:
    """Read one numbered RGB, depth and camera-to-world matrix at a time."""
    def __init__(self, path, calibration, start=0, frames=0, dataset_pose=True, *, level_first=False):
        self.path = Path(path)
        self.calibration = calibration
        if not (self.path / "camera").is_dir() or not (self.path / "depth").is_dir():
            raise ValueError(f"需要包含 camera 和 depth 的 RGB-D 目录，当前为 {path}")
        self.start = start
        # Discover frame names only. Do not pre-load photos or future poses.
        files = (self.path / "camera").glob("frame[0-9][0-9][0-9][0-9][0-9][0-9].jpg")
        last = max((int(p.stem[5:]) for p in files), default=-1)
        self.stop = last + 1 if not frames else min(last + 1, start + frames)
        if self.stop <= start:
            raise ValueError("没有可用的彩色图像")
        self.total = self.stop - self.start
        self.dataset_pose = dataset_pose
        self.index = start
        self.placement = IDENTITY
        # A tracker works in the first optical frame. Optional gravity alignment
        # affects only the viewer's fixed transform, never the training inputs.
        if not dataset_pose and not (level_first and (self.path / "camera" / f"pose{start:06d}.txt").is_file()):
            return
        first = self.pose(start)
        self.origin = first[:3, 3].copy()
        # Replica uses Z up. Level the first camera without discarding pitch.
        f = first[:3, 2].copy()
        f[2] = 0
        if np.linalg.norm(f) < 1e-6:
            raise ValueError("第一帧水平朝向无效")
        f /= np.linalg.norm(f)
        self.basis = np.array([[f[1], -f[0], 0], [0, 0, -1], f], np.float32)
        look = self.basis @ first[:3, 2]
        look[1] *= -1
        if not dataset_pose:
            flip = np.diag([1., -1., 1.])
            rotation = flip @ self.basis @ first[:3, :3] @ flip
            self.placement = Pose(IDENTITY.translation, rotation[:, 2], rotation[:, 1], IDENTITY.eye, look)
        else:
            self.placement = Pose(IDENTITY.translation, IDENTITY.forward, IDENTITY.up, IDENTITY.eye, look)

    def pose(self, i):
        path = self.path / "camera" / f"pose{i:06d}.txt"
        if path.stat().st_size > 8192:
            raise ValueError(f"位姿文件过大 {i}")
        mat = np.loadtxt(path, dtype=np.float32).reshape(4,4)
        r = mat[:3, :3]
        if (not np.isfinite(mat).all() or not np.allclose(mat[3], [0,0,0,1], atol=1e-5)
                or np.linalg.det(r) < .99 or not np.allclose(r.T @ r, np.eye(3), atol=1e-3)):
            raise ValueError(f"无效的相机位姿 {i}")
        return mat

    def read(self):
        if self.index >= self.stop:
            raise StopIteration
        i = self.index
        mat = None
        if self.dataset_pose:
            mat = self.pose(i)
            mat[:3, 3] = self.basis @ (mat[:3, 3] - self.origin)
            mat[:3, :3] = self.basis @ mat[:3, :3]
        c = self.calibration
        def image(folder, name, fmt):
            path = self.path / folder / name
            if not 0 < path.stat().st_size <= 12 << 20:
                raise ValueError(f"图像大小异常 {name}")
            data = path.read_bytes()
            with Image.open(BytesIO(data), formats=[fmt]) as im:
                if im.size != (c.width, c.height):
                    raise ValueError(f"尺寸与相机标定不符 {name} {im.size}")
                if fmt == "PNG" and (data[24:26] != b"\x10\x00" or im.mode not in ("I;16","I;16B","I")):
                    raise ValueError(f"需要 16 位单通道深度图 {name}")
                array = np.asarray(im.convert("RGB")) if fmt == "JPEG" else np.asarray(im, dtype=np.uint16)
            return data, array
        jpg, rgb = image("camera", f"frame{i:06d}.jpg", "JPEG")
        png, depth = image("depth", f"depth{i:06d}.png", "PNG")
        self.index += 1
        return RgbdInput(i, time.monotonic_ns() // 1000, rgb, depth, mat, jpg, png)
