"""External trainer adapter tests. No GPU, asset file or camera required."""
import unittest
import numpy as np

if __package__:
    from app.frame_source import IDENTITY
    from app.full_map import FullMapPublisher
    from app.gaussian_stream import MapState, Tag, pack_gaussians, Kind
else:
    from app.frame_source import IDENTITY
    from app.full_map import FullMapPublisher
    from app.gaussian_stream import MapState, Tag, pack_gaussians, Kind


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
