using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeRefactoringProvider(LanguageNames.CSharp, Name = nameof(AddHarmonyParameterCodeRefactoringProvider))]
[Shared]
public sealed class AddHarmonyParameterCodeRefactoringProvider : CodeRefactoringProvider
{
    private const string BulkActionTitle = "Add all missing target parameters";

    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root == null)
            return;

        var node = root.FindNode(context.Span, getInnermostNodeForTie: true);
        var paramList = node.FirstAncestorOrSelf<ParameterListSyntax>();
        if (paramList == null ||
            !paramList.Span.Contains(context.Span) ||
            paramList.Parent is not MethodDeclarationSyntax methodDecl)
            return;

        var semanticModel =
            await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (semanticModel == null)
            return;

        if (semanticModel.GetDeclaredSymbol(methodDecl, context.CancellationToken) is not { } methodSymbol)
            return;

        var patchInfo = HarmonyPatchResolver.AnalyzePatchMethod(
            methodSymbol,
            semanticModel.Compilation,
            context.CancellationToken);

        if (patchInfo == null ||
            patchInfo.Kind is not (PatchKind.Prefix or PatchKind.Postfix or PatchKind.Finalizer) ||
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
        ParameterSpec? instanceParam = null;
        ParameterSpec? resultParam = null;
        ParameterSpec? exceptionParam = null;
        var originalParams = ImmutableArray.CreateBuilder<ParameterSpec>();

        foreach (var candidate in candidates)
            switch (candidate.Description)
            {
                case "instance":
                    instanceParam = CreateParameterSpec(candidate, semanticModel, position);
                    break;
                case "result (ref)":
                    resultParam = CreateParameterSpec(candidate, semanticModel, position);
                    break;
                case "original parameter":
                    originalParams.Add(CreateParameterSpec(candidate, semanticModel, position));
                    break;
                case "exception":
                    exceptionParam = CreateParameterSpec(candidate, semanticModel, position);
                    break;
            }

        var coreParameters = ImmutableArray.CreateBuilder<ParameterSpec>();
        if (instanceParam.HasValue)
            coreParameters.Add(instanceParam.Value);

        if (resultParam.HasValue)
            coreParameters.Add(resultParam.Value);

        coreParameters.AddRange(originalParams);

        if (coreParameters.Count >= 2)
        {
            var bulkParams = coreParameters.ToImmutable();
            context.RegisterRefactoring(CodeAction.Create(
                BulkActionTitle,
                ct => AddParametersAsync(
                    context.Document,
                    methodDecl,
                    bulkParams,
                    ct),
                BulkActionTitle));
        }

        if (instanceParam.HasValue)
            RegisterSingleParameterAction(context, methodDecl, instanceParam.Value);

        if (resultParam.HasValue)
            RegisterSingleParameterAction(context, methodDecl, resultParam.Value);

        if (originalParams.Count == 1)
            RegisterSingleParameterAction(context, methodDecl, originalParams[0]);

        if (exceptionParam.HasValue)
            RegisterSingleParameterAction(context, methodDecl, exceptionParam.Value);
    }

    private static ParameterSpec CreateParameterSpec(
        AvailableParameterCandidate candidate,
        SemanticModel semanticModel,
        int position)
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
        return new ParameterSpec(refPrefix, shortType, candidate.Name, requiredNamespace);
    }

    private static void RegisterSingleParameterAction(
        CodeRefactoringContext context,
        MethodDeclarationSyntax methodDecl,
        ParameterSpec spec)
    {
        var title = $"Add '{spec.RefPrefix}{spec.ShortType} {spec.Name}'";
        context.RegisterRefactoring(CodeAction.Create(
            title,
            ct => AddParametersAsync(
                context.Document,
                methodDecl,
                ImmutableArray.Create(spec),
                ct),
            title));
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
        if (candidate.Type == null)
            return candidate.FallbackNamespace;
        var ns = candidate.Type.ContainingNamespace;
        if (ns == null || ns.IsGlobalNamespace)
            return null;

        var nsName = ns.ToDisplayString();
        var minimal = candidate.Type.ToMinimalDisplayString(semanticModel, position);
        // Only add a using if the minimal display string didn't already omit the namespace
        return minimal.StartsWith(nsName + ".", StringComparison.Ordinal) ? nsName : null;
    }

    private static string StripNamespacePrefix(string typeDisplay, string? requiredNamespace)
    {
        if (!string.IsNullOrEmpty(requiredNamespace) &&
            typeDisplay.StartsWith(requiredNamespace + ".", StringComparison.Ordinal))
            return typeDisplay.Substring(requiredNamespace!.Length + 1);

        return typeDisplay;
    }

    private static async Task<Document> AddParametersAsync(
        Document document,
        MethodDeclarationSyntax methodDecl,
        ImmutableArray<ParameterSpec> parameters,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null)
            return document;

        var paramList = methodDecl.ParameterList;
        var currentParams = paramList.Parameters;

        foreach (var spec in parameters)
        {
            var newParam = SyntaxFactory.ParseParameterList($"({spec.RefPrefix}{spec.ShortType} {spec.Name})")
                .Parameters[0];

            currentParams = currentParams.Count == 0
                ? SyntaxFactory.SingletonSeparatedList(newParam)
                : currentParams.Add(newParam.WithLeadingTrivia(SyntaxFactory.Space));
        }

        var updatedParamList = paramList.WithParameters(currentParams);
        var newRoot = root.ReplaceNode(paramList, updatedParamList);

        if (newRoot is not CompilationUnitSyntax compilationUnit)
            return document.WithSyntaxRoot(newRoot);

        HashSet<string>? addedNamespaces = null;
        SyntaxTrivia endOfLine = default;

        foreach (var spec in parameters)
        {
            if (string.IsNullOrEmpty(spec.RequiredNamespace))
                continue;

            addedNamespaces ??= new HashSet<string>(StringComparer.Ordinal);
            if (!addedNamespaces.Add(spec.RequiredNamespace!))
                continue;

            if (endOfLine.RawKind == 0)
            {
                endOfLine = newRoot.DescendantTrivia()
                    .FirstOrDefault(static t => t.IsKind(SyntaxKind.EndOfLineTrivia));
                if (endOfLine.RawKind == 0)
                    endOfLine = SyntaxFactory.CarriageReturnLineFeed;
            }

            compilationUnit = AddHarmonyPatchAttributeCodeFixProvider.EnsureUsing(
                compilationUnit,
                spec.RequiredNamespace!,
                endOfLine);
        }

        return document.WithSyntaxRoot(compilationUnit);
    }

    private readonly struct ParameterSpec(string refPrefix, string shortType, string name, string? requiredNamespace)
    {
        public string RefPrefix { get; } = refPrefix;
        public string ShortType { get; } = shortType;
        public string Name { get; } = name;
        public string? RequiredNamespace { get; } = requiredNamespace;
    }
}