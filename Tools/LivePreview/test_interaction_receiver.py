"""Run with python -B Tools/LivePreview/test_interaction_receiver.py."""
import json
import unittest
import zlib

from interaction_receiver import Trial, parse


def packet(seq, kind="sample", **fields):
    data = dict(trial="a"*32, schema="roomxr.interaction.v1", simulated=True,
                seq=seq, kind=kind, timeUs=seq*100, dropped=0)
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


if __name__ == "__main__":
    unittest.main()
