"""External trainer adapter tests. No GPU, asset file or camera required."""
import unittest
import numpy as np

from app.frame_source import IDENTITY
from app.full_map import FullMapPublisher
from app.gaussian_stream import Block, MapState, Tag, pack_gaussians, Kind


class FullMapTests(unittest.TestCase):
    def setUp(self):
        self.state = MapState(IDENTITY, max_points=5)
        self.export = FullMapPublisher(self.state, cell_metres=.5)
        self.xyz = np.array([[-.1,0.,1.],[.05,0.,1.],[.12,0.,1.],[1,1,1]], dtype=np.float32)
        sh = np.zeros((4,9,3), dtype=np.float32)
        sh[:,7,0] = .25
        self.c, self.p = pack_gaussians(self.xyz, np.zeros(4), np.full((4,3),-4),
                                       np.tile([1,0,0,0],(4,1)), sh)

    def test_reorder_update_and_cell_delete(self):
        self.assertEqual(self.export.publish(self.c, self.p, source=(1, 200)), 1)
        first = self.state.packet_after(0)
        self.assertEqual(len(first.blocks), 3)
        self.assertFalse(any(b.dc_only for b in first.blocks))
        self.assertEqual(self.export.publish(self.c[::-1], self.p[::-1]), 1)
        self.c[1, 3] = .99
        self.assertEqual(self.export.publish(self.c,self.p,source=(2,300)), 2)
        update = self.state.packet_after(1)
        self.assertEqual(len(update.blocks),1)
        self.assertEqual(update.blocks[0].count,2)
        self.assertEqual(update.source,(2,300))

        # Relocate the only point in the negative cell into an existing cell.
        self.c[0,0] = .3
        self.assertEqual(self.export.publish(self.c,self.p,tag=Tag.CORRECT),3)
        delta = self.state.packet_after(2)
        self.assertEqual((delta.kind,delta.tag), (Kind.DELTA,Tag.CORRECT))
        self.assertEqual(sorted(b.count for b in delta.blocks),[0,3])
        self.assertEqual(sum(b.count for b in self.state.packet_after(0).blocks),4)
        self.assertEqual([b.count for b in first.blocks],[1,2,1])

    def test_reordering_coincident_gaussians_does_not_resend(self):
        self.c[1] = self.c[0]
        self.c[3] = self.c[2]
        self.c[3,3] = .25
        self.p[0,12] = .9
        self.assertEqual(self.export.publish(self.c, self.p),1)
        self.assertEqual(self.export.publish(self.c[::-1], self.p[::-1]),1)
        self.p[0,12] = .91
        self.assertEqual(self.export.publish(self.c[::-1], self.p[::-1]),2)
        self.assertEqual(len(self.state.packet_after(1).blocks),1)

    def test_dense_sparse_and_distant_cells_match_the_wire_reference(self):
        rng = np.random.default_rng(59)
        limit = 1 << 20
        corners = np.array([[x, y, z] for x in (-limit, limit - 1)
                            for y in (-limit, limit - 1) for z in (-limit, limit - 1)], dtype="<f4")
        for sample in (rng.uniform(-1, 1, (2048, 3)), rng.uniform(-12, 12, (120, 3)),
                       corners, corners * 2):
            c = np.ones((len(sample), 4), dtype="<f4")
            c[:, :3] = sample
            p = np.zeros((len(c), 36), dtype="<f2")
            p[:, 34] = .125
            p[::3, 10] = .25
            state = MapState(IDENTITY)
            publisher = FullMapPublisher(state, cell_metres=1.)
            publisher.publish(c, p)
            # Direct reference using all six keys, including negative cells.
            xyz = c[:, :3]
            grid = np.floor(xyz)
            order = np.lexsort((*xyz.T, *grid.T))
            cells = grid[order]
            starts = np.flatnonzero((cells[1:] != cells[:-1]).any(axis=1)) + 1
            expected = tuple(Block(i, c[rows], p[rows])
                             for i, rows in enumerate(np.split(order, starts)))
            self.assertEqual(state.packet_after(0).blocks, expected)
            shuffled = rng.permutation(len(c))
            self.assertEqual(publisher.publish(c[shuffled], p[shuffled]), 1)

    def test_dense_cell_ties_preserve_exact_bytes_and_ignore_row_order(self):
        c = np.repeat(self.c[[1]], 128, axis=0)
        c[:, 1] = 0.
        c[::3, 1] = -0.
        p = np.repeat(self.p[[1]], len(c), axis=0)
        p[:, 15] = np.arange(len(c))
        state = MapState(IDENTITY)
        publisher = FullMapPublisher(state)
        publisher.publish(c, p)
        self.assertEqual(publisher.publish(c[::-1], p[::-1]), 1)
        p[7, 15] = .75
        self.assertEqual(publisher.publish(c, p), 2)
        self.assertEqual(state.packet_after(1).blocks[0].count, len(c))

    def test_failed_export_does_not_change_map_or_cell_ids(self):
        self.export.publish(self.c,self.p)
        initial = self.state.packet_after(0)
        broken = self.p.copy()
        broken[-1,6] = np.nan
        for c,p in ((self.c,broken), (self.c[:0],self.p[:0]),
                    (self.c[:2],self.p), (np.tile(self.c,(2,1)),np.tile(self.p,(2,1)))):
            with self.assertRaises(ValueError):
                self.export.publish(c,p)
            self.assertIs(initial,self.state.packet_after(0))
        self.assertEqual(self.export.publish(self.c,self.p),1)
        self.state.publish_snapshot(initial.blocks)
        with self.assertRaisesRegex(ValueError,"writer"):
            self.export.publish(self.c,self.p)
        with self.assertRaises(ValueError):
            FullMapPublisher(self.state)
