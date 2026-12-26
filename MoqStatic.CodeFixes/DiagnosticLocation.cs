using Microsoft.CodeAnalysis;

namespace MoqStatic.CodeFixes;

internal static class DiagnosticLocation
{
    internal static SyntaxNode? FindNode(SyntaxNode root, Diagnostic diagnostic)
    {
        var span = diagnostic.Location.SourceSpan;
        var original = diagnostic.Location.SourceTree;
        if (original == null) return null;

        // A previous fix in the batch may have shifted this diagnostic. Never edit overlapping changes.
        if (original != root.SyntaxTree)
        {
            var offset = 0;
            foreach (var change in root.SyntaxTree.GetChanges(original))
            {
                if (change.Span.Start >= span.End) break;
                if (change.Span.End > span.Start) return null;
                offset += (change.NewText?.Length ?? 0) - change.Span.Length;
            }
            span = new Microsoft.CodeAnalysis.Text.TextSpan(span.Start + offset, span.Length);
        }

        return root.FullSpan.Contains(span) ? root.FindNode(span, getInnermostNodeForTie: true) : null;
    }
}
