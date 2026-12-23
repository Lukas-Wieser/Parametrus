# Legal notes and license

Back to the [README](../README.md).

## Legal notes

- Own implementation; no code, names, icons or UI elements from Grasshopper/McNeel or Trimble products. The feature set
  follows common visual-programming and Tekla API workflows.
- Tekla Open API: the DLLs of the local installation are referenced (NuGet only as a compile fallback) and never
  redistributed. Using the Tekla nodes requires a licensed Tekla Structures installation.
- Third-party libraries: Avalonia, AvaloniaEdit/AvalonEdit, Roslyn (Microsoft.CodeAnalysis), System.Text.Json,
  Microsoft.NETFramework.ReferenceAssemblies (build only) under MIT; xUnit (tests only) under Apache-2.0.
- Tekla, Tekla Structures and Trimble are trademarks of Trimble Inc.; Grasshopper and Rhino are trademarks of Robert
  McNeel & Associates; FreeCAD and Blender are trademarks of their respective owners. These names are used only to
  describe compatibility and import. Parametrus is an independent project, not affiliated with, endorsed or sponsored by
  these companies.

## Acknowledgements

Parametrus is developed by Lukas Wieser with the support of Claude, an AI assistant by Anthropic. XAML hot reload in Debug
builds uses [HotAvalonia](https://github.com/Kira-NT/HotAvalonia) (MIT).

## License

Copyright (c) 2026 Lukas Wieser.

Parametrus is licensed under the [Mozilla Public License 2.0](../LICENSE) (SPDX: `MPL-2.0`). In short: you may use, modify and
distribute Parametrus freely, also commercially. Modified Parametrus files must stay available under the MPL-2.0 when you
distribute them; your own files, node libraries and plugins that merely use Parametrus may be under any license, including
proprietary ones. The MPL-2.0 is compatible with the GPL/LGPL (section 3.3, e.g. for the Blender add-on).

Contributions are welcome, see [CONTRIBUTING.md](../CONTRIBUTING.md). Before your first pull request is merged you sign
the [Contributor License Agreement](../CLA.md) once (a license to the maintainer including the right to relicense; no
transfer of copyright).
