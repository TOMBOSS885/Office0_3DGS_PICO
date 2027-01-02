"""Run with python -B Tools/LivePreview/test_interaction_receiver.py."""
import json
from pathlib import Path
import tempfile
import unittest
import zlib

from interaction_receiver import Trial, consume, parse


def packet(seq, kind="sample", **fields):
    data = dict(trial="a"*32, schema="roomxr.interaction.v1", simulated=True,
                seq=seq, kind=kind, timeUs=seq*100, dropped=0)
    if kind not in ("start", "end", "pause"):
        point = dict(x=0, y=0, z=1)
        data.update(ready=True, live=False, map="test", revision=0, inputFrame=-1, inputUs=-1,
                    head=point, orientation=dict(x=0, y=0, z=0, w=1),
                    gazeMode="none", gazeHit=False, gestureHit=True, byGesture=True,
                    left=dict(tracked=False), right=dict(tracked=False),
                    leftHand=dict(tracked=False), rightHand=dict(tracked=True),
                    selectedWorld=point, selectedModel=point, gazeTarget=point, handTarget=point)
    data.update(fields)
    return json.dumps(data).encode()


class ReceiverTests(unittest.TestCase):
    def setUp(self):
        self.trial = Trial()
        self.trial.accept(packet(1, "start"))

    def test_roundtrip(self):
        row = packet(2, "select", source="RightHandRay")
        stream = zlib.compressobj(wbits=-15)
        encoded = b"IX\x01" + stream.compress(row) + stream.flush()
        self.assertEqual(self.trial.accept(encoded), parse(row))
        self.trial.accept(packet(3, "end"))
        self.assertTrue(self.trial.summary()["complete"])
        self.assertEqual(self.trial.sources["RightHandRay"], 1)

    def test_loss_and_order(self):
        for row in [packet(3), packet(3), packet(2), packet(4,timeUs=90), packet(5,"end")]:
            self.trial.accept(row)
        self.assertEqual((self.trial.gaps,self.trial.old),(2,3))
        self.assertFalse(self.trial.summary()["complete"])

    def test_sessions_and_flags(self):
        self.trial.accept(packet(2,trial="b"*32))
        self.trial.accept(packet(2,simulated=False))
        self.assertEqual(self.trial.foreign,2)
        self.assertEqual(self.trial.last,1)

    def test_bad_packet(self):
        for row in [b"IX\x01", b"IX\x01bad", b"not-json", b"[]", packet(2,"select",source="unknown"),
                    packet(2,"start"), packet(0), packet(3,dropped=-1), packet(4,timeUs=-2)]:
            self.assertIsNone(self.trial.accept(row))
        self.assertEqual(self.trial.invalid,9)

    def test_partial_or_dropped(self):
        self.assertFalse(self.trial.summary()["complete"])
        self.trial.accept(packet(2,"end",dropped=1))
        self.assertFalse(self.trial.summary()["complete"])
        self.assertIsNone(self.trial.accept(packet(3)))

    def test_empty_is_not_a_usable_trial(self):
        self.trial.accept(packet(2,"end"))
        result = self.trial.summary()
        self.assertTrue(result["continuous"])
        self.assertFalse(result["complete"])
        self.assertEqual(result["observations"], 0)

    def test_delayed_packets_do_not_claim_the_next_trial(self):
        trial = Trial()
        self.assertIsNone(trial.accept(packet(42,"end",trial="b"*32)))
        self.assertIsNone(trial.accept(packet(1,"sample",trial="b"*32)))
        self.assertIsNone(trial.id)
        trial.accept(packet(1,"start"))
        self.assertEqual(trial.id,"a"*32)
        self.assertEqual(trial.before_start,1)
        partial = Trial(join_late=True)
        self.assertIsNotNone(partial.accept(packet(42)))
        self.assertEqual(partial.summary()["missing"],41)
        self.assertFalse(partial.summary()["complete"])

    def test_reject_bad_observations(self):
        for fields in (dict(head=None), dict(head=dict(x=float("nan"), y=0, z=1)),
                       dict(live=True, revision=2, map="missing-session"), dict(ready=False),
                       dict(gestureHit=False), dict(rightHand=dict(tracked=False)),
                       dict(selectedModel=dict(x=0, y=1, z=float("inf")))):
            self.assertIsNone(self.trial.accept(packet(2,"select",source="RightHandRay",**fields)))
        self.assertIsNone(self.trial.accept(packet(2,"select",source="Eyes",gazeMode="head",gazeHit=True)))
        self.assertEqual(self.trial.last,1)

    def test_channel_counts_exclude_head_pointer_and_pause(self):
        self.trial.accept(packet(2,"sample",gazeMode="head",left=dict(tracked=True)))
        self.trial.accept(packet(3,"pause"))
        self.trial.accept(packet(4,"select",source="Eyes",gazeMode="usb",gazeHit=True,
                                 leftHand=dict(tracked=True), eyesLocal=dict(x=0,y=0,z=1)))
        self.trial.accept(packet(5,"end"))
        result = self.trial.summary()
        self.assertTrue(result["complete"])
        self.assertEqual((result["observations"], result["eyes"], result["controllers"], result["hands"]),
                         (2,1,1,2))

    def test_confirmation_must_use_the_recorded_pointer_and_target(self):
        target = dict(x=0, y=0, z=1)
        controller = dict(tracked=True, hit=True, target=target)
        for side in ("left", "right"):
            fields = {"source":side.title()+"Ray", side:controller}
            self.assertIsNone(self.trial.accept(packet(2,"select", **fields)))  # byGesture
            self.assertIsNone(self.trial.accept(packet(2,"select", byGesture=False, **fields,
                                                        selectedWorld=dict(x=1, y=2, z=3))))
            self.assertIsNotNone(parse(packet(2,"select", byGesture=False, **fields)))
        self.assertIsNone(self.trial.accept(packet(2,"select",source="RightHandRay",
                                                  selectedWorld=dict(x=2,y=3,z=4))))
        gaze = dict(source="Eyes", gazeMode="usb", gazeHit=True, eyesLocal=target)
        self.assertIsNone(self.trial.accept(packet(2,"select", **gaze)))  # missing left hand
        self.assertIsNotNone(self.trial.accept(packet(2,"select", **gaze, byGesture=False)))
        self.assertIsNotNone(self.trial.accept(packet(3,"select", **gaze, leftHand=dict(tracked=True))))
        self.assertEqual(self.trial.sources["Eyes"], 2)
        self.assertEqual(self.trial.summary()["gesture_selections"], 1)

    def test_map_progress_is_consistent_across_pauses_and_unlabelled_revisions(self):
        def sample(seq, rev, frame, stamp, session="a"):
            return self.trial.accept(packet(seq, live=True, map=session*32, revision=rev,
                                            inputFrame=frame, inputUs=stamp))
        self.assertIsNotNone(sample(2, 4, 9, 500))
        self.assertIsNotNone(self.trial.accept(packet(3, "pause")))
        self.assertIsNone(sample(4, 3, 10, 600))
        self.assertIsNone(sample(4, 4, 10, 600))
        self.assertIsNotNone(sample(4, 4, 9, 500))
        self.assertIsNotNone(sample(5, 6, 9, 500))
        self.assertIsNotNone(sample(6, 7, -1, -1))
        self.assertIsNone(sample(7, 8, 8, 499))
        self.assertIsNotNone(sample(7, 8, 14, 600))
        self.assertIsNotNone(sample(8, 1, 0, 0, session="b"))
        self.assertIsNone(self.trial.accept(packet(9, inputFrame=7)))
        self.assertEqual(self.trial.summary()["map_conflicts"], 4)
        self.assertEqual(self.trial.last, 8)
        self.assertFalse(self.trial.summary()["complete"])

    def test_no_empty_file_and_no_overwrite(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "nested" / "trial.jsonl"
            consume([None], path)
            self.assertFalse(path.exists())
            sample = parse(packet(2))
            consume([sample], path)
            with self.assertRaises(FileExistsError):
                consume([parse(packet(3))], path)
            self.assertEqual(json.loads(path.read_bytes()), sample)

    def test_compare_detects_changed_missing_and_extra_rows(self):
        sample = parse(packet(2))
        for expected, differences in (([packet(2)], 0), ([], 1), ([packet(2, timeUs=42)], 1),
                                      ([packet(2), packet(3)], 1)):
            self.assertEqual(consume([sample], reference=iter(expected)), differences)

    def test_invalid_floats_and_compression(self):
        encoder = zlib.compressobj(wbits=-15)
        raw = encoder.compress(b" " * 33000) + encoder.flush()
        for row in (packet(2,extra=float("inf")), packet(2).replace(b"200", b"1e500"),
                    b"IX\x01"+raw, packet(2,gazeHit=True), packet(2,rightHand={"tracked":False})):
            self.assertIsNone(self.trial.accept(row))


if __name__ == "__main__":
    unittest.main()
