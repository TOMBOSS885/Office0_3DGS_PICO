"""Spatial delta adapter for mappers that export only complete Gaussian arrays."""
from __future__ import annotations

import math
import numpy as np

if __package__:
    from .gaussian_stream import Block, MapState, Tag, MAX_BLOCKS, UINT32_MAX
else:
    from gaussian_stream import Block, MapState, Tag, MAX_BLOCKS, UINT32_MAX


def _cell_order(xyz, width):
    """Match the original (cell z,y,x then point z,y,x) order exactly."""
    grid = np.floor(xyz / width)
    if not np.isfinite(grid).all():
        raise ValueError("nonfinite Gaussian or cell address")

    # For ordinary rooms, sort one integer per point, then sort small local
    # arrays. Signed 21-bit digits preserve order even across the origin.
    # Fall back to the full keys for outlying coordinates; never wrap or clip.
    limit = 1 << 20
    compact = grid.min() >= -limit and grid.max() < limit
    if compact:
        code = grid[:, 2].astype(np.int64)
        for axis in (1, 0):
            code <<= 21
            code += grid[:, axis].astype(np.int64)
        order = np.argsort(code)
        sorted_codes = code[order]
        changes = sorted_codes[1:] != sorted_codes[:-1]
        del sorted_codes
    else:
        order = np.lexsort((*xyz.T, *grid.T))
        cells = grid[order]
        changes = (cells[1:] != cells[:-1]).any(axis=1)
    starts = np.r_[0, np.flatnonzero(changes) + 1]
    if len(starts) > MAX_BLOCKS:
        raise ValueError("too many live cells, start a new session with a larger cell width")

    if compact:
        # Many tiny groups cost more Python calls than one vectorized sort.
        if len(starts) * 16 > len(xyz):
            order = np.lexsort((*xyz.T, code))
        else:
            del code
            local = xyz[order]
            for i, j in zip(starts, np.append(starts[1:], len(order))):
                if j - i > 1:
                    order[i:j] = order[i:j][np.lexsort(local[i:j].T)]
    return order, starts, grid[order[starts]]


class FullMapPublisher:
    """One writer per new MapState. Call with complete maps on an export worker.

    Cell width and origin stay fixed. Only live cell IDs are retained. The
    previous blocks share immutable wire bytes with the server. No training
    tensor, image history or per-point dictionary survives a publish.
    """

    def __init__(self, state: MapState, cell_metres=0.4):
        if state.revision or not math.isfinite(cell_metres) or cell_metres <= 0:
            raise ValueError("use a new session and positive finite cell width")
        self.state = state
        self._width = float(cell_metres)
        self._cells = {}
        self._next_id = self._revision = 0

    def publish(self, centers, packed, *, source=None, tag=Tag.NORMAL) -> int:
        """Accept pack_gaussians output. Unchanged exports keep the same revision."""
        n = len(centers)
        if not 0 < n <= self.state.max_points:
            raise ValueError("empty or oversized Gaussian map")
        if self.state.revision != self._revision:
            raise ValueError("another writer changed this map")
        c = np.asarray(centers, dtype="<f4")
        p = np.asarray(packed, dtype="<f2")
        if c.shape != (n, 4) or p.shape != (n, 36):
            raise ValueError("expected pack_gaussians centers[n,4] and packed[n,36]")

        # Sorting by XYZ handles most trainer reorders. A split can leave two
        # co-located Gaussians with different color, shape or opacity. Sort
        # just those ties on their exact bytes to avoid false cell updates.
        xyz = c[:, :3]
        order, starts, keys = _cell_order(xyz, self._width)
        sorted_xyz = xyz[order]
        same = (sorted_xyz[1:] == sorted_xyz[:-1]).all(axis=1)
        if same.any():
            adjacent = np.flatnonzero(same)
            ties = np.union1d(adjacent, adjacent + 1)
            rows = order[ties]
            groups = np.r_[0, (~same).cumsum()][ties]
            attributes = p[rows].view("V72").ravel()
            centers_bits = c[rows].view("V16").ravel()
            order[ties] = rows[np.lexsort((attributes, centers_bits, groups))]
        del sorted_xyz

        next_id = self._next_id
        cells, changes = {}, []
        for key, start, end in zip(map(tuple, keys), starts, np.append(starts[1:], n)):
            previous = self._cells.get(key)
            rows = order[start:end]
            if previous is None:
                if next_id > UINT32_MAX:
                    raise OverflowError("start a new session before block ID overflow")
                block_id = next_id
                next_id += 1
            else:
                block_id = previous.block_id
            block = Block(block_id, c[rows], p[rows])
            if previous is not None and block.encoded == previous.encoded:
                cells[key] = previous
            else:
                cells[key] = block
                changes.append(block)

        removed = self._cells.keys() - cells.keys()
        if not changes and not removed:
            return self._revision
        if not self._revision or len(changes) + len(removed) > MAX_BLOCKS:
            rev = self.state.publish_snapshot(cells.values(), base_revision=self._revision, source=source)
        else:
            changes.extend(Block.delete(self._cells[k].block_id) for k in removed)
            rev = self.state.publish_delta(changes, tag, base_revision=self._revision, source=source)
        self._cells, self._next_id, self._revision = cells, next_id, rev
        return rev
