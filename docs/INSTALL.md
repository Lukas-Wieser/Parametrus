# Installation, updates, Linux

Back to the [README](../README.md).

## Updates and installer

*Help → Updates → Check now…* asks the GitHub releases of this repository (one anonymous request, nothing is sent about you)
and shows the release notes with a **Download** button; Parametrus never downloads or installs anything by itself. At start
the check runs at most once a day. Switch it off under *Help → Updates → Check at start* or with the environment
variable `PARAMETRUS_NO_UPDATE_CHECK=1`. *Update channel*: Stable (releases only) or Beta (also pre-releases).

Windows releases contain an installer (`parametrus-v<version>_win-x64-setup.exe`, Inno Setup, `installer/parametrus.iss`) that asks
for **all users** (Program Files, admin rights) or **this user only** (`%LocalAppData%\Programs\Parametrus`, no admin rights).
Close Parametrus before updating and start it after Tekla. The FreeCAD/Blender bridges are updated by Parametrus itself at the
next start.

To make a stable release, run **Actions → Create release** on the default branch and select `patch`, `minor`, or
`major`. The workflow increments the highest stable `vX.Y.Z` tag, commits the new version to `Directory.Build.props`,
and pushes the commit and tag together. It builds the Windows zip, installer and `SHA256SUMS` as a draft GitHub Release;
review and publish the draft to make it visible to the update checker.

The Actions token needs permission to write repository contents, including the default branch and tags. Branch protection
or tag rules can reject the push; the action does not bypass them. Token-authenticated pushes do not trigger ordinary
push workflows (including CI), so check the release commit separately. If packaging fails after the tag is pushed, rerun
the failed release job instead of starting another version bump.

Alternatively, push a tag `vX.Y.Z` (or `vX.Y.Z-beta.1` for a pre-release) to use the existing *Release* workflow.
This route does not update `Directory.Build.props`. Locally: `tools\make-release.ps1 -Version X.Y.Z`.

## Linux

On Linux Parametrus (target `net8.0`) runs with the hosts FreeCAD and Blender: same graphs, nodes and bridges as on Windows,
same editor features.

```bash
dotnet build src/Parametrus -c Release   # on Linux net8.0 only
src/Parametrus/bin/Release/net8.0/Parametrus --host freecad examples/my-graph.prmtrs
# self-contained package (no installed .NET needed):
dotnet publish src/Parametrus -c Release -f net8.0 -r linux-x64 --self-contained
```

- The host program is searched via `PARAMETRUS_FREECAD_EXE` / `PARAMETRUS_BLENDER_EXE`, `/usr/bin`, `/usr/local/bin`, Snap,
  Flatpak, `PATH` and AppImages in `~/Applications` or `~/Downloads`.
- On Windows there are net48 (with Tekla) and net8.0 (without Tekla) builds.
- Headless check: `xvfb-run Parametrus --host freecad --screenshot out.png graph.prmtrs` loads, solves and saves an image of the window.
- User settings and the component library live in `~/.config/Parametrus` (`%AppData%\Parametrus` on Windows).

## Formerly "Nodus"

The program was called **Nodus** until December 2026. What changed and what still works:

| | before | now |
|---|---|---|
| Project file | `.nodus` | `.prmtrs` |
| Custom node file | `.nodusc` | `.prmtrsc` |
| Settings folder | `%AppData%\Nodus` | `%AppData%\Parametrus` (the old folder is copied once at the first start and left untouched) |
| Command line tools | `nodus-cli`, `nodus-mcp` | `parametrus-cli`, `parametrus-mcp` |
| Environment variables | `NODUS_*` | `PARAMETRUS_*` (the old names are still read) |
| FreeCAD / Blender addon | `NodusBridge` / `nodus_bridge` | `ParametrusBridge` / `parametrus_bridge` (the old addon folder is removed when the new one is installed) |

Old `.nodus` and `.nodusc` files (and the old format names `nodus-graph` / `nodus-component` inside them) are still opened; new
files are written with the new names. The properties that the bridges store on FreeCAD and Blender objects (`NodusShareKey`,
`NodusKey`, `NodusProfile`, `nodus_kind` ...) keep their names so that models made before the rename are still recognised.
