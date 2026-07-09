using DnSpyMac.Engine.Protocol;
using ICSharpCode.Decompiler.CSharp;               // AnnotationExtensions.GetSymbol(AstNode)
using ICSharpCode.Decompiler.CSharp.OutputVisitor; // DecoratingTokenWriter, TokenWriter
using ICSharpCode.Decompiler.CSharp.Syntax;        // AstNode, Identifier, Role, CommentType, LiteralFormat
using ICSharpCode.Decompiler.TypeSystem;           // IEntity, SymbolKind

namespace DnSpyMac.Engine;

/// Decorates the C# output writer to record color + reference runs while it formats.
/// Each token method captures the underlying text-sink offset before and after the base
/// write, so a run's [Start, Start+Len) exactly covers the characters that token emitted.
/// Runs are appended in write order, so Colors/Refs come out sorted by Start and,
/// within Colors, non-overlapping.
public sealed class HighlightingTokenWriter : DecoratingTokenWriter
{
    private readonly System.IO.StringWriter _text;   // the underlying text sink (to read current offset)
    private readonly ReferenceResolver _resolver;
    private readonly Stack<AstNode> _nodes = new();
    public List<ColorRun> Colors { get; } = new();
    public List<RefRun> Refs { get; } = new();

    public HighlightingTokenWriter(TokenWriter inner, System.IO.StringWriter text, ReferenceResolver resolver)
        : base(inner) { _text = text; _resolver = resolver; }

    private int Offset => _text.GetStringBuilder().Length;

    private void Record(string kind, int start)
    {
        if (Offset > start) Colors.Add(new ColorRun(start, Offset - start, kind));
    }

    public override void StartNode(AstNode node) { _nodes.Push(node); base.StartNode(node); }
    public override void EndNode(AstNode node) { base.EndNode(node); if (_nodes.Count > 0) _nodes.Pop(); }

    public override void WriteKeyword(Role role, string keyword)
    { var s = Offset; base.WriteKeyword(role, keyword); Record("keyword", s); }

    public override void WritePrimitiveType(string type)
    { var s = Offset; base.WritePrimitiveType(type); Record("keyword", s); }

    public override void WritePrimitiveValue(object? value, LiteralFormat format = LiteralFormat.None)
    { var s = Offset; base.WritePrimitiveValue(value, format); Record(value is string ? "string" : "number", s); }

    public override void WriteIdentifier(Identifier identifier)
    {
        var s = Offset;
        base.WriteIdentifier(identifier);

        // On this decompiler build the top-of-stack when an identifier is written is already the
        // entity-bearing node (TypeDeclaration / MethodDeclaration / IdentifierExpression / ...),
        // and GetSymbol() returns its entity directly. The `is Identifier` hop is a defensive
        // fallback for traversals that push the bare Identifier token node.
        var node = _nodes.Count > 0 ? _nodes.Peek() : null;
        if (node is Identifier) node = node.Parent;
        var entity = node?.GetSymbol() as IEntity;

        var kind = entity?.SymbolKind switch
        {
            SymbolKind.TypeDefinition => "type",
            SymbolKind.Method or SymbolKind.Constructor or SymbolKind.Operator => "method",
            SymbolKind.Field => "field",
            SymbolKind.Property or SymbolKind.Indexer => "property",
            SymbolKind.Event => "event",
            _ => (string?)null,
        };
        if (kind != null) Colors.Add(new ColorRun(s, Offset - s, kind));
        if (entity != null)
            Refs.Add(new RefRun(s, Offset - s, _resolver.Resolve(entity), entity.FullName));
    }

    public override void WriteComment(CommentType commentType, string content)
    { var s = Offset; base.WriteComment(commentType, content); Record("comment", s); }
}
