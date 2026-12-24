# Copyright (c) 2026 Lukas Wieser
# SPDX-License-Identifier: MPL-2.0
#
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Update the default version from the latest stable Git tag."""

import argparse
from pathlib import Path
import re
import subprocess
import sys


def next_version(tags, increment):
    stable = []
    for tag in tags:
        match = re.fullmatch(r"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", tag)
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


def update_version(path, tag):
    content = path.read_text(encoding="utf-8")
    updated, count = re.subn(
        r"(?m)^([ \t]*)<Version>[^<]*</Version>([ \t]*)$",
        lambda match: f"{match.group(1)}<Version>{tag[1:]}</Version>{match.group(2)}",
        content,
    )
    if count != 1:
        raise ValueError(f"Expected exactly one <Version> element in {path}, found {count}.")
    if updated == content:
        raise ValueError(f"{path} already contains version {tag[1:]}; no version commit can be created.")
    path.write_text(updated, encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("increment", choices=("patch", "minor", "major"))
    parser.add_argument("props", type=Path)
    args = parser.parse_args()
    try:
        tags = subprocess.check_output(["git", "tag", "--list"], text=True).splitlines()
        tag = next_version(tags, args.increment)
        update_version(args.props, tag)
    except (OSError, subprocess.CalledProcessError, ValueError) as error:
        print(f"Release version error: {error}", file=sys.stderr)
        return 1
    print(tag)
    return 0


if __name__ == "__main__":
    sys.exit(main())
