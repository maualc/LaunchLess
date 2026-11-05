"""Offline regression checks for LauncherLess's Nile v1.2.0 hardening."""
import os
import tempfile
import unittest
from unittest.mock import Mock

from nile.downloading.manager import validate_manifest_path
from nile.downloading.worker import DownloadWorker


class NileSafetyChecks(unittest.TestCase):
    def test_manifest_paths_must_stay_under_installation(self):
        with tempfile.TemporaryDirectory() as root:
            validate_manifest_path(root, "subdir/game.exe")
            for path in ("../outside", "sub/../../outside", "C:/outside", "C:outside", "//server/share/file", "sub/file:stream", "sub//file", ""):
                with self.subTest(path=path), self.assertRaises(ValueError):
                    validate_manifest_path(root, path)

    def test_http_failure_is_not_reported_as_success(self):
        with tempfile.TemporaryDirectory() as root:
            session = Mock()
            session.session.get.return_value.raise_for_status.side_effect = OSError("synthetic HTTP error")
            worker = DownloadWorker("https://example.invalid/file", Mock(path="game.exe"), root, session, Mock())
            with self.assertRaises(OSError):
                worker.get_file(os.path.join(root, "game.exe"))

    def test_checksum_failure_is_not_reported_as_success(self):
        with tempfile.TemporaryDirectory() as root:
            worker = DownloadWorker("https://example.invalid/file", Mock(path="game.exe"), root, Mock(), Mock())
            worker.get_file = Mock()
            worker.verify_downloaded_file = Mock(return_value=False)
            with self.assertRaises(OSError):
                worker.execute()


if __name__ == "__main__":
    unittest.main()
