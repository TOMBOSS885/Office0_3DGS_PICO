"""Validate the external export boundary with fixtures and an optional real trainer packet."""
from contextlib import ExitStack
from dataclasses import replace
from io import BytesIO
import os
from pathlib import Path
import struct
import unittest

import numpy as np
from PIL import Image

if __package__:
    from app.frame_source import Calibration, ReplicaSource, RgbdInput, IDENTITY
    from app.gaussian_stream import MapState, StreamServer, Kind, Tag, Block, pack_gaussians, pack_covariance
    from app.rgbd_stream import RgbdServer, read_frame
    from tests.test_gaussian_stream import connect, receive
    from app.trainer_bridge import TrainerBridge
    from app.gpsslam_adapter import live_map_bytes, unpack_live_map, LIVE_MAP_LAYOUT
else:
    from app.frame_source import Calibration, ReplicaSource, RgbdInput, IDENTITY
    from app.gaussian_stream import MapState, StreamServer, Kind, Tag, Block, pack_gaussians, pack_covariance
    from app.rgbd_stream import RgbdServer, read_frame
    from tests.test_gaussian_stream import connect, receive
    from app.trainer_bridge import TrainerBridge
    from app.gpsslam_adapter import live_map_bytes, unpack_live_map, LIVE_MAP_LAYOUT


class TrainerTests(unittest.TestCase):
    def setUp(self):
        self.state = MapState(IDENTITY, max_points=100)
        self.calibration = Calibration((15,15,7,7),1000,16,16)

    def photo(self, i):
        return RgbdInput(i, 100000+i, np.full((16,16,3),i,np.uint8), np.full((16,16),1000+i,np.uint16))

    def test_reject_foreign_session_clock_reset_and_invalid_steps(self):
        wrong = RgbdServer(MapState(IDENTITY).session, port=0)
        with self.assertRaisesRegex(ValueError, "sessions"):
            TrainerBridge(self.state, wrong, self.calibration)
        bridge = TrainerBridge(self.state, None, self.calibration)
        bridge.on_input(2, self.photo(4))
        with self.assertRaisesRegex(ValueError, "out-of-order"):
            bridge.on_input(3, replace(self.photo(5), timestamp_us=1))
        with self.assertRaisesRegex(ValueError, "out-of-range"):
            bridge.on_input(3, replace(self.photo(5), timestamp_us=2**64-1))
        bridge.on_input(3, self.photo(5))
        self.assertEqual(self.state.revision, 0)

    def test_native_covariance_matches_scale_rotation(self):
        xyz = [[1., 2., 3.]]
        sh = np.full((1,9,3), .25)
        expected = pack_gaussians(xyz, [0.], np.log([[.02,.04,.01]]), [[1,0,0,0]], sh)
        for cov in (np.diag([.0004,.0016,.0001])[None], [[.0004,0,0,.0016,0,.0001]]):
            c, p = pack_covariance(xyz, [.5], cov, sh)
            np.testing.assert_array_equal(c, expected[0])
            np.testing.assert_array_equal(p, expected[1])
        for bad in ([[-1,0,0,1,0,1]], [[[1,0,0],[1,1,0],[0,0,1]]]):
            with self.assertRaises(ValueError):
                pack_covariance(xyz,[.5],bad,sh)

    def test_same_camera_frame_multiple_optimizations_and_native_blocks(self):
        c,p = pack_covariance([[1,2,3]], [.5], [[1,0,0,1,0,1]], [[[.1,.2,.3]]])
        full = TrainerBridge(self.state,None,self.calibration)
        full.on_input(7,self.photo(10))
        self.assertEqual(full.publish(7,c,p),1)
        self.assertEqual(full.publish(7,c,p),1)
        c[0,3] = .3
        self.assertEqual(full.publish(7,c,p),2)
        self.assertEqual(self.state.packet_after(1).source,(10,100010))
        state = MapState(IDENTITY)
        blocks = TrainerBridge(state,None,self.calibration)
        blocks.on_input(7,self.photo(10))
        blocks.publish_blocks(7,[Block(5,c,p), Block(8,c,p)])
        blocks.publish_blocks(7,[Block.delete(5)],tag=Tag.CORRECT,base_revision=1)
        self.assertEqual(state.packet_after(1).tag,Tag.CORRECT)
        self.assertEqual(state.packet_after(1).source,(10,100010))
        self.assertEqual([x.block_id for x in state.packet_after(0).blocks],[8])
        with self.assertRaisesRegex(ValueError,"stale base"):
            blocks.publish_blocks(7,[Block(5,c,p)],base_revision=1)
        with self.assertRaisesRegex(ValueError,"one map update mode"):
            blocks.publish(7,c,p)

    def test_padded_live_map_units_and_limits(self):
        c = np.zeros((1024,4), "<f4")
        p = np.zeros((256,36), "<f2")
        c[0] = [1,-1,2,.75]
        p[0,:6] = [4,1,0,9,0,1]
        p[0,6:33] = np.arange(27)
        raw = c.tobytes()+p.tobytes()
        self.assertEqual(len(raw),live_map_bytes(1,1))
        contract = dict(layout=LIVE_MAP_LAYOUT, covariance_unit="cm2")
        centers,packed = unpack_live_map(1,raw,1,**contract)
        np.testing.assert_array_equal(centers,c[:1])
        np.testing.assert_array_equal(packed[0,6:33],p[0,6:33])
        np.testing.assert_allclose(packed[0,:6].astype(float)*float(packed[0,34])**2,
                                   np.array([4,1,0,9,0,1])*.0001,rtol=.001)
        for n,b in ((1,raw[:-1]), (1,raw+b"0"),(0,raw),(2,raw)):
            with self.assertRaises(ValueError):
                unpack_live_map(n,b,1,**contract)
        for index,value in ((35,1),(3,np.inf),(1,np.nan)):
            bad = p.copy()
            bad[0,index] = value
            with self.assertRaises(ValueError):
                unpack_live_map(1,c.tobytes()+bad.tobytes(),1,**contract)
        with self.assertRaises(TypeError):
            unpack_live_map(1, raw, 1)
        with self.assertRaises(ValueError):
            unpack_live_map(1, raw, 1, layout=LIVE_MAP_LAYOUT, covariance_unit="m2")
        with self.assertRaises(ValueError):
            unpack_live_map(1, raw, 1, layout="other", covariance_unit="cm2")

    def test_older_training_step_retains_capture_metadata_and_sh(self):
        with ExitStack() as stack:
            use = stack.enter_context
            maps = use(StreamServer(self.state, port=0, protocol="gsp2"))
            video = use(RgbdServer(self.state.session,port=0,fps=60))
            receiver = use(connect(maps))
            reader = use(receiver.makefile("rb"))
            monitor = use(connect(video))
            adapter = TrainerBridge(self.state, video, self.calibration, history=3)
            for i, frame_id in enumerate((5,11,14,21),1):
                photo = self.photo(frame_id)
                adapter.on_input(i,photo)
                pair = read_frame(monitor)
                self.assertEqual((pair.frame_id,pair.session,pair.timestamp_us),
                                 (frame_id,self.state.session,photo.timestamp_us))
                with Image.open(BytesIO(pair.depth_png)) as z:
                    np.testing.assert_array_equal(np.asarray(z),photo.depth)
            sh = np.full((1,9,3),.25)
            c,p = pack_gaussians([[0.,0.,1.]], [0.], [[-3.]*3], [[1.,0.,0.,0.]], sh)
            with self.assertRaisesRegex(ValueError,"expired"):
                adapter.publish(1,c,p)
            for step,frame_id in ((2,11),(4,21)):
                p[0,32] += .125
                adapter.publish(step,c,p)
                header,blocks,body = receive(reader)
                self.assertEqual(struct.unpack_from("<QQ",body),(frame_id,100000+frame_id))
                self.assertEqual(header[2],self.state.session.bytes)
                self.assertEqual(bytes(blocks[0][1]),c.tobytes()+p.tobytes())
            with self.assertRaisesRegex(ValueError,"out-of-order"):
                adapter.publish(2,c,p)
            self.state.finish()
            self.assertEqual(receive(reader)[0][0], Kind.COMPLETE)

    @unittest.skipUnless(os.environ.get("TRAINER_PACKET") and os.environ.get("TRAINER_INPUT"),
                         "optional recorded LIVE_MAP payload and corresponding RGB-D directory")
    def test_recorded_live_map(self):
        path = Path(os.environ["TRAINER_PACKET"])
        count,step = int(os.environ["TRAINER_COUNT"]),int(os.environ["TRAINER_STEP"])
        src = ReplicaSource(os.environ["TRAINER_INPUT"], Calibration(), start=step-1,
                            frames=1, dataset_pose=False)
        photo = src.read()
        state = MapState(IDENTITY,max_points=count)
        with ExitStack() as stack:
            use = stack.enter_context
            server = use(StreamServer(state,port=0,protocol="gsp2"))
            video = use(RgbdServer(state.session,port=0))
            tcp = use(connect(server))
            reader = use(tcp.makefile("rb"))
            monitor = use(connect(video))
            adapter = TrainerBridge(state,video,src.calibration)
            adapter.on_input(step,photo)
            raw = path.read_bytes()
            adapter.publish(step, *unpack_live_map(count, raw, state.max_points,
                                                  layout=LIVE_MAP_LAYOUT, covariance_unit="cm2"))
            state.finish()
            pair = read_frame(monitor)
            header,blocks,body = receive(reader)
            self.assertEqual((pair.session.bytes,pair.rgb_jpeg,pair.depth_png),
                             (header[2],photo.jpeg,photo.png))
            self.assertEqual(struct.unpack_from("<QQ",body),(pair.frame_id,pair.timestamp_us))
            self.assertEqual(sum(n for n,raw_block in blocks.values()),count)
            self.assertEqual(receive(reader)[0][0],Kind.COMPLETE)
            self.assertTrue(any(not b.dc_only for b in state.packet_after(0).blocks))
            print(f"Recorded LIVE_MAP step={step} RGB-D={pair.frame_id} points={count} "
                  f"blocks={len(blocks)} wire={len(body)+40}")
