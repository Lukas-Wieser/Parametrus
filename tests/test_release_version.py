# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "release-version.py"


class ReleaseVersionTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.git("init", "--quiet")
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.com",
                 "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Initial")

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, text=True)

    def release(self, increment):
        return subprocess.run(
            [sys.executable, str(SCRIPT), increment],
            cwd=self.root, capture_output=True, text=True,
        )

    def commit(self):
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.com",
                 "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Next")

    def test_increments_latest_numeric_stable_tag(self):
        for tag in ("v1.9.9", "v1.10.2", "v9.0.0-beta.1", "v99", "v01.0.0"):
            self.git("tag", tag)
        self.commit()
        for increment, expected in (("patch", "v1.10.3"), ("minor", "v1.11.0"), ("major", "v2.0.0")):
            with self.subTest(increment=increment):
                result = self.release(increment)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), expected)

    def test_missing_stable_tag_fails(self):
        self.git("tag", "v1.0.0-beta.1")
        self.commit()
        result = self.release("patch")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("No stable", result.stderr)

    def test_released_commit_is_not_released_again(self):
        self.git("tag", "v1.0.0")
        result = self.release("patch")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("already released as v1.0.0", result.stderr)


if __name__ == "__main__":
    unittest.main()
