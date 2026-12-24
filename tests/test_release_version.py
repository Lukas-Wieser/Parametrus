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
PROPS = "<Project>\n  <PropertyGroup>\n    <Version>0.1.0</Version>\n  </PropertyGroup>\n</Project>\n"


class ReleaseVersionTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.git("init", "--quiet")
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.com",
                 "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty",
                 "-m", "Initial", "-m",
                 "Co-authored-by: copilot-swe-agent[bot] <198982749+Copilot@users.noreply.github.com>")
        self.props = self.root / "Directory.Build.props"
        self.props.write_text(PROPS, encoding="utf-8")

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, text=True)

    def release(self, increment):
        return subprocess.run(
            [sys.executable, str(SCRIPT), increment, str(self.props)],
            cwd=self.root, capture_output=True, text=True,
        )

    def test_increments_latest_numeric_stable_tag(self):
        for tag in ("v1.9.9", "v1.10.2", "v9.0.0-beta.1", "v99", "v01.0.0"):
            self.git("tag", tag)
        for increment, expected in (("patch", "1.10.3"), ("minor", "1.11.0"), ("major", "2.0.0")):
            with self.subTest(increment=increment):
                self.props.write_text(PROPS, encoding="utf-8")
                result = self.release(increment)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), f"v{expected}")
                self.assertEqual(self.props.read_text(encoding="utf-8"),
                                 PROPS.replace("0.1.0", expected))

    def test_missing_stable_tag_does_not_change_props(self):
        self.git("tag", "v1.0.0-beta.1")
        result = self.release("patch")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("No stable", result.stderr)
        self.assertEqual(self.props.read_text(encoding="utf-8"), PROPS)

    def test_ambiguous_version_does_not_change_props(self):
        self.git("tag", "v1.0.0")
        content = PROPS.replace("</PropertyGroup>", "<Version>2.0.0</Version>\n  </PropertyGroup>")
        self.props.write_text(content, encoding="utf-8")
        result = self.release("patch")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("exactly one", result.stderr)
        self.assertEqual(self.props.read_text(encoding="utf-8"), content)

    def test_unchanged_version_fails(self):
        self.git("tag", "v0.0.9")
        result = self.release("minor")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("already contains version", result.stderr)
        self.assertEqual(self.props.read_text(encoding="utf-8"), PROPS)


if __name__ == "__main__":
    unittest.main()
