# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Print the next release tag, counted from the latest stable Git tag."""

import argparse
import re
import subprocess
import sys


STABLE = re.compile(r"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)")


def next_version(tags, increment):
    stable = []
    for tag in tags:
        match = STABLE.fullmatch(tag)
        if match:
            stable.append(tuple(map(int, match.groups())))
    if not stable:
        raise ValueError("No stable vX.Y.Z tag exists; create one before running a manual release.")

    major, minor, patch = max(stable)
    if increment == "major":
        major, minor, patch = major + 1, 0, 0
    elif increment == "minor":
        minor, patch = minor + 1, 0
    elif increment == "patch":
        patch += 1
    else:
        raise ValueError(f"Unknown increment: {increment}")
    tag = f"v{major}.{minor}.{patch}"
    if tag in tags:
        raise ValueError(f"Tag {tag} already exists.")
    return tag


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("increment", choices=("patch", "minor", "major"))
    args = parser.parse_args()
    try:
        tags = subprocess.check_output(["git", "tag", "--list"], text=True).splitlines()
        released = subprocess.check_output(["git", "tag", "--points-at", "HEAD"], text=True).splitlines()
        released = [t for t in released if STABLE.fullmatch(t)]
        if released:
            raise ValueError(f"This commit is already released as {released[0]}; merge something first.")
        tag = next_version(tags, args.increment)
    except (OSError, subprocess.CalledProcessError, ValueError) as error:
        print(f"Release version error: {error}", file=sys.stderr)
        return 1
    print(tag)
    return 0


if __name__ == "__main__":
    sys.exit(main())
