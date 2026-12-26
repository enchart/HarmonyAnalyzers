using System;
using System.Collections.Immutable;
using System.Composition;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCompletionProvider(nameof(HarmonyTargetCompletionProvider), LanguageNames.CSharp)]
[Shared]
public sealed class HarmonyTargetCompletionProvider : CompletionProvider
{
    private const string PropAccessibility = "Accessibility";
    private const string PropKind = "Kind";
    private const string PropDeclaringType = "DeclaringType";
    private const string PropOverloadCount = "OverloadCount";
    private const string PropAccessors = "Accessors";
    private const string PropRequiresMethodType = "RequiresMethodType";

    public override bool ShouldTriggerCompletion(
        SourceText text,
        int caretPosition,
        CompletionTrigger trigger,
        OptionSet options)
    {
        return trigger.Kind switch
        {
            CompletionTriggerKind.Invoke => true,
            CompletionTriggerKind.InvokeAndCommitIfUnique => true,
            CompletionTriggerKind.Insertion => trigger.Character == '"' ||
                                               char.IsLetterOrDigit(trigger.Character) ||
                                               trigger.Character == '_',
            _ => false
        };
    }

    public override async Task ProvideCompletionsAsync(CompletionContext context)
    {
        var cancellationToken = context.CancellationToken;
        var root = await context.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null)
            return;

        if (!TryFindStringLiteralAtPosition(root, context.Position, out var literal, out var contentStart,
                out var contentEnd))
            return;

        if (literal.Parent is not AttributeArgumentSyntax attrArg ||
            attrArg.Parent is not AttributeArgumentListSyntax argList ||
            argList.Parent is not AttributeSyntax attrSyntax ||
            attrSyntax.Parent is not AttributeListSyntax attrList ||
            attrList.Parent is not (TypeDeclarationSyntax or MethodDeclarationSyntax) ||
            !IsPotentialHarmonyPatchAttributeName(attrSyntax.Name))
            return;

        var semanticModel = await context.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel == null)
            return;

        if (!IsHarmonyPatchAttribute(attrSyntax, semanticModel, cancellationToken))
            return;

        if (!IsMethodNameArgument(attrSyntax, attrArg, argList, semanticModel, cancellationToken))
            return;

        var ownerSymbol = semanticModel.GetDeclaredSymbol(attrList.Parent, cancellationToken);
        if (ownerSymbol == null)
            return;

        var spec = HarmonyPatchResolver.ResolvePatchSpecForSymbol(ownerSymbol, semanticModel.Compilation,
            cancellationToken);
        ApplySyntacticFallbackFromAttribute(argList, semanticModel, spec, cancellationToken);

        if (spec.DeclaringType is not INamedTypeSymbol targetType || targetType.TypeKind == TypeKind.Error)
            return;

        var includeMethods = false;
        var includeProperties = false;

        if (!spec.MethodTypeSpecified)
        {
            includeMethods = true;
            includeProperties = true;
        }
        else
            switch (spec.MethodType)
            {
                case HarmonyMethodType.Constructor:
                case HarmonyMethodType.StaticConstructor:
                    return;

                case HarmonyMethodType.Getter:
                case HarmonyMethodType.Setter:
                    includeProperties = true;
                    break;

                default:
                    includeMethods = true;
                    break;
            }

        context.CompletionListSpan = TextSpan.FromBounds(contentStart, contentEnd);

        if (includeMethods)
        {
            var methods =
                HarmonyPatchResolver.EnumerateTargetMethods(targetType, semanticModel.Compilation, cancellationToken);
            foreach (var candidate in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.AddItem(CreateCompletionItem(candidate, false));
            }
        }

        if (includeProperties)
        {
            var properties =
                HarmonyPatchResolver.EnumerateTargetProperties(targetType, semanticModel.Compilation,
                    cancellationToken);
            foreach (var candidate in properties)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (spec.MethodTypeSpecified && spec.MethodType == HarmonyMethodType.Getter && !candidate.HasGetter)
                    continue;

                if (spec.MethodTypeSpecified && spec.MethodType == HarmonyMethodType.Setter && !candidate.HasSetter)
                    continue;

                context.AddItem(CreateCompletionItem(candidate, !spec.MethodTypeSpecified));
            }
        }
    }

    public override Task<CompletionDescription?> GetDescriptionAsync(
        Document document,
        CompletionItem item,
        CancellationToken cancellationToken)
    {
        var props = item.Properties;
        if (!props.TryGetValue(PropKind, out var kind) ||
            !props.TryGetValue(PropDeclaringType, out var declaringType))
            return Task.FromResult<CompletionDescription?>(null);

        props.TryGetValue(PropAccessibility, out var accessibility);
        var prefix = string.IsNullOrEmpty(accessibility) ? string.Empty : accessibility + " ";

        string text;
        if (string.Equals(kind, "property", StringComparison.Ordinal))
        {
            props.TryGetValue(PropAccessors, out var accessors);
            var accessorPart = string.IsNullOrEmpty(accessors) ? string.Empty : " { " + accessors + " }";
            var methodTypeSuffix = string.Empty;
            if (props.TryGetValue(PropRequiresMethodType, out var requiresFlag) &&
                string.Equals(requiresFlag, "true", StringComparison.Ordinal))
            {
                var requiredHint = accessors switch
                {
                    "get; set;" => "MethodType.Getter or MethodType.Setter",
                    "get;" => "MethodType.Getter",
                    "set;" => "MethodType.Setter",
                    _ => "MethodType.Getter or MethodType.Setter"
                };
                methodTypeSuffix = $" - requires {requiredHint}";
            }

            text = $"{prefix}property{accessorPart} on {declaringType}{methodTypeSuffix}";
        }
        else
        {
            var overloadSuffix = string.Empty;
            if (props.TryGetValue(PropOverloadCount, out var countStr) &&
                int.TryParse(countStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) &&
                count > 1)
                overloadSuffix = $" ({count.ToString(CultureInfo.InvariantCulture)} overloads)";

            text = $"{prefix}method on {declaringType}{overloadSuffix}";
        }

        return Task.FromResult<CompletionDescription?>(CompletionDescription.FromText(text));
    }

    private static bool TryFindStringLiteralAtPosition(
        SyntaxNode root,
        int position,
        out LiteralExpressionSyntax literal,
        out int contentStart,
        out int contentEnd)
    {
        literal = null!;
        contentStart = 0;
        contentEnd = 0;

        var token = root.FindToken(position);
        if (!token.IsKind(SyntaxKind.StringLiteralToken) && position > 0)
            token = root.FindToken(position - 1);

        if (!token.IsKind(SyntaxKind.StringLiteralToken) ||
            token.Parent is not LiteralExpressionSyntax lit ||
            !lit.IsKind(SyntaxKind.StringLiteralExpression))
            return false;

        var text = token.Text;
        var prefixLength = text.StartsWith("@\"", StringComparison.Ordinal) ? 2 : 1;
        if (text.Length < prefixLength)
            return false;

        var hasClosingQuote = HasClosingQuote(text, prefixLength);
        contentStart = token.SpanStart + prefixLength;
        contentEnd = hasClosingQuote ? token.Span.End - 1 : token.Span.End;

        if (position < contentStart || position > contentEnd)
            return false;

        literal = lit;
        return true;
    }

    private static bool HasClosingQuote(string text, int prefixLength)
    {
        if (text.Length <= prefixLength || text[text.Length - 1] != '"')
            return false;

        // For regular (non-verbatim) string literals, an odd number of trailing backslashes escapes the quote.
        if (prefixLength == 1)
        {
            var backslashes = 0;
            for (var i = text.Length - 2; i >= prefixLength && text[i] == '\\'; i--)
                backslashes++;

            if ((backslashes & 1) != 0)
                return false;
        }

        return true;
    }

    private static bool IsPotentialHarmonyPatchAttributeName(NameSyntax name)
    {
        var simpleName = name switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax qual => qual.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => null
        };

        return string.Equals(simpleName, "HarmonyPatch", StringComparison.Ordinal) ||
               string.Equals(simpleName, "HarmonyPatchAttribute", StringComparison.Ordinal);
    }

    private static bool IsHarmonyPatchAttribute(
        AttributeSyntax attrSyntax,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var attrType = semanticModel.GetTypeInfo(attrSyntax, cancellationToken).Type as INamedTypeSymbol
                       ?? semanticModel.GetSymbolInfo(attrSyntax, cancellationToken).Symbol?.ContainingType;

        if (attrType == null || attrType.TypeKind == TypeKind.Error)
            return false;

        return string.Equals(
            HarmonySymbols.GetFullMetadataName(attrType),
            HarmonySymbols.HarmonyPatchAttribute,
            StringComparison.Ordinal);
    }

    private static bool IsMethodNameArgument(
        AttributeSyntax attrSyntax,
        AttributeArgumentSyntax attrArg,
        AttributeArgumentListSyntax argList,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        if (attrArg.NameColon != null)
            return string.Equals(attrArg.NameColon.Name.Identifier.ValueText, "methodName", StringComparison.Ordinal);

        if (attrArg.NameEquals != null)
            return string.Equals(attrArg.NameEquals.Name.Identifier.ValueText, "methodName", StringComparison.Ordinal);

        var argIndex = argList.Arguments.IndexOf(attrArg);
        if (argIndex < 0)
            return false;

        var symbolInfo = semanticModel.GetSymbolInfo(attrSyntax, cancellationToken);
        if (symbolInfo.Symbol is IMethodSymbol ctor)
            return argIndex < ctor.Parameters.Length &&
                   ctor.Parameters[argIndex].Type.SpecialType == SpecialType.System_String &&
                   string.Equals(ctor.Parameters[argIndex].Name, "methodName", StringComparison.Ordinal);

        // Disambiguate HarmonyPatch(string typeName, string methodName, ...) when overload resolution is incomplete.
        if (argIndex == 0 && argList.Arguments.Count >= 2)
        {
            var secondArg = argList.Arguments[1];
            if (secondArg.NameColon == null &&
                secondArg.NameEquals == null &&
                semanticModel.GetTypeInfo(secondArg.Expression, cancellationToken).Type?.SpecialType ==
                SpecialType.System_String)
                return false;
        }

        if (symbolInfo.CandidateSymbols.Length > 0)
        {
            foreach (var candidate in symbolInfo.CandidateSymbols)
                if (candidate is IMethodSymbol candidateCtor &&
                    argIndex < candidateCtor.Parameters.Length &&
                    candidateCtor.Parameters[argIndex].Type.SpecialType == SpecialType.System_String &&
                    string.Equals(candidateCtor.Parameters[argIndex].Name, "methodName", StringComparison.Ordinal))
                    return true;

            return false;
        }

        return argIndex is 0 or 1;
    }

    private static void ApplySyntacticFallbackFromAttribute(
        AttributeArgumentListSyntax argList,
        SemanticModel semanticModel,
        MergedPatchSpec spec,
        CancellationToken cancellationToken)
    {
        if (spec.DeclaringType != null && spec.MethodTypeSpecified)
            return;

        foreach (var arg in argList.Arguments)
        {
            if (spec.DeclaringType == null && arg.Expression is TypeOfExpressionSyntax typeOfExpr)
            {
                var resolved = semanticModel.GetTypeInfo(typeOfExpr.Type, cancellationToken).Type;
                if (resolved != null && resolved.TypeKind != TypeKind.Error)
                    spec.DeclaringType = resolved;
            }

            if (!spec.MethodTypeSpecified)
            {
                var exprType = semanticModel.GetTypeInfo(arg.Expression, cancellationToken).Type as INamedTypeSymbol;
                if (exprType != null &&
                    string.Equals(HarmonySymbols.GetFullMetadataName(exprType), HarmonySymbols.MethodTypeEnum,
                        StringComparison.Ordinal))
                {
                    var constVal = semanticModel.GetConstantValue(arg.Expression, cancellationToken);
                    if (constVal.HasValue && constVal.Value != null)
                    {
                        spec.MethodType =
                            (HarmonyMethodType)Convert.ToInt32(constVal.Value, CultureInfo.InvariantCulture);
                        spec.MethodTypeSpecified = true;
                    }
                }
            }
        }
    }

    private static CompletionItem CreateCompletionItem(TargetMemberCandidate candidate, bool requiresMethodTypeHint)
    {
        var kindTag = candidate.Kind == TargetMemberKind.Property
            ? WellKnownTags.Property
            : WellKnownTags.Method;
        var accessibilityTag = GetAccessibilityTag(candidate.Accessibility);
        var tags = ImmutableArray.Create(kindTag, accessibilityTag);

        var kindPrefix = candidate.Kind == TargetMemberKind.Property ? "1_" : "0_";
        var hierarchyPrefix = candidate.IsDeclaredOnTargetType ? "0_" : "1_";
        var sortText = kindPrefix + hierarchyPrefix + candidate.Name;

        var properties = ImmutableDictionary.CreateBuilder<string, string>();
        properties.Add(PropKind, candidate.Kind == TargetMemberKind.Property ? "property" : "method");
        properties.Add(PropAccessibility, FormatAccessibility(candidate.Accessibility));
        properties.Add(PropDeclaringType, candidate.DeclaringTypeName);

        if (candidate.Kind == TargetMemberKind.Property)
        {
            var accessors = (candidate.HasGetter, candidate.HasSetter) switch
            {
                (true, true) => "get; set;",
                (true, false) => "get;",
                (false, true) => "set;",
                _ => string.Empty
            };
            properties.Add(PropAccessors, accessors);
            if (requiresMethodTypeHint)
                properties.Add(PropRequiresMethodType, "true");
        }
        else
            properties.Add(PropOverloadCount, candidate.OverloadCount.ToString(CultureInfo.InvariantCulture));

        return CompletionItem.Create(
            candidate.Name,
            candidate.Name,
            sortText,
            properties.ToImmutable(),
            tags);
    }

    private static string GetAccessibilityTag(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => WellKnownTags.Public,
            Accessibility.Internal => WellKnownTags.Internal,
            Accessibility.Protected => WellKnownTags.Protected,
            Accessibility.ProtectedOrInternal => WellKnownTags.Protected,
            Accessibility.ProtectedAndInternal => WellKnownTags.Private,
            _ => WellKnownTags.Private
        };
    }

    private static string FormatAccessibility(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            Accessibility.Private => "private",
            _ => string.Empty
        };
    }
}