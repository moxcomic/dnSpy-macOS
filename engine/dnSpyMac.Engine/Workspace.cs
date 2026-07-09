using dnlib.DotNet;

namespace DnSpyMac.Engine;

/// Holds loaded modules keyed by assembly index. Extended in Task 3/5.
public sealed class Workspace
{
    private readonly List<ModuleDefMD> _modules = new();
    public IReadOnlyList<ModuleDefMD> Modules => _modules;
    public int Add(ModuleDefMD m) { _modules.Add(m); return _modules.Count - 1; }
    public ModuleDefMD ModuleAt(int i) => _modules[i];
}
