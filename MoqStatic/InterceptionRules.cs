using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MoqStatic;

internal static class InterceptionRules
{
    internal static InvocationExpressionSyntax? Body(InvocationExpressionSyntax setup) =>
        setup.ArgumentList.Arguments.FirstOrDefault()?.Expression is ParenthesizedLambdaExpressionSyntax
            { Body: InvocationExpressionSyntax body } ? body : null;

    internal static bool MatchesReturnType(IMethodSymbol setup, IMethodSymbol target) =>
        target.ReturnsVoid ? setup.Arity == 0 :
        setup.Arity == 1 && SymbolEqualityComparer.Default.Equals(target.ReturnType, setup.TypeArguments[0]);

    internal static bool IsMatcher(IMethodSymbol method, INamedTypeSymbol? paramType) =>
        method.Name is "Any" or "Is" && SymbolEqualityComparer.Default.Equals(method.ContainingType, paramType);

    internal static IEnumerable<(IInvocationOperation Matcher, int Index)> DirectMatchers(IInvocationOperation call)
    {
        if (call.Instance is IInvocationOperation receiver &&
            SymbolEqualityComparer.Default.Equals(receiver.Type, call.TargetMethod.ContainingType))
            yield return (receiver, 0);

        // Named arguments follow evaluation order. Extension receivers already occupy ordinal zero.
        foreach (var argument in call.Arguments)
            if (argument.Parameter is { } parameter && argument.Value is IInvocationOperation value &&
                SymbolEqualityComparer.Default.Equals(value.Type, parameter.Type))
                yield return (value, parameter.Ordinal + (call.TargetMethod.IsStatic ? 0 : 1));
    }
}
