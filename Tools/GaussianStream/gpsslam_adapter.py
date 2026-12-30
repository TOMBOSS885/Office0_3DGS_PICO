"""Optional decoder for the padded LIVE_MAP export of GPS-SLAM dd2a4e8.

This adapter has no runtime dependency on the trainer. The format is not
self-describing. Confirm the layout and units at the integration boundary.
"""
import operator

import numpy as np


def live_map_bytes(count, limit):
    """C++ LIVE_MAP pads XYZA to 1024 rows and SH2 attributes to 256."""
    n = operator.index(count)
    if not 1 <= n <= min(limit, 3_000_000):
        raise ValueError(f"LIVE_MAP points={n} exceeds limits or is empty")
    return ((n + 1023) // 1024 * 1024 * 16 +
            (n + 255) // 256 * 256 * 72)


LIVE_MAP_LAYOUT = "gpsslam-live-map-v1-cm2-sh2"


def unpack_live_map(count, data, limit, *, layout, covariance_unit):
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
