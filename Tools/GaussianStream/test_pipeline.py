"""Short camera -> mapper -> map client + camera monitor loop, no XR or hardware."""
from contextlib import ExitStack
from importlib.util import find_spec
import os
import struct
from types import SimpleNamespace
import unittest

import numpy as np

if __package__:
    from .camera_relay import RemoteCamera, relay_server
    from .frame_source import Calibration, ReplicaSource, IDENTITY
    from .gaussian_stream import MapState, StreamServer, Kind
    from .map_server import MappingPipeline
    from .rgbd_stream import RgbdServer, read_frame
    from .test_gaussian_stream import connect, receive
else:
    from camera_relay import RemoteCamera, relay_server
    from frame_source import Calibration, ReplicaSource, IDENTITY
    from gaussian_stream import MapState, StreamServer, Kind
    from map_server import MappingPipeline
    from rgbd_stream import RgbdServer, read_frame
    from test_gaussian_stream import connect, receive


class PipelineTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get("OFFICE0_INPUT") and find_spec("cv2"),
                         "set OFFICE0_INPUT and install OpenCV for the network test")
    def test_upstream_rgbd_odometry_and_dual_outputs(self):
        src = ReplicaSource(os.environ["OFFICE0_INPUT"], Calibration(), dataset_pose=False)
        opts = SimpleNamespace(voxel_mm=16, stride=7, max_points=250000, tracking="odometry",
                               batch=4, frames=12)
        state = MapState(IDENTITY, max_points=opts.max_points)
        with ExitStack() as stack:
            use = stack.enter_context
            relay = use(relay_server(src.calibration, "127.0.0.1", 0, 60))
            remote = use(RemoteCamera("127.0.0.1", relay.port))
            self.assertEqual(remote.calibration, src.calibration)
            maps = use(StreamServer(state, port=0, announce_camera=True, protocol="gsp2"))
            video = use(RgbdServer(state.session, port=0, fps=60))
            client = use(connect(maps))
            reader = use(client.makefile("rb"))
            monitor = use(connect(video))
            mapping = MappingPipeline(remote, state, video, opts)
            counts = {}

            def packet(kind, source=None):
                while True:
                    (got, _, session, rev, _), data, body = receive(reader)
                    self.assertEqual(session, state.session.bytes)
                    if got != Kind.HEARTBEAT:
                        self.assertEqual((got, rev), (kind, state.revision))
                        if source is not None:
                            self.assertEqual(struct.unpack_from("<QQ", body), source)
                        return data

            for i in range(opts.frames):
                photo = src.read()
                frame_id = i if i < 6 else i + 2
                relay.publish(frame_id, photo.timestamp_us, photo.jpeg, photo.png, src.calibration.units)
                frame = remote.read()
                self.assertIsNone(frame.pose)
                np.testing.assert_array_equal(photo.depth, frame.depth)
                np.testing.assert_array_equal(photo.rgb, frame.rgb)
                prior = state.revision
                mapping.process(frame, i + 1 == opts.frames)
                pair = read_frame(monitor)
                self.assertEqual((pair.session, pair.frame_id, pair.revision, pair.timestamp_us),
                                 (state.session, frame_id, state.revision, photo.timestamp_us))
                self.assertEqual((pair.rgb_jpeg, pair.depth_png), (photo.jpeg, photo.png))
                if state.revision > prior:
                    delta = packet(Kind.DELTA if prior else Kind.SNAPSHOT, (pair.frame_id, pair.timestamp_us))
                    counts.update({k: n for k, (n, _) in delta.items()})
                    self.assertEqual(sum(counts.values()), mapping.mapper.count)
            state.finish()
            packet(Kind.COMPLETE)
            self.assertEqual((mapping.integrated, mapping.lost, state.revision), (12, 0, 4))
            self.assertEqual(mapping.input_gaps, 2)
            print(f"TCP camera -> odometry -> TCP map + RGB-D: {mapping.integrated} pairs, "
                  f"{state.revision} maps, {mapping.mapper.count} splats")
