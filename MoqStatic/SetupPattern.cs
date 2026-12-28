using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MoqStatic;

// The test expression is unbound. Reject a service signature only when the syntax rules it out.
internal sealed class SetupPattern(InvocationExpressionSyntax call, SimpleNameSyntax name, bool matchParamTypes)
{
    internal bool Matches(IMethodSymbol method, SemanticModel model, int position)
    {
        if (name is GenericNameSyntax generic)
        {
            var types = generic.TypeArgumentList.Arguments;
            if (types.Count != method.Arity) return false;
            for (var i = 0; i < types.Count; i++)
                if (!MatchesType(types[i], method.TypeArguments[i], model, position)) return false;
        }

        var receiver = (call.Expression as MemberAccessExpressionSyntax)?.Expression;
        var typeOnly = receiver is PredefinedTypeSyntax or AliasQualifiedNameSyntax;
        var valueOnly = receiver is LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax
            or InvocationExpressionSyntax or ElementAccessExpressionSyntax or ObjectCreationExpressionSyntax
            or ParenthesizedExpressionSyntax;

        // Both collection.Find(filter) and Extensions.Find(collection, filter) can target the same method.
        if (method.IsExtensionMethod && receiver != null && !typeOnly &&
            MatchesValue(receiver, method.Parameters[0].Type, model, position) &&
            MatchesArguments(method, 1, model, position)) return true;

        if (method.IsStatic ? valueOnly : typeOnly) return false;
        if (!method.IsStatic && receiver != null && !MatchesValue(receiver, method.ContainingType, model, position))
            return false;
        return MatchesArguments(method, 0, model, position);
    }

    private bool MatchesArguments(IMethodSymbol method, int offset, SemanticModel model, int position)
    {
        var arguments = call.ArgumentList.Arguments;
        var parameters = method.Parameters;
        var count = parameters.Length - offset;
        var variadic = count > 0 && parameters[parameters.Length - 1].IsParams;
        if (!variadic && arguments.Count > count) return false;

        var required = 0;
        for (var i = offset; i < parameters.Length; i++)
            if (!parameters[i].IsOptional && !parameters[i].IsParams) required++;
        if (arguments.Count < required) return false;

        var positional = offset;
        var reordered = false;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (!argument.RefKindKeyword.IsKind(SyntaxKind.None)) return false;

            var index = i + offset;
            if (argument.NameColon is { } named)
            {
                index = offset;
                while (index < parameters.Length && parameters[index].Name != named.Name.Identifier.ValueText)
                    index++;
                if (index == parameters.Length || index < positional) return false;
                reordered |= index != i + offset;
            }
            else
            {
                if (reordered) return false;
                positional = index + 1;
                if (index >= parameters.Length) index = parameters.Length - 1; // Expanded params.
            }

            var parameter = parameters[index];
            if (!parameter.IsOptional && !parameter.IsParams) required--;

            if (parameter.IsParams)
            {
                // A params array accepts the array itself or individual elements. A params collection
                // may have a custom builder; leave its element conversion to the test compiler.
                if (parameter.Type is not IArrayTypeSymbol array ||
                    MatchesValue(argument.Expression, array.ElementType, model, position)) continue;
                if (arguments.Count > count) return false;
            }
            if (!MatchesValue(argument.Expression, parameter.Type, model, position)) return false;
        }

        return required == 0;
    }

    private bool MatchesValue(ExpressionSyntax expression, ITypeSymbol target, SemanticModel model, int position)
    {
        while (expression is ParenthesizedExpressionSyntax parens) expression = parens.Expression;

        // Only speculate on expressions whose meaning does not depend on test imports or locals.
        // Roslyn handles constant narrowing, nullability, boxing and user-defined conversions.
        if (IsConstant(expression))
            return model.ClassifyConversion(position, expression, target).IsImplicit;

        if (expression is CastExpressionSyntax cast && KnownType(cast.Type))
        {
            // The operand might be a test local. A constant default also leaves narrowing conversions open.
            return model.ClassifyConversion(position, SyntaxFactory.DefaultExpression(cast.Type), target).IsImplicit;
        }

        // MOQS004 requires a direct matcher to have the exact parameter type.
        if (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } &&
            access.Name is GenericNameSyntax { Identifier.ValueText: "Any" or "Is" } matcher &&
            matcher.TypeArgumentList.Arguments.Count == 1 &&
            ((matchParamTypes && access.Expression is IdentifierNameSyntax { Identifier.ValueText: "Param" }) ||
             access.Expression.ToString() is "global::MoqStatic.Generated.Param" or "MoqStatic.Generated.Param"))
            return MatchesType(matcher.TypeArgumentList.Arguments[0], target, model, position);

        return true;
    }

    private static bool IsConstant(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } prefix =>
            prefix.Kind() is SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryMinusExpression
                or SyntaxKind.BitwiseNotExpression or SyntaxKind.LogicalNotExpression,
        DefaultExpressionSyntax d => KnownType(d.Type),
        CastExpressionSyntax { Expression: LiteralExpressionSyntax } c => KnownType(c.Type),
        _ => false
    };

    private static bool MatchesType(TypeSyntax syntax, ITypeSymbol target, SemanticModel model, int position)
    {
        // A simple name can be an alias. Written type arguments still constrain the generic name and arity.
        if (syntax is QualifiedNameSyntax qualified) syntax = qualified.Right;
        if (syntax is GenericNameSyntax generic)
        {
            if (target is not INamedTypeSymbol named) return false;
            named = named.TupleUnderlyingType ?? named;
            if (generic.Identifier.ValueText != named.Name || generic.Arity != named.Arity) return false;
            for (var i = 0; i < named.Arity; i++)
                if (!MatchesType(generic.TypeArgumentList.Arguments[i], named.TypeArguments[i], model, position))
                    return false;
            return true;
        }

        if (!KnownType(syntax)) return true;
        var type = model.GetSpeculativeTypeInfo(position, syntax, SpeculativeBindingOption.BindAsTypeOrNamespace).Type;
        return type == null || type.TypeKind == TypeKind.Error || SymbolEqualityComparer.Default.Equals(type, target);
    }

    private static bool KnownType(TypeSyntax type) => type switch
    {
        PredefinedTypeSyntax => true,
        ArrayTypeSyntax array => KnownType(array.ElementType),
        NullableTypeSyntax nullable => KnownType(nullable.ElementType),
        _ => false
    };
}
