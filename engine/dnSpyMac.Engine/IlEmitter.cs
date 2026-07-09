using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using DnSpyMac.Engine.Protocol;
using ICSharpCode.Decompiler;                 // ITextOutput, PlainTextOutput
using ICSharpCode.Decompiler.Disassembler;    // ReflectionDisassembler, OpCodeInfo
using ICSharpCode.Decompiler.Metadata;        // PEFile, MetadataFile
using ICSharpCode.Decompiler.TypeSystem;      // IType, IMember, SymbolKind

namespace DnSpyMac.Engine;

/// Drives ICSharpCode.Decompiler's <see cref="ReflectionDisassembler"/> over a single type and
/// records color + reference runs while it formats, for full parity with the C# path.
///
/// The disassembler writes through an <see cref="ITextOutput"/>. We wrap a real
/// <see cref="PlainTextOutput"/> (so indentation, opcode short-form suffixes, spacing — every
/// formatting nuance — stay byte-identical to ILSpy/dnSpy) and observe the character offsets it
/// produces before/after each call to attribute the emitted span:
///   • <c>WriteReference(OpCodeInfo, …)</c>            → an "il-opcode" ColorRun.
///   • <c>Write(".maxstack"/"// …")</c> at line start  → an "il-directive"/"comment" ColorRun.
///   • <c>WriteReference(module, handle, …, isDefinition:true)</c> for a "."-prefixed token
///     (<c>.class</c>/<c>.method</c>/<c>.field</c>/<c>.property</c>/<c>.event</c>) → an
///     "il-directive" ColorRun plus a member→line map entry (the method-boundary marker).
///   • <c>WriteReference(module, handle, …, isDefinition:false)</c> and the IType/IMember
///     overloads → a RefRun on the operand, resolved to a workspace nodeId when the target is a
///     definition in a loaded module, else Target=null with a display Name.
public static class IlEmitter
{
    public static (string Text, ColorRun[] Colors, RefRun[] Refs, MemberLine[] Members) Emit(
        int moduleIndex, dnlib.DotNet.ModuleDefMD module, dnlib.DotNet.TypeDef td, ReferenceResolver resolver)
    {
        // Prefetch the whole image so the file handle is released immediately (dnlib already holds
        // the file open); the System.Reflection.Metadata token layout matches dnlib's — same file.
        using var pe = new PEFile(module.Location, PEStreamOptions.PrefetchEntireImage);
        var handle = MetadataTokens.TypeDefinitionHandle((int)td.Rid);

        var recorder = new RecordingTextOutput(moduleIndex, resolver);
        var disassembler = new ReflectionDisassembler(recorder, System.Threading.CancellationToken.None);
        disassembler.DisassembleType(pe, handle);

        return (recorder.Text, recorder.Colors.ToArray(), recorder.Refs.ToArray(), recorder.Members.ToArray());
    }
}

/// An <see cref="ITextOutput"/> that delegates all formatting to an inner <see cref="PlainTextOutput"/>
/// writing into a shared StringBuilder, and records color/reference/member runs by watching the
/// StringBuilder length before and after each write. See <see cref="IlEmitter"/> for the mapping.
internal sealed class RecordingTextOutput : ITextOutput
{
    private readonly StringBuilder _sb = new();
    private readonly PlainTextOutput _inner;
    private readonly int _moduleIndex;
    private readonly ReferenceResolver _resolver;
    private readonly HashSet<string> _seenMembers = new(StringComparer.Ordinal);
    private int _line = 1;      // 1-based current line, computed incrementally in CurrentLine()
    private int _scanned;       // offset up to which newlines have been counted into _line

    public List<ColorRun> Colors { get; } = new();
    public List<RefRun> Refs { get; } = new();
    public List<MemberLine> Members { get; } = new();
    public string Text => _sb.ToString();

    public RecordingTextOutput(int moduleIndex, ReferenceResolver resolver)
    {
        _moduleIndex = moduleIndex;
        _resolver = resolver;
        _inner = new PlainTextOutput(new StringWriter(_sb));
    }

    public string IndentationString
    {
        get => _inner.IndentationString;
        set => _inner.IndentationString = value;
    }

    // --- structure/indentation: pure passthrough so PlainTextOutput indents correctly ---
    public void Indent() => _inner.Indent();
    public void Unindent() => _inner.Unindent();
    public void WriteLine() => _inner.WriteLine();
    // Folding markers emit no text; ignoring them keeps offsets exact.
    public void MarkFoldStart(string collapsedText = "...", bool defaultCollapsed = false, bool isDefinition = false) { }
    public void MarkFoldEnd() { }

    public void Write(char ch) => _inner.Write(ch);

    public void Write(string text)
    {
        var lineStart = AtLineStart();
        var start = _sb.Length;
        _inner.Write(text);
        if (lineStart) DetectDirectiveOrComment(text, start);
    }

    // Local references are labels (IL_0000) and parameter/local names — plain text, not navigable.
    public void WriteLocalReference(string text, object reference, bool isDefinition = false)
        => _inner.WriteLocalReference(text, reference, isDefinition);

    public void WriteReference(OpCodeInfo opCode, bool omitSuffix = false)
    {
        var start = _sb.Length;
        _inner.WriteReference(opCode, omitSuffix);
        AddColor("il-opcode", start);
    }

    public void WriteReference(MetadataFile metadata, Handle handle, string text, string protocol = "exec", bool isDefinition = false)
    {
        var start = _sb.Length;
        _inner.WriteReference(metadata, handle, text, protocol, isDefinition);

        // A "."-prefixed definition token is a member/type directive (.class/.method/.field/…):
        // color it and record the member→line boundary. It is not a navigable operand.
        if (isDefinition && text.StartsWith(".", StringComparison.Ordinal))
        {
            AddColor("il-directive", start);
            RecordMember(handle);
            return;
        }

        // Otherwise it is an operand reference to a type/member.
        var kind = OperandColorKind(handle.Kind);
        if (kind != null) AddColor(kind, start);
        AddRef(start, ResolveHandle(handle), text);
    }

    public void WriteReference(IType type, string text, bool isDefinition = false)
    {
        var start = _sb.Length;
        _inner.WriteReference(type, text, isDefinition);
        AddColor("type", start);
        AddRef(start, _resolver.Resolve(type.GetDefinition()), text);
    }

    public void WriteReference(IMember member, string text, bool isDefinition = false)
    {
        var start = _sb.Length;
        _inner.WriteReference(member, text, isDefinition);
        var kind = member.SymbolKind switch
        {
            SymbolKind.Method or SymbolKind.Constructor or SymbolKind.Operator or SymbolKind.Destructor => "method",
            SymbolKind.Field => "field",
            SymbolKind.Property or SymbolKind.Indexer => "property",
            SymbolKind.Event => "event",
            _ => (string?)null,
        };
        if (kind != null) AddColor(kind, start);
        AddRef(start, _resolver.Resolve(member.MemberDefinition), text);
    }

    // --- recording helpers ---

    // Attribute [firstNonWhitespace(start) .. end) — skipping any indentation PlainTextOutput
    // prepended when the token opened a line — so the run covers exactly the rendered token.
    private void AddColor(string kind, int start)
    {
        var from = SkipIndent(start);
        var len = _sb.Length - from;
        if (len > 0) Colors.Add(new ColorRun(from, len, kind));
    }

    private void AddRef(int start, string? target, string name)
    {
        var from = SkipIndent(start);
        var len = _sb.Length - from;
        if (len > 0) Refs.Add(new RefRun(from, len, target, name));
    }

    private int SkipIndent(int from)
    {
        var i = from;
        while (i < _sb.Length && (_sb[i] == ' ' || _sb[i] == '\t')) i++;
        return i;
    }

    private void DetectDirectiveOrComment(string text, int start)
    {
        var t = text.TrimStart();
        if (t.Length == 0) return;
        var from = SkipIndent(start);
        if (t.StartsWith("//", StringComparison.Ordinal))
        {
            var len = _sb.Length - from;
            if (len > 0) Colors.Add(new ColorRun(from, len, "comment"));
        }
        else if (t[0] == '.' && t.Length > 1 && char.IsLetter(t[1]))
        {
            var w = 1;
            while (w < t.Length && char.IsLetterOrDigit(t[w])) w++;
            Colors.Add(new ColorRun(from, w, "il-directive"));
        }
    }

    private void RecordMember(Handle handle)
    {
        var tok = (uint)MetadataTokens.GetToken(handle);
        var nodeId = handle.Kind == HandleKind.TypeDefinition
            ? NodeId.Type(_moduleIndex, tok)
            : NodeId.Member(_moduleIndex, tok);
        if (_seenMembers.Add(nodeId))
            Members.Add(new MemberLine(nodeId, CurrentLine()));
    }

    // A definition handle in the disassembled module maps to a workspace nodeId; a reference
    // handle (TypeRef/MemberRef/TypeSpec/MethodSpec) points outside/through it → external (null).
    private string? ResolveHandle(Handle handle) => handle.Kind switch
    {
        HandleKind.TypeDefinition => NodeId.Type(_moduleIndex, (uint)MetadataTokens.GetToken(handle)),
        HandleKind.MethodDefinition or HandleKind.FieldDefinition
            or HandleKind.PropertyDefinition or HandleKind.EventDefinition
            => NodeId.Member(_moduleIndex, (uint)MetadataTokens.GetToken(handle)),
        _ => null,
    };

    private static string? OperandColorKind(HandleKind kind) => kind switch
    {
        HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification => "type",
        HandleKind.MethodDefinition or HandleKind.MethodSpecification => "method",
        HandleKind.FieldDefinition => "field",
        _ => null, // MemberReference is ambiguous (method or field) — leave uncolored, still a RefRun
    };

    private bool AtLineStart() => _sb.Length == 0 || _sb[_sb.Length - 1] == '\n';

    private int CurrentLine()
    {
        while (_scanned < _sb.Length)
        {
            if (_sb[_scanned] == '\n') _line++;
            _scanned++;
        }
        return _line;
    }
}
