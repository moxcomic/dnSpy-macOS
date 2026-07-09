using DnSpyMac.Engine;
using dnlib.DotNet;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class ReferenceResolverTests
{
    private static string Fixture => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        "fixtures", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));

    [Fact]
    public void Resolves_loaded_type_to_nodeId_and_external_to_null()
    {
        var ws = new Workspace();
        var module = ModuleDefMD.Load(Fixture);
        var i = ws.Add(module);
        var resolver = new ReferenceResolver(ws);

        var decompiler = new CSharpDecompiler(Fixture,
            new DecompilerSettings(LanguageVersion.CSharp10_0) { ThrowOnAssemblyResolveErrors = false });
        var ts = decompiler.TypeSystem;
        var playerController = ts.MainModule.TypeDefinitions.Single(t => t.Name == "PlayerController");
        var systemObject = ts.FindType(KnownTypeCode.Object).GetDefinition()!;

        Assert.Equal(NodeId.Type(i, playerController.MetadataToken.IsNil ? 0u
            : (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(playerController.MetadataToken)),
            resolver.Resolve(playerController));
        Assert.Null(resolver.Resolve(systemObject)); // System.Object lives in a non-loaded assembly
    }

    [Fact]
    public void Ambiguous_duplicate_assembly_resolves_to_null()
    {
        // The same assembly loaded twice gives two workspace modules with identical full identity.
        // Resolving an entity from that assembly is ambiguous — it must yield null (no nodeId),
        // not a wrong index, so navigation never silently jumps into the wrong loaded copy.
        var ws = new Workspace();
        ws.Add(ModuleDefMD.Load(Fixture));
        ws.Add(ModuleDefMD.Load(Fixture));
        var resolver = new ReferenceResolver(ws);

        var decompiler = new CSharpDecompiler(Fixture,
            new DecompilerSettings(LanguageVersion.CSharp10_0) { ThrowOnAssemblyResolveErrors = false });
        var playerController = decompiler.TypeSystem.MainModule.TypeDefinitions.Single(t => t.Name == "PlayerController");

        Assert.Null(resolver.Resolve(playerController));
    }
}
