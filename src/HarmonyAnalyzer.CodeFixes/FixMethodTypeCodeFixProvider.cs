using System;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(FixMethodTypeCodeFixProvider))]
[Shared]
public sealed class FixMethodTypeCodeFixProvider : CodeFixProvider
{
    private const string AddGetterTitle = "Add 'MethodType.Getter'";
    private const string AddSetterTitle = "Add 'MethodType.Setter'";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(DiagnosticIds.MethodTypeMismatch);

    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root == null)
            return;

        var diagnostic = context.Diagnostics[0];
        var attrArg = root.FindNode(diagnostic.Location.SourceSpan)?.FirstAncestorOrSelf<AttributeArgumentSyntax>()
                      ?? root.FindToken(diagnostic.Location.SourceSpan.Start).Parent
                          ?.FirstAncestorOrSelf<AttributeArgumentSyntax>();

        if (attrArg is not { Parent: AttributeArgumentListSyntax { Parent: AttributeSyntax } })
            return;

        if (!diagnostic.Properties.TryGetValue(DiagnosticPropertyKeys.MismatchKind, out var mismatchKind))
            return;

        var argSpan = attrArg.Span;
        if (string.Equals(mismatchKind, DiagnosticPropertyKeys.MismatchPropertyWithoutMethodType,
                StringComparison.Ordinal))
        {
            var hasGetter = diagnostic.Properties.TryGetValue(DiagnosticPropertyKeys.HasGetter, out var getterStr) &&
                            string.Equals(getterStr, "true", StringComparison.Ordinal);
            var hasSetter = diagnostic.Properties.TryGetValue(DiagnosticPropertyKeys.HasSetter, out var setterStr) &&
                            string.Equals(setterStr, "true", StringComparison.Ordinal);

            if (hasGetter)
                context.RegisterCodeFix(
                    CodeAction.Create(
                        AddGetterTitle,
                        ct => AddOrReplaceMethodTypeAsync(context.Document, argSpan, "Getter", ct),
                        AddGetterTitle),
                    diagnostic);

            if (hasSetter)
                context.RegisterCodeFix(
                    CodeAction.Create(
                        AddSetterTitle,
                        ct => AddOrReplaceMethodTypeAsync(context.Document, argSpan, "Setter", ct),
                        AddSetterTitle),
                    diagnostic);
        }
        else if (string.Equals(mismatchKind, DiagnosticPropertyKeys.MismatchMethodWithPropertyMethodType,
                     StringComparison.Ordinal) &&
                 diagnostic.Properties.TryGetValue(DiagnosticPropertyKeys.MethodTypeName, out var methodTypeName) &&
                 !string.IsNullOrEmpty(methodTypeName))
        {
            var title = $"Remove 'MethodType.{methodTypeName}'";
            context.RegisterCodeFix(
                CodeAction.Create(
                    title,
                    ct => RemoveMethodTypeAsync(context.Document, argSpan, ct),
                    title),
                diagnostic);
        }
    }

    private static async Task<Document> AddOrReplaceMethodTypeAsync(
        Document document,
        TextSpan methodNameArgSpan,
        string methodTypeName,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root == null || semanticModel == null)
            return document;

        if (root.FindNode(methodNameArgSpan)?.FirstAncestorOrSelf<AttributeArgumentSyntax>() is not
            { Parent: AttributeArgumentListSyntax argList } methodNameArg)
            return document;

        var existingMethodTypeArg = FindMethodTypeArgument(argList, semanticModel, cancellationToken);
        var newExpr = SyntaxFactory.ParseExpression($"MethodType.{methodTypeName}");

        SyntaxNode newRoot;
        if (existingMethodTypeArg != null)
        {
            var updatedArg =
                existingMethodTypeArg.WithExpression(newExpr.WithTriviaFrom(existingMethodTypeArg.Expression));
            newRoot = root.ReplaceNode(existingMethodTypeArg, updatedArg);
        }
        else
        {
            var insertIndex = argList.Arguments.IndexOf(methodNameArg);
            if (insertIndex < 0)
                return document;

            var newArg = SyntaxFactory.AttributeArgument(newExpr);
            if (methodNameArg.NameColon != null)
                newArg = newArg.WithNameColon(SyntaxFactory.NameColon("methodType")
                    .WithTrailingTrivia(SyntaxFactory.Space));
            else if (methodNameArg.NameEquals != null)
                newArg = newArg.WithNameEquals(SyntaxFactory.NameEquals("methodType")
                    .WithTrailingTrivia(SyntaxFactory.Space));

            newArg = newArg.WithLeadingTrivia(SyntaxFactory.Space);
            var updatedArgList = argList.WithArguments(argList.Arguments.Insert(insertIndex + 1, newArg));
            newRoot = root.ReplaceNode(argList, updatedArgList);
        }

        if (newRoot is CompilationUnitSyntax compilationUnit)
        {
            var endOfLine = newRoot.DescendantTrivia()
                .FirstOrDefault(static t => t.IsKind(SyntaxKind.EndOfLineTrivia));
            if (endOfLine.RawKind == 0)
                endOfLine = SyntaxFactory.CarriageReturnLineFeed;

            newRoot = AddHarmonyPatchAttributeCodeFixProvider.EnsureUsing(
                compilationUnit,
                HarmonySymbols.Namespace,
                endOfLine);
        }

        return document.WithSyntaxRoot(newRoot);
    }

    private static async Task<Document> RemoveMethodTypeAsync(
        Document document,
        TextSpan methodTypeArgSpan,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root?.FindNode(methodTypeArgSpan)?.FirstAncestorOrSelf<AttributeArgumentSyntax>() is not
            { Parent: AttributeArgumentListSyntax argList } methodTypeArg)
            return document;

        var removeIndex = argList.Arguments.IndexOf(methodTypeArg);
        if (removeIndex < 0)
            return document;

        var newArgs = argList.Arguments.RemoveAt(removeIndex);
        if (removeIndex == 0 && newArgs.Count > 0)
        {
            var first = newArgs[0];
            var trimmedTrivia = first.GetLeadingTrivia()
                .SkipWhile(static t => t.IsKind(SyntaxKind.WhitespaceTrivia));
            newArgs = newArgs.Replace(first, first.WithLeadingTrivia(trimmedTrivia));
        }

        var updatedArgList = argList.WithArguments(newArgs);
        return document.WithSyntaxRoot(root.ReplaceNode(argList, updatedArgList));
    }

    private static AttributeArgumentSyntax? FindMethodTypeArgument(
        AttributeArgumentListSyntax argList,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        foreach (var arg in argList.Arguments)
        {
            if (arg.NameColon != null &&
                string.Equals(arg.NameColon.Name.Identifier.ValueText, "methodType", StringComparison.Ordinal))
                return arg;

            if (arg.NameEquals != null &&
                string.Equals(arg.NameEquals.Name.Identifier.ValueText, "methodType", StringComparison.Ordinal))
                return arg;

            var type = semanticModel.GetTypeInfo(arg.Expression, cancellationToken).Type as INamedTypeSymbol;
            if (type != null &&
                string.Equals(HarmonySymbols.GetFullMetadataName(type), HarmonySymbols.MethodTypeEnum,
                    StringComparison.Ordinal))
                return arg;
        }

        return null;
    }
}