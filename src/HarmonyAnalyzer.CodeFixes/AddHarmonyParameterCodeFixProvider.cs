using System;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AddHarmonyParameterCodeFixProvider))]
[Shared]
public sealed class AddHarmonyParameterCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(DiagnosticIds.AvailableParameters);

    public override FixAllProvider? GetFixAllProvider()
    {
        return null;
    }

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var semanticModel =
            await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root == null || semanticModel == null)
            return;

        var diagnostic = context.Diagnostics[0];
        var paramList = root.FindNode(diagnostic.Location.SourceSpan) as ParameterListSyntax
                        ?? root.FindToken(diagnostic.Location.SourceSpan.Start).Parent
                            ?.FirstAncestorOrSelf<ParameterListSyntax>();

        if (paramList?.Parent is not MethodDeclarationSyntax methodDecl)
            return;

        if (semanticModel.GetDeclaredSymbol(methodDecl, context.CancellationToken) is not IMethodSymbol methodSymbol)
            return;

        var patchInfo = HarmonyPatchResolver.AnalyzePatchMethod(
            methodSymbol,
            semanticModel.Compilation,
            context.CancellationToken);

        if (patchInfo == null ||
            patchInfo.Target.Status != TargetResolutionStatus.Resolved ||
            patchInfo.Target.Method == null ||
            patchInfo.Target.TargetType == null)
            return;

        var candidates = HarmonyPatchResolver.GetAvailableInjectedParameters(
            methodSymbol,
            patchInfo.Kind,
            patchInfo.Target.Method,
            patchInfo.Target.TargetType,
            semanticModel.Compilation);

        if (candidates.Length == 0)
            return;

        var position = paramList.SpanStart;
        var nestedActions = ImmutableArray.CreateBuilder<CodeAction>(candidates.Length);

        foreach (var candidate in candidates)
        {
            var typeDisplay = FormatTypeDisplay(candidate, semanticModel, position);
            var refPrefix = candidate.RefKind switch
            {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                _ => string.Empty
            };

            var requiredNamespace = GetRequiredNamespace(candidate, semanticModel, position);
            var shortType = StripNamespacePrefix(typeDisplay, requiredNamespace);
            var title = $"Add '{refPrefix}{shortType} {candidate.Name}'";

            nestedActions.Add(CodeAction.Create(
                title,
                ct => AddParameterAsync(
                    context.Document,
                    methodDecl,
                    refPrefix,
                    shortType,
                    candidate.Name,
                    requiredNamespace,
                    ct),
                title));
        }

        var groupAction = CodeAction.Create(
            "Add Harmony parameter...",
            nestedActions.ToImmutable(),
            false);

        context.RegisterCodeFix(groupAction, diagnostic);
    }

    private static string FormatTypeDisplay(AvailableParameterCandidate candidate, SemanticModel semanticModel,
        int position)
    {
        if (candidate.Type != null)
            return candidate.Type.ToMinimalDisplayString(semanticModel, position);

        return candidate.FallbackTypeName ?? "object";
    }

    private static string? GetRequiredNamespace(AvailableParameterCandidate candidate, SemanticModel semanticModel,
        int position)
    {
        if (candidate.Type != null)
        {
            var ns = candidate.Type.ContainingNamespace;
            if (ns == null || ns.IsGlobalNamespace)
                return null;

            var nsName = ns.ToDisplayString();
            var minimal = candidate.Type.ToMinimalDisplayString(semanticModel, position);
            // Only add a using if the minimal display string didn't already omit the namespace
            if (minimal.StartsWith(nsName + ".", StringComparison.Ordinal))
                return nsName;

            return null;
        }

        return candidate.FallbackNamespace;
    }

    private static string StripNamespacePrefix(string typeDisplay, string? requiredNamespace)
    {
        if (!string.IsNullOrEmpty(requiredNamespace) &&
            typeDisplay.StartsWith(requiredNamespace + ".", StringComparison.Ordinal))
            return typeDisplay.Substring(requiredNamespace!.Length + 1);

        return typeDisplay;
    }

    private static async Task<Document> AddParameterAsync(
        Document document,
        MethodDeclarationSyntax methodDecl,
        string refPrefix,
        string shortType,
        string paramName,
        string? requiredNamespace,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null)
            return document;

        var newParam = SyntaxFactory.ParseParameterList($"({refPrefix}{shortType} {paramName})")
            .Parameters[0];

        var paramList = methodDecl.ParameterList;
        ParameterListSyntax updatedParamList;

        if (paramList.Parameters.Count == 0)
            updatedParamList = paramList.WithParameters(SyntaxFactory.SingletonSeparatedList(newParam));
        else
        {
            var paramsWithNew = paramList.Parameters.Add(
                newParam.WithLeadingTrivia(SyntaxFactory.Space));
            updatedParamList = paramList.WithParameters(paramsWithNew);
        }

        var newRoot = root.ReplaceNode(paramList, updatedParamList);

        if (!string.IsNullOrEmpty(requiredNamespace) && newRoot is CompilationUnitSyntax compilationUnit)
        {
            var endOfLine = newRoot.DescendantTrivia()
                .FirstOrDefault(static t => t.IsKind(SyntaxKind.EndOfLineTrivia));
            if (endOfLine.RawKind == 0)
                endOfLine = SyntaxFactory.CarriageReturnLineFeed;

            newRoot = AddHarmonyPatchAttributeCodeFixProvider.EnsureUsing(compilationUnit, requiredNamespace!,
                endOfLine);
        }

        return document.WithSyntaxRoot(newRoot);
    }
}