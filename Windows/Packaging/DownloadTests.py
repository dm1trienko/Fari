"""Reproduce the Windows curl failure without any network requests."""
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from Download import download


class DownloadTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.target = Path(root.name) / "asset"
        self.target.write_bytes(b"previous")
        self.parts = []

    def simulate(self, results):
        def curl(args):
            part = Path(args[args.index("-o") + 1])
            self.assertFalse(part.exists())
            self.parts.append(part)
            status, data = next(results)
            part.write_bytes(data)
            return subprocess.CompletedProcess(args, status)
        with patch("Download.subprocess.run", side_effect=curl), patch("Download.time.sleep"):
            download("https://example.invalid/fixture", self.target, lambda file: file.read_bytes() == b"complete")

    def test_native_crash(self):
        self.simulate(iter([(0xC0000005, b"partial"), (0, b"complete")]))
        self.assertEqual(len(set(self.parts)), 2)
        self.assertEqual(self.target.read_bytes(), b"complete")

    def test_wrong_digest(self):
        with self.assertRaisesRegex(RuntimeError, "checksum"):
            self.simulate(iter([(0, b"invalid")]))
        self.assertEqual(self.target.read_bytes(), b"previous")

    def test_bounded_retries(self):
        with self.assertRaises(subprocess.CalledProcessError):
            self.simulate(iter([(28, b"truncated")] * 3))
        self.assertEqual(self.target.read_bytes(), b"previous")
        self.assertEqual(list(self.target.parent.iterdir()), [self.target])


if __name__ == "__main__":
    unittest.main()
