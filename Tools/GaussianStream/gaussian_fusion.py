"""Online RGB-D surfels for GSP2 and GSP1. NumPy only, single producer.

Input and output axes are right, down, forward. Depth is optical Z, in
units_per_metre. The caller supplies the metric camera-to-map transform.
Call integrate for each aligned frame, then flush at the publication rate.
Publish the first nonempty batch as a snapshot and subsequent batches as
deltas. Keep the returned immutable blocks until publication succeeds.
"""

from __future__ import annotations

from dataclasses import dataclass
import math

import numpy as np

if __package__:
    from .gaussian_stream import Block, MAX_BLOCKS
else:
    from gaussian_stream import Block, MAX_BLOCKS


# Each spatial block is a 16^3 grid. Only occupied slots are stored.
_VOLUME = 16**3
_BIAS = 1 << 20  # 21 signed bits per voxel coordinate
_SH0 = 0.28209479177387814
_MAX_WEIGHT = 32  # Keep adapting to revisits, even after long stationary runs.


@dataclass(slots=True)
class _Tile:
    id: int
    slots: np.ndarray  # uint16 local voxel indices, in insertion order
    rows: np.ndarray   # int32 offsets into the global running means


def _positive_integer(value, name):
    if (isinstance(value, (bool, np.bool_)) or not isinstance(value, (int, np.integer))
            or value < 1):
        raise ValueError(f"{name} must be a positive integer")
    return int(value)


def _observe(rgb, depth, pose, units, intrinsics, stride, voxel, phase):
    """Sample a five-pixel cross. Never difference through a hole or a step."""
    h, w = depth.shape
    if min(h, w) < 3:
        return None
    fx, fy, cx, cy = intrinsics
    # Interleave a 3x3 set of sampling grids, including when the robot stops.
    # Repeating the same sparse lattice would leave gaps as footprints shrink.
    def offset(cell, size):
        middle = max(1, stride // 2)
        first = 1 + (middle - 1 + cell * stride // 3) % stride
        return min(first, (size - 1) // 2)

    u0 = offset(phase % 3, w)
    v0 = offset((phase + phase // 3) % 3, h)

    def sample(dx, dy):
        return depth[v0+dy:h-1+dy:stride, u0+dx:w-1+dx:stride].astype(np.float32)

    z = sample(0, 0)
    left, right = sample(-1, 0), sample(1, 0)
    up, down = sample(0, -1), sample(0, 1)
    valid = (z > 0) & (z < 65535)
    tolerance = np.maximum(0.005 * units, 0.015 * z)
    for other in (left, right, up, down):
        valid &= (other > 0) & (other < 65535) & (np.abs(other - z) <= tolerance)
    i, j = np.nonzero(valid)
    if not len(i):
        return None

    u, v = u0 + stride * j, v0 + stride * i
    x = (u.astype(np.float32) - cx) / fx
    y = (v.astype(np.float32) - cy) / fy
    z = z[i, j] / units
    xyz = np.column_stack((x*z, y*z, z))

    # Cross product of the two deprojected central differences, divided
    # by (right+left)*(down+up)/(fx*fy). Includes the off-axis Z term.
    gx = ((right - left) / np.maximum(1, right + left))[i, j] * fx
    gy = ((down - up) / np.maximum(1, down + up))[i, j] * fy
    normals = np.column_stack((-gx, -gy, 1 + x*gx + y*gy))
    rotation = pose[:3, :3]
    xyz = xyz @ rotation.T + pose[:3, 3]
    normals = normals @ rotation.T
    normals /= np.linalg.norm(normals, axis=1, keepdims=True)

    # Cover the sparse first view but bound the footprint on distant surfaces.
    radius = np.clip(0.65 * stride * z / math.sqrt(fx * fy), 0.65 * voxel, 1.75 * voxel)
    return np.column_stack((xyz, rgb[v, u], normals, radius))


def _group(samples, voxel):
    """One vote per voxel per frame, even when many pixels hit a near surface."""
    grid = np.floor(samples[:, :3] / voxel)
    if not ((grid >= -_BIAS) & (grid < _BIAS)).all():
        raise ValueError("point outside supported voxel coordinate range")
    x, y, z = (grid.astype(np.int64) + _BIAS).T
    # 3 x 17 bits of block address followed by 3 x 4 local bits. Sorting
    # groups both levels in a single pass, including negative map positions.
    tiles = ((x >> 4) << 34) | ((y >> 4) << 17) | (z >> 4)
    keys = (tiles << 12) | ((x & 15) << 8) | ((y & 15) << 4) | (z & 15)
    order = np.argsort(keys)
    keys = keys[order]
    samples = samples[order]
    starts = np.r_[0, np.flatnonzero(keys[1:] != keys[:-1]) + 1]
    if len(starts) != len(keys):
        sizes = np.diff(np.append(starts, len(keys)))
        samples = np.add.reduceat(samples, starts, axis=0) / sizes[:, None].astype(np.float32)
        normal = samples[:, 6:9]
        normal /= np.maximum(1e-8, np.linalg.norm(normal, axis=1, keepdims=True))
        keys = keys[starts]
    return keys >> 12, (keys & (_VOLUME - 1)).astype(np.uint16), samples


def _pack(values):
    """C = r^2 (I - (1 - thickness^2) n n^T), packed as in gaussian_stream."""
    centers = np.empty((len(values), 4), "<f4")
    centers[:, :3] = values[:, :3]
    centers[:, 3] = 0.92
    # This mapper only estimates the constant color. Encode that profile
    # directly, leaving trained SH coefficients to external mappers.
    packed = np.empty((len(values), 10), "<f2")
    x, y, z = values[:, 6:9].T
    a = 1.0 - 0.18**2
    cov = np.column_stack((1-a*x*x, -a*x*y, -a*x*z, 1-a*y*y, -a*y*z, 1-a*z*z))
    unit2 = np.maximum(np.maximum(cov[:, 0], cov[:, 3]), cov[:, 5])
    packed[:, :6] = cov / unit2[:, None]
    packed[:, 9] = values[:, 9] * np.sqrt(unit2)
    packed[:, 6:9] = (values[:, 3:6] / 255.0 - 0.5) / _SH0
    return centers, packed


class GaussianFusion:
    """Bounded voxel map with no frame history or per-point Python objects.

    At capacity the persistent arrays use 88 bytes per point, including
    the last flushed means and sparse tile indices. There is also one
    dictionary entry and two small arrays per occupied 16^3 tile. During
    growth the old buffers coexist briefly with their replacements.
    """

    def __init__(self, intrinsics=(600, 600, 599.5, 339.5), voxel_size=0.02,
                 stride=9, max_points=1_000_000):
        self.intrinsics = tuple(map(float, intrinsics))
        if (len(self.intrinsics) != 4 or not all(map(math.isfinite, self.intrinsics))
                or min(self.intrinsics[:2]) <= 0):
            raise ValueError("expected finite (fx, fy, cx, cy) with positive focal lengths")
        self.voxel_size = float(voxel_size)
        if not 1e-6 <= self.voxel_size <= 1e4:
            raise ValueError("voxel_size must be in [1e-6, 1e4] metres")
        self.stride = _positive_integer(stride, "stride")
        self.max_points = _positive_integer(max_points, "max_points")
        if self.max_points > 2**31 - 1:
            raise ValueError("max_points exceeds the int32 row range")

        self._count = 0
        self._phase = 0
        self._tiles = {}
        self._dirty = {}
        # xyz, RGB (0..255), unit normal and tangential sigma, plus one weight.
        # Grow on demand so starting a short session does not reserve a full map.
        self._values = np.empty((0, 10), np.float32)
        self._sent = np.empty_like(self._values)
        self._weight = np.empty(0, np.uint8)
        self._changed = np.empty(0, np.bool_)

    @property
    def count(self):
        return self._count

    def _reserve(self, size):
        if size <= len(self._values):
            return
        capacity = min(self.max_points, max(16384, size, 2 * len(self._values)))
        values = np.empty((capacity, 10), np.float32)
        sent = np.empty_like(values)
        weight = np.empty(capacity, np.uint8)
        changed = np.empty(capacity, np.bool_)
        n = self.count
        values[:n], sent[:n] = self._values[:n], self._sent[:n]
        weight[:n], changed[:n] = self._weight[:n], self._changed[:n]
        self._values, self._sent = values, sent
        self._weight, self._changed = weight, changed

    def integrate(self, rgb, depth, camera_to_map, units_per_metre) -> bool:
        """Return False for no usable depth. A limit error rejects the whole frame."""
        if (not isinstance(depth, np.ndarray) or not isinstance(rgb, np.ndarray)
                or depth.ndim != 2 or depth.dtype != np.uint16 or rgb.dtype != np.uint8
                or rgb.shape != depth.shape + (3,)):
            raise ValueError("expected aligned uint8 RGB[H,W,3] and uint16 depth[H,W]")
        if (isinstance(units_per_metre, (bool, np.bool_))
                or not math.isfinite(units_per_metre) or units_per_metre <= 0):
            raise ValueError("units_per_metre must be positive and finite")
        pose = np.asarray(camera_to_map, dtype=np.float32)
        r = pose[:3, :3] if pose.shape == (4, 4) else None
        if (r is None or not np.isfinite(pose).all()
                or not np.allclose(pose[3], (0, 0, 0, 1), atol=1e-5)
                or not np.allclose(r.T @ r, np.eye(3), atol=1e-3) or np.linalg.det(r) < 0):
            raise ValueError("camera_to_map must be a finite rigid 4x4 c2w transform")
        samples = _observe(rgb, depth, pose, float(units_per_metre), self.intrinsics,
                           self.stride, self.voxel_size, self._phase)
        if samples is None:
            self._phase = (self._phase + 1) % 9
            return False

        keys, slots, obs = _group(samples, self.voxel_size)
        starts = np.r_[0, np.flatnonzero(keys[1:] != keys[:-1]) + 1]
        stops = np.append(starts[1:], len(keys))
        codes = keys[starts].tolist()
        tiles = [self._tiles.get(code) for code in codes]
        ntiles = len(self._tiles) + tiles.count(None)
        if ntiles > MAX_BLOCKS:
            raise OverflowError(f"GSP1 block limit {MAX_BLOCKS} exceeded ({ntiles}), "
                                "frame rejected, previous map retained")

        # Reuse a single dense lookup grid across the touched sparse tiles.
        rows = np.full(len(keys), -1, np.int32)
        lookup = np.full(_VOLUME, -1, np.int32)
        for tile, start, stop in zip(tiles, starts, stops):
            if tile is not None:
                lookup[tile.slots] = tile.rows
                rows[start:stop] = lookup[slots[start:stop]]
                lookup[tile.slots] = -1
        new = rows < 0
        total = self.count + int(np.count_nonzero(new))
        if total > self.max_points:
            raise OverflowError(f"max_points={self.max_points} exceeded ({total} required), "
                                "frame rejected, previous map retained")
        self._reserve(total)
        rows[new] = np.arange(self.count, total, dtype=np.int32)

        # Stage all additions before mutating live tiles. IDs increase on first
        # appearance and existing slots never move within a replacement block.
        additions = {}
        next_id = len(self._tiles)
        for k in np.flatnonzero(np.logical_or.reduceat(new, starts)):
            s = slice(starts[k], stops[k])
            take = new[s]
            local, indices = slots[s][take], rows[s][take]
            tile = tiles[k]
            if tile is None:
                updated = _Tile(next_id, local, indices)
                next_id += 1
            else:
                updated = _Tile(tile.id, np.concatenate((tile.slots, local)),
                                np.concatenate((tile.rows, indices)))
            additions[codes[k]] = tiles[k] = updated

        # Fuse all common voxels in one batch. Opposite normal signs describe
        # the same tangent plane. Compare against the last flushed state
        # so repeated sub-threshold shifts eventually produce a replacement.
        old = ~new
        idx = rows[old]
        prev = self._values[idx]
        seen = self._sent[idx]
        update = obs[old]
        flip = np.einsum("ij,ij->i", prev[:, 6:9], update[:, 6:9]) < 0
        update[flip, 6:9] *= -1
        weights = np.minimum(self._weight[idx] + 1, _MAX_WEIGHT)
        if self.stride >= 3:
            # Sparse first views need the full footprint. As interleaved views
            # fill in, combine inverse areas until adjacent voxels just overlap.
            r0, r1 = prev[:, 9], update[:, 9]
            radius = np.maximum(0.61 * self.voxel_size, r0*r1 / np.hypot(r0, r1))
        update = prev + (update - prev) / weights[:, None]
        if self.stride >= 3:
            update[:, 9] = radius
        normal = update[:, 6:9]
        normal /= np.linalg.norm(normal, axis=1, keepdims=True)
        obs[old] = update
        diff = np.abs(update - seen)
        changed = new.copy()
        changed[old] = ((diff[:, :3].max(axis=1) > 0.075 * self.voxel_size)
                        | (diff[:, 3:6].max(axis=1) > 1.5)
                        | (diff[:, 6:9].max(axis=1) > 0.07)
                        | (diff[:, 9] > 0.075 * self.voxel_size))
        touched = np.flatnonzero(np.logical_or.reduceat(changed, starts))
        dirty = {tiles[k].id: tiles[k] for k in touched}

        # Allocate the new indexes before committing any observation. The
        # shallow copies share the buffers of every unmodified tile.
        tile_index = self._tiles | additions if additions else self._tiles
        dirty_index = self._dirty | dirty if dirty else self._dirty
        # No finite observation can cancel a new voxel before its first flush.
        self._sent[self.count:total] = np.inf
        self._values[rows] = obs
        self._changed[rows] = changed
        self._weight[self.count:total] = 1
        self._weight[idx] = weights
        self._tiles, self._dirty, self._count = tile_index, dirty_index, total
        self._phase = (self._phase + 1) % 9
        return True

    def flush(self) -> list[Block]:
        """Return full replacements for dirty tiles. A failed pack is retryable."""
        blocks = []
        # A change in one frame may have been undone before this batch closed.
        tiles = [tile for _, tile in sorted(self._dirty.items()) if self._changed[tile.rows].any()]
        start = 0
        while start < len(tiles):
            end, n = start, 0
            while end < len(tiles) and n < 16384:
                n += len(tiles[end].rows)
                end += 1
            rows = np.concatenate([t.rows for t in tiles[start:end]])
            centers, packed = _pack(self._values[rows])
            offset = 0
            for tile in tiles[start:end]:
                stop = offset + len(tile.rows)
                blocks.append(Block(tile.id, centers[offset:stop], packed[offset:stop], dc_only=True))
                offset = stop
            start = end
        for tile in tiles:
            self._sent[tile.rows] = self._values[tile.rows]
        for tile in tiles:
            self._changed[tile.rows] = False
        self._dirty.clear()
        return blocks
