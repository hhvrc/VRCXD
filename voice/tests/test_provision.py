import contextlib
import hashlib
import io
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from vrcxd_voice import provision
from vrcxd_voice.provision import MODELS, Model


class ProvisionTests(unittest.TestCase):
    def run_with(self, content: bytes, expected: bytes) -> tuple[bool, bool]:
        model = Model("org/repo", "abc", ("model.bin",), "model.bin", hashlib.sha256(expected).hexdigest(), "1 B")

        def download(repo_id, revision, local_dir, allow_patterns, token):
            self.assertEqual((repo_id, revision, allow_patterns, token), ("org/repo", "abc", ["model.bin"], False))
            Path(local_dir).mkdir()
            Path(local_dir, "model.bin").write_bytes(content)

        with (
            tempfile.TemporaryDirectory() as root,
            mock.patch.dict(MODELS, {"m": model}),
            contextlib.redirect_stdout(io.StringIO()),
            contextlib.redirect_stderr(io.StringIO()),
        ):
            done = provision.provision("m", Path(root), download)
            return done, Path(root, "m", "model.bin").exists()

    def test_the_pinned_weights_are_kept(self):
        self.assertEqual(self.run_with(b"weights", b"weights"), (True, True))

    def test_other_weights_are_deleted(self):
        self.assertEqual(self.run_with(b"tampered", b"weights"), (False, False))

    def test_every_model_is_pinned(self):
        for name, model in MODELS.items():
            with self.subTest(name):
                self.assertRegex(model.revision, r"^[0-9a-f]{40}$")
                self.assertRegex(model.sha256, r"^[0-9a-f]{64}$")
