"""CPU-only checks. Run python -B -m unittest -v test_gaussian_fusion."""

import gc
import struct
import unittest
from unittest.mock import patch
import weakref

import numpy as np

if __package__:
    from app import gaussian_fusion as fusion, gaussian_stream as gs
else:
    from app import gaussian_fusion as fusion
    from app import gaussian_stream as gs


def frame(shape=(3, 3), depth=1000, color=(255, 0, 37)):
    return np.full((*shape, 3), color, np.uint8), np.full(shape, depth, np.uint16)


def pose(x=0., y=0., z=0.):
    c2w = np.eye(4)
    c2w[:3, 3] = x, y, z
    return c2w


def decode(block):
    """Independently read the wire layout and evaluate the shader's DC term."""
    key, n = struct.unpack_from("<II", block.wire)
    assert (key, n, len(block.wire)) == (block.block_id, block.count, 8 + n * 88)
    c = np.frombuffer(block.wire, "<f4", n*4, offset=8).reshape(n, 4)
    p = np.frombuffer(block.wire, "<f2", n*36, offset=8 + n*16).reshape(n, 36).astype(float)
    return c, p, (0.5 + 0.282094792 * p[:, 6:9]) * 255


def covariance(row):
    return row[[[0, 1, 2], [1, 3, 4], [2, 4, 5]]] * row[34]**2


class GeometryTests(unittest.TestCase):
    def test_axes_metric_c2w_ellipsoid_and_rgb_dc(self):
        mapper = fusion.GaussianFusion((100, 200, 0, 2))
        mat = pose(-3., 1., 0.4)
        mat[:3, :3] = [[0, 0, 1], [0, 1, 0], [-1, 0, 0]]
        rgb, depth = frame(depth=13107)
        mapper.integrate(rgb, depth, mat, 6553.5)
        block, = mapper.flush()
        self.assertIsInstance(block, gs.Block)
        c, p, color = decode(block)
        np.testing.assert_allclose(c[0, :3], [-1, 0.99, 0.38], atol=1e-6)
        self.assertTrue(0 < c[0, 3] <= 1)
        np.testing.assert_allclose(color[0], [255, 0, 37], atol=0.1)
        self.assertFalse(p[0, 9:34].any() or p[0, 35])
        np.testing.assert_allclose(p[0, :6], [0.18**2, 0, 0, 1, 0, 1], atol=1e-4)
        self.assertTrue(0 < p[0, 34] < 0.05)
        self.assertEqual(mapper.flush(), [])

    def test_plane_normal_off_axis_and_covariance_scale(self):
        # A true perspective plane n.P = d. Both gradients contribute to nz.
        fx, fy, cx, cy = 120., 150., -29., 31.
        n = np.array([-.45, .35, 1.])
        y, x = np.indices((3, 3))
        denominator = n[0]*(x-cx)/fx + n[1]*(y-cy)/fy + n[2]
        rgb, _ = frame()
        depth = np.rint(30000 / denominator).astype(np.uint16)
        mapper = fusion.GaussianFusion((fx, fy, cx, cy), stride=1)
        mapper.integrate(rgb, depth, pose(), 30000)
        c, p, _ = decode(mapper.flush()[0])
        self.assertAlmostEqual(c[0, :3] @ n, 1., places=4)
        eigen, vectors = np.linalg.eigh(covariance(p[0]))
        self.assertGreater(abs(vectors[:, 0] @ n / np.linalg.norm(n)), 0.9999)
        np.testing.assert_allclose(np.sqrt(eigen), 0.013*np.array([0.18, 1, 1]), rtol=0.01)

    def test_no_bridging_holes_saturation_or_steps(self):
        rgb, depth = frame((3, 10))
        depth[:, 5:] = 2000
        mapper = fusion.GaussianFusion((10, 10, 0, 1), stride=1)
        mapper.integrate(rgb, depth, pose(), 1000)
        xyz = np.concatenate([decode(b)[0][:, :3] for b in mapper.flush()])
        u = np.rint(10 * xyz[:, 0] / xyz[:, 2])
        np.testing.assert_array_equal(np.sort(u), [1, 2, 3, 6, 7, 8])
        for bad in (0, 65535, 5000):
            for v, u in ((1, 1), (0, 1), (2, 1), (1, 0), (1, 2)):
                rgb, depth = frame()
                depth[v, u] = bad
                mapper.integrate(rgb, depth, pose(), 1000)
        self.assertEqual(mapper.count, 6)
        self.assertEqual(mapper.flush(), [])

    def test_sparse_stationary_camera_fills_in_and_refines_footprint(self):
        rgb, depth = frame((56, 56))
        mapper = fusion.GaussianFusion((200, 200, 27, 27), voxel_size=.02, stride=9)
        mapper.integrate(rgb, depth, pose(), 1000)
        n = mapper.count
        first = decode(mapper.flush()[0])[1][0, 34]
        for _ in range(18):
            mapper.integrate(rgb, depth, pose(), 1000)
        sigma = np.concatenate([decode(b)[1][:, 34] for b in mapper.flush()])
        self.assertGreater(mapper.count, 3*n)
        self.assertLess(float(np.median(sigma)), first * .6)
        self.assertGreaterEqual(float(sigma.min()), .012)

    def test_many_pixels_one_vote_per_frame(self):
        mapper = fusion.GaussianFusion((1000, 1000, 0, 0), stride=1)
        rgb, depth = frame((5, 5), color=(0, 0, 0))
        rgb[1:4, 1:4, 1] = np.arange(9).reshape(3, 3) * 10
        mapper.integrate(rgb, depth, pose(), 1000)
        self.assertEqual(mapper.count, 1)
        c, _, color = decode(mapper.flush()[0])
        np.testing.assert_allclose(c[0, :3], [.002, .002, 1.], atol=1e-6)
        np.testing.assert_allclose(color[0], [0, 40, 0], atol=.1)
        mapper.integrate(*frame(depth=1010, color=(200, 20, 100)), pose(), 1000)
        c, _, color = decode(mapper.flush()[0])
        self.assertEqual(mapper.count, 1)
        np.testing.assert_allclose(c[0, :3], [.001505, .001505, 1.005], atol=1e-6)
        np.testing.assert_allclose(color[0], [100, 30, 50], atol=.1)

    def test_normal_fusion_and_opposite_views(self):
        mapper = fusion.GaussianFusion((100, 100, 1, 1), stride=1)
        rgb, depth = frame()
        mapper.integrate(rgb, depth, pose(), 1000)
        mapper.flush()
        depth[1] = [990, 1000, 1010]
        mapper.integrate(rgb, depth, pose(), 1000)
        _, p, _ = decode(mapper.flush()[0])
        ref = np.array([-np.sin(np.pi / 8), 0., np.cos(np.pi / 8)])
        normal = np.linalg.eigh(covariance(p[0]))[1][:, 0]
        self.assertGreater(abs(normal @ ref), .99999)
        reverse = pose(z=2.)
        reverse[:3, :3] = np.diag([-1, 1, -1])
        mapper.integrate(rgb, depth, reverse, 1000)
        self.assertEqual(mapper.count, 1)
        _, p, _ = decode(mapper.flush()[0])
        normal = np.linalg.eigh(covariance(p[0]))[1][:, 0]
        self.assertGreater(abs(normal[0]), abs(ref[0]))
        self.assertGreater(abs(normal[2]), .8)


class MapTests(unittest.TestCase):
    def mapper(self, cap=1000):
        return fusion.GaussianFusion((100, 100, 1, 1), stride=1, max_points=cap)

    def test_local_replacement_is_complete_and_stable(self):
        mapper = self.mapper()
        state = gs.MapState(gs.Pose((0, 0, 0), (0, 0, 1), (0, 1, 0), (0, 0, 0), (0, 0, 1)))
        rgb, depth = frame()
        for x in (.12, .02, -.001, -.5):
            mapper.integrate(rgb, depth, pose(x=x), 1000)
        first = mapper.flush()
        self.assertEqual([(b.block_id, b.count) for b in first], [(0, 2), (1, 1), (2, 1)])
        state.publish_snapshot(first)
        self.assertEqual(mapper.flush(), [])
        mapper.integrate(rgb, depth, pose(x=.02), 1000)
        self.assertEqual(mapper.flush(), [])
        rgb.fill(0)
        mapper.integrate(rgb, depth, pose(x=.02), 1000)
        changed = mapper.flush()
        self.assertEqual([(b.block_id, b.count) for b in changed], [(0, 2)])
        state.publish_delta(changed)
        before, _, old_color = decode(first[0])
        after, _, new_color = decode(changed[0])
        np.testing.assert_array_equal(before, after)
        np.testing.assert_allclose(old_color[:, 0], [255, 255], atol=.1)
        np.testing.assert_allclose(new_color[:, 0], [255, 170], atol=.1)
        self.assertEqual(state.packet_after(1).blocks, tuple(changed))
        self.assertEqual(state.packet_after(0).blocks, (changed[0], *first[1:]))
        mapper.integrate(rgb, depth, pose(x=-.75), 1000)
        self.assertEqual(mapper.flush()[0].block_id, 3)

    def test_change_reverted_before_flush_does_not_resend(self):
        mapper = self.mapper()
        for value in (100, 100):
            mapper.integrate(*frame(color=value), pose(), 1000)
        first, = mapper.flush()
        self.assertEqual(first.count, 1)
        for value in (120, 80):
            mapper.integrate(*frame(color=value), pose(), 1000)
        self.assertEqual(mapper.flush(), [])
        # A pending edit to another voxel in this same block must survive.
        mapper.integrate(*frame(color=10), pose(x=.03), 1000)
        mapper.integrate(*frame(color=100), pose(), 1000)
        revised, = mapper.flush()
        self.assertEqual((revised.block_id, revised.count), (first.block_id, 2))
        np.testing.assert_allclose(decode(revised)[2][:, 0], [100, 10], atol=.1)

    def test_small_changes_accumulate_and_long_runs_still_adapt(self):
        mapper = self.mapper()
        rgb, depth = frame(color=(0, 0, 0))
        mapper.integrate(rgb, depth, pose(), 1000)
        mapper.flush()
        rgb.fill(2)
        mapper.integrate(rgb, depth, pose(), 1000)
        self.assertEqual(mapper.flush(), [])
        rgb.fill(5)
        mapper.integrate(rgb, depth, pose(), 1000)
        np.testing.assert_allclose(decode(mapper.flush()[0])[2], 7/3, atol=.1)
        for _ in range(300):
            mapper.integrate(rgb, depth, pose(), 1000)
        mapper.flush()
        rgb.fill(255)
        mapper.integrate(rgb, depth, pose(), 1000)
        self.assertGreater(decode(mapper.flush()[0])[2][0, 0], 10)
        self.assertEqual(mapper.count, 1)

    def test_point_limit_preserves_published_and_pending_geometry(self):
        mapper = self.mapper(2)
        mapper.integrate(*frame(), pose(), 1000)
        first, = mapper.flush()
        mapper.integrate(*frame(), pose(x=-.01), 1000)
        # One existing voxel would change color, one new voxel would overflow.
        with self.assertRaisesRegex(OverflowError, "max_points=2"):
            mapper.integrate(*frame((3, 5), color=(0, 255, 0)), pose(x=.001), 1000)
        self.assertEqual(mapper.count, 2)
        pending, = mapper.flush()
        self.assertEqual((pending.block_id, pending.count), (1, 1))
        mapper.integrate(*frame(), pose(), 1000)
        self.assertEqual(mapper.flush(), [])
        mapper.integrate(*frame(color=(0, 0, 0)), pose(), 1000)
        np.testing.assert_allclose(decode(mapper.flush()[0])[2][0, 0], 170, atol=.1)
        np.testing.assert_allclose(decode(first)[2][0, 0], 255, atol=.1)

    def test_block_limit_and_retry_after_failed_allocation(self):
        mapper = self.mapper()
        mapper.integrate(*frame(), pose(), 1000)
        with patch.object(fusion, "MAX_BLOCKS", 1):
            with self.assertRaisesRegex(OverflowError, "block limit"):
                mapper.integrate(*frame(), pose(x=-.5), 1000)
        rgb, depth = frame(color=(0, 0, 0))
        with patch.object(fusion, "_Tile", side_effect=MemoryError):
            with self.assertRaises(MemoryError):
                mapper.integrate(rgb, depth, pose(x=.03), 1000)
        self.assertEqual(mapper.count, 1)
        mapper.integrate(rgb, depth, pose(x=-.5), 1000)
        with patch.object(fusion, "Block", side_effect=[None, MemoryError]):
            with self.assertRaises(MemoryError):
                mapper.flush()
        result = mapper.flush()
        self.assertEqual([(b.block_id, b.count) for b in result], [(0, 1), (1, 1)])
        self.assertEqual(mapper.flush(), [])

    def test_growth_batched_flush_no_retained_images_or_history(self):
        mapper = fusion.GaussianFusion((100, 100, 100, 80), voxel_size=.008, stride=1,
                                       max_points=40000)
        rgb, depth = frame((98, 194))
        refs = weakref.ref(rgb), weakref.ref(depth)
        mapper.integrate(rgb, depth, pose(), 1000)
        self.assertEqual(mapper.count, 96*192)
        first = mapper.flush()
        self.assertEqual(sum(b.count for b in first), mapper.count)
        with patch.object(fusion.np, "empty_like", side_effect=MemoryError):
            with self.assertRaises(MemoryError):
                mapper.integrate(rgb, depth, pose(z=.5), 1000)
        self.assertEqual(mapper.count, 96*192)
        self.assertEqual(mapper.flush(), [])
        mapper.integrate(rgb, depth, pose(z=.5), 1000)
        self.assertEqual(mapper.count, 2*96*192)
        changed = mapper.flush()
        self.assertEqual(sum(b.count for b in changed), 96*192)
        self.assertGreater(min(b.block_id for b in changed), max(b.block_id for b in first))
        for _ in range(3):
            mapper.integrate(rgb, depth, pose(), 1000)
            self.assertEqual(mapper.flush(), [])
        del rgb, depth
        gc.collect()
        self.assertTrue(all(ref() is None for ref in refs))
        self.assertLessEqual(len(mapper._values), mapper.max_points)
        arrays = [mapper._values, mapper._sent, mapper._weight, mapper._changed]
        for tile in mapper._tiles.values():
            arrays.extend((tile.rows, tile.slots))
        self.assertFalse(any(a.dtype.hasobject for a in arrays))
        self.assertLessEqual(sum(a.nbytes for a in arrays), 88 * mapper.max_points)

    def test_bad_calibration_or_frame_does_not_change_map(self):
        for kwargs in ({"intrinsics": (0, 1, 1, 1)}, {"intrinsics": (1, 1, 1, np.inf)},
                       {"voxel_size": np.nan}, {"stride": 0}, {"stride": 2.5},
                       {"max_points": -1}, {"max_points": True}):
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                fusion.GaussianFusion(**kwargs)
        mapper = self.mapper()
        rgb, depth = frame()
        for args in ((rgb[1:], depth, pose(), 1000), (rgb, depth.astype(float), pose(), 1000),
                     (rgb, depth, pose(x=np.nan), 1000), (rgb, depth, np.eye(3), 1000),
                     (rgb, depth, pose(x=1e6), 1000),
                     (rgb, depth, np.diag([1, 1, -1, 1]), 1000), (rgb, depth, pose(), 0),
                     (rgb, depth, pose(), np.inf)):
            with self.assertRaises(ValueError):
                mapper.integrate(*args)
        mapper.integrate(*frame((1, 2)), pose(), 1000)
        self.assertEqual(mapper.count, 0)
        self.assertEqual(mapper.flush(), [])


if __name__ == "__main__":
    unittest.main()
