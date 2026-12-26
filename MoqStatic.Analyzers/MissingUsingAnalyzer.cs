using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace MoqStatic;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MissingUsingAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor MissingUsing = new(
        "MOQS005", "Dispose the mock scope",
        "Use 'using' to restore the mock when the scope ends",
        "MoqStatic", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [MissingUsing];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var scope = start.Compilation.GetTypeByMetadataName("MoqStatic.Generated.MockScope");
            if (scope == null) return;

            start.RegisterOperationAction(ctx =>
            {
                var variable = (IVariableDeclaratorOperation)ctx.Operation;
                if (variable.Syntax is not VariableDeclaratorSyntax
                    { Parent.Parent: LocalDeclarationStatementSyntax declaration } ||
                    declaration.UsingKeyword != default || variable.Initializer == null ||
                    !CreatesScope(variable.Initializer.Value, scope) ||
                    HasOwner(variable, variable.Symbol, ctx.CancellationToken)) return;

                ctx.ReportDiagnostic(Diagnostic.Create(MissingUsing, variable.Syntax.GetLocation()));
            }, OperationKind.VariableDeclarator);

            start.RegisterOperationAction(ctx =>
            {
                var statement = (IExpressionStatementOperation)ctx.Operation;
                if (statement.Syntax is not ExpressionStatementSyntax syntax) return;
                var value = statement.Operation;
                if (value is ISimpleAssignmentOperation assignment)
                {
                    if (assignment.Target is ILocalReferenceOperation local)
                    {
                        if (!CreatesScope(assignment.Value, scope) ||
                            HasOwner(assignment, local.Local, ctx.CancellationToken)) return;
                    }
                    else if (assignment.Target is not IDiscardOperation) return;
                    value = assignment.Value;
                }

                if (CreatesScope(value, scope))
                    ctx.ReportDiagnostic(Diagnostic.Create(MissingUsing, syntax.Expression.GetLocation()));
            }, OperationKind.ExpressionStatement);
        });
    }

    private static bool CreatesScope(IOperation? operation, INamedTypeSymbol scope) => operation switch
    {
        IConversionOperation { OperatorMethod: null } conversion => CreatesScope(conversion.Operand, scope),
        IParenthesizedOperation parens => CreatesScope(parens.Operand, scope),
        IConditionalOperation conditional => CreatesScope(conditional.WhenTrue, scope) || CreatesScope(conditional.WhenFalse, scope),
        ISwitchExpressionOperation selection => selection.Arms.Any(a => CreatesScope(a.Value, scope)),
        IInvocationOperation invocation when SymbolEqualityComparer.Default.Equals(invocation.Type, scope) =>
            !SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, scope) ||
            CreatesScope(invocation.Instance, scope),
        _ => false
    };

    private static bool HasOwner(IOperation creation, ILocalSymbol local, CancellationToken token)
    {
        var block = creation.Parent;
        while (block != null && block is not IBlockOperation) block = block.Parent;
        if (block == null) return false;

        foreach (var use in block.Descendants().OfType<ILocalReferenceOperation>())
        {
            token.ThrowIfCancellationRequested();
            if (use.Syntax.SpanStart < creation.Syntax.Span.End ||
                !SymbolEqualityComparer.Default.Equals(use.Local, local)) continue;
            IOperation value = use;
            while (value.Parent is IConversionOperation { OperatorMethod: null } or IParenthesizedOperation)
                value = value.Parent;

            if (value.Parent is ISimpleAssignmentOperation next && next.Target == value)
                return false;
            if (value.Parent is IReturnOperation or IUsingOperation ||
                value.Parent is IConditionalAccessOperation { WhenNotNull: IInvocationOperation { TargetMethod.Name: "Dispose" or "Restore" } } ||
                value.Parent is IInvocationOperation { TargetMethod.Name: "Dispose" or "Restore" } call && call.Instance == value ||
                value.Parent is IVariableInitializerOperation &&
                value.Syntax.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>()?.UsingKeyword.IsKind(SyntaxKind.UsingKeyword) == true)
                return true;
        }

        return false;
    }
}
