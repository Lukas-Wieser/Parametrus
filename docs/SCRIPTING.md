# Scripts and own nodes

C# and Python inside a graph, and node libraries as plugin DLLs. Back to the [README](../README.md).

## Script nodes (C# and Python)

*Script › Code › C# Script* and *Python Script* run your own code. Both open the same code editor (Ctrl+double-click,
F2 or right-click → *Edit code…*):

- **Ports** on the left: name, type (`object`, `double`, `int`, `bool`, `string`, `Point3`, `Vector3`, `Line3`, `Plane3`,
  `Polyline3`, `Interval` or a full .NET name, e.g. `Tekla.Structures.Model.Beam`), access Item/List/Tree. Wires are
  kept by port name when you change them.
- **Code** on the right with syntax highlighting: inputs are variables, outputs are assigned (`result = a + b`).
  Print → output *Log*, `Warn(...)`/`Error(...)` flag the node.
- **Check (F5)** lists errors with line numbers (double-click jumps there); *Apply* runs the node, *OK* (Ctrl+Enter)
  applies and closes. Every *Apply* is one undo step.
- **Security:** scripts run with full rights. When opening a file with scripts Parametrus asks first; with "No" they stay
  blocked (right-click → *Allow this script to run*).

| | C# Script | Python Script |
|---|---|---|
| Engine | Roslyn, latest C# version, compiled to .NET | IronPython 3.4, embedded (no Python installation) |
| Output to Log | `Print(...)` | `print(...)` |
| List / Tree input | `List<T>` / `DataTree` | Python list / `DataTree` |
| Extra code | `using` lines at the top; methods/classes below `// ---- members ----` | `import`, `def`, `class` anywhere |
| Speed | fast (compiled) | slower, fine for small to medium data |
| Limits | – | Python 3.4 syntax (no f-strings), no numpy, standard library not shipped (see below) |

Both work without a connected host program and on Windows and Linux.

### C# details

- Typed code with the full .NET and host API (e.g. Tekla Open API); errors are found by the compiler before the run.
- **Editing the stair tower:** right-click *Stair Tower Layout* → *Open as editable C# script…* replaces the node by a
  script node with the same code, ports, values and wires.

### Python details

- `Iteration` is the run index. Inputs are converted to the port type first. A list of lists assigned to a Tree
  output becomes one branch per sub-list. `Point3`, `Vector3`, `Line3`, `Plane3`, `Polyline3`, `Interval`, `DataTree`,
  `DataPath` need no import; .NET via `import System` / `import clr`.
- **Modules:** only the modules built into IronPython work out of the box (`math`, `cmath`, `re`, `time`, `itertools`,
  `sys`, …). The pure-Python standard library (`json`, `random`, `datetime`, `collections`, `functools`, …; PSF
  licence) is not shipped: point the environment variable `PARAMETRUS_PYTHONPATH` to its `Lib` folder (e.g. from the
  IronPython 3.4 release) or put modules into a folder `python-lib` next to the Parametrus executable. For .NET equivalents
  use `import System` (e.g. `System.Random`). C extensions such as numpy do not work.

## Own nodes (C#)

```csharp
[Node("my.offsetpoints", "Offset Points", "My Tools", "Geometry", Description = "...")]
public sealed class OffsetPointsNode : Node
{
    protected override void DefinePorts()
    {
        AddInput<Point3>("Points", "P", "Points", Access.List);
        AddInput<double>("Distance", "D", "Offset", Access.Item, 100.0);
        AddOutput<Point3>("Result", "R", "Moved points", Access.List);
    }

    protected override void Solve(SolveAccess da)
    {
        var d = da.Get<double>(1);
        da.SetList(0, da.GetList<Point3>(0).Select(p => new Point3(p.X, p.Y, p.Z + d)));
    }
}
```

`Get<T>` skips the iteration with a warning when a required input is missing. For Tekla objects with tracking, derive
from `TeklaBakeNode<T>` and implement only `DefineInputs()` + `Build()`. Put the compiled DLL into `plugins/`.
