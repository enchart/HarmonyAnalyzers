using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UseNameofCodeFixProvider))]
[Shared]
public sealed class UseNameofCodeFixProvider : CodeFixProvider
{
    private const string Title = "Use nameof(...)";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(DiagnosticIds.UseNameofInsteadOfString);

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
        var literal = root.FindNode(diagnostic.Location.SourceSpan) as LiteralExpressionSyntax
                      ?? root.FindToken(diagnostic.Location.SourceSpan.Start).Parent
                          ?.FirstAncestorOrSelf<LiteralExpressionSyntax>();

        if (literal == null || !literal.IsKind(SyntaxKind.StringLiteralExpression))
            return;

        context.RegisterCodeFix(
            CodeAction.Create(
                Title,
                ct => ReplaceWithNameofAsync(context.Document, literal, ct),
                Title),
            diagnostic);
    }

    private static async Task<Document> ReplaceWithNameofAsync(
        Document document,
        LiteralExpressionSyntax literal,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root == null || semanticModel == null)
            return document;

        var compilation = semanticModel.Compilation;
        var attrSyntax = literal.FirstAncestorOrSelf<AttributeSyntax>();
        if (attrSyntax == null)
            return document;

        var patchInfo = FindMatchingPatchMethodInfo(attrSyntax, semanticModel, compilation, cancellationToken);
        var targetType = patchInfo?.Target.TargetType;
        var memberName = patchInfo?.Target.Property?.Name ?? patchInfo?.Target.Method?.Name ?? literal.Token.ValueText;

        if (targetType == null || string.IsNullOrEmpty(memberName))
            return document;

        var typeDisplay = targetType.ToMinimalDisplayString(semanticModel, literal.SpanStart);
        var nameofExpr = SyntaxFactory.ParseExpression($"nameof({typeDisplay}.{memberName})")
            .WithTriviaFrom(literal);

        return document.WithSyntaxRoot(root.ReplaceNode(literal, nameofExpr));
    }

    private static HarmonyPatchMethodInfo? FindMatchingPatchMethodInfo(
        AttributeSyntax attrSyntax,
        SemanticModel semanticModel,
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        // Case 1: attribute is on a method
        var methodDecl = attrSyntax.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (methodDecl != null)
            if (semanticModel.GetDeclaredSymbol(methodDecl, cancellationToken) is IMethodSymbol methodSymbol)
                return HarmonyPatchResolver.AnalyzePatchMethod(methodSymbol, compilation, cancellationToken);

        // Case 2: attribute is on a class
        var typeDecl = attrSyntax.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (typeDecl != null &&
            semanticModel.GetDeclaredSymbol(typeDecl, cancellationToken) is INamedTypeSymbol typeSymbol)
        {
            var classInfo = HarmonyPatchResolver.AnalyzePatchClass(typeSymbol, compilation, cancellationToken);
            foreach (var pm in classInfo.PatchMethods)
                if (pm.Target.Status == TargetResolutionStatus.Resolved &&
                    pm.Spec.MethodNameArgumentSyntax != null &&
                    pm.Spec.MethodNameArgumentSyntax.Span.IntersectsWith(attrSyntax.Span))
                    return pm;
        }

        return null;
    }
}