import tempfile
import unittest
from pathlib import Path
from scripts.compare_images import compare


class PairTests(unittest.TestCase):
    def test_pair_by_digest_not_row_order(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            header = "digest,family,prediction\n"
            for name in ("cnn_ce", "resnet_ce", "imagenet_ce"):
                folder = root / "results/malimg" / name
                folder.mkdir(parents=True)
                path = folder / "predictions.csv"
                path.write_text(header + ("b,y,z\na,x,x\n" if name == "imagenet_ce" else "a,x,y\nb,y,y\n"))
            self.assertEqual(compare(root)["resnet_ce"], dict(both=0, improved=1, regressed=1, neither=0))
            for rows in ("b,y,z\n", "b,y,z\nb,x,x\n", "a,z,x\nb,y,y\n"):
                path.write_text(header + rows)
                with self.assertRaises(ValueError):
                    compare(root)
