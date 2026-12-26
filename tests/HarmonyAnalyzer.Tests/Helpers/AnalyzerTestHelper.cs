using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyAnalyzer.Analyzers;
using HarmonyAnalyzer.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace HarmonyAnalyzer.Tests.Helpers;

public static class AnalyzerTestHelper
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> DefaultReferences = new(LoadDefaultReferences);

    private static ImmutableArray<MetadataReference> LoadDefaultReferences()
    {
        List<MetadataReference> refs = [];
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(trustedAssemblies))
            refs.AddRange(trustedAssemblies.Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)));

        return [.. refs];
    }

    public static CSharpCompilation CreateCompilation(
        string source,
        bool includeHarmonyStubs = true,
        bool includePatchCategory = false,
        NullableContextOptions nullable = NullableContextOptions.Enable)
    {
        List<SyntaxTree> trees = [];
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

        if (includeHarmonyStubs)
            trees.Add(CSharpSyntaxTree.ParseText(HarmonyStubs.CoreStubs, parseOptions, "HarmonyStubs.cs"));

        if (includePatchCategory)
            trees.Add(CSharpSyntaxTree.ParseText(HarmonyStubs.PatchCategoryStub, parseOptions,
                "HarmonyPatchCategory.cs"));

        trees.Add(CSharpSyntaxTree.ParseText(source, parseOptions, "Test.cs"));

        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithNullableContextOptions(nullable)
            .WithAllowUnsafe(true);

        return CSharpCompilation.Create(
            "TestAssembly",
            trees,
            DefaultReferences.Value,
            options);
    }

    public static async Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(
        string source,
        bool includeHarmonyStubs = true,
        bool includePatchCategory = false)
    {
        var compilation = CreateCompilation(source, includeHarmonyStubs, includePatchCategory);
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new HarmonyPatchAnalyzer());
        var withAnalyzers = compilation.WithAnalyzers(analyzers);
        var all = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        return [.. all.Where(static d => d.Id.StartsWith("HARM", StringComparison.Ordinal))];
    }

    public static async Task<(ImmutableArray<CodeAction> Actions, string Source)> GetCodeActionsAsync(
        string source,
        string diagnosticId,
        CodeFixProvider provider,
        bool includePatchCategory = false)
    {
        var (workspace, document) = CreateWorkspaceDocument(source, includePatchCategory);
        using (workspace)
        {
            var compilation = await document.Project.GetCompilationAsync();
            var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new HarmonyPatchAnalyzer());
            var withAnalyzers = compilation!.WithAnalyzers(analyzers);
            var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);

            var targetDiag = diags.FirstOrDefault(d =>
                                 d.Id == diagnosticId &&
                                 d.Location.SourceTree?.FilePath == "Test.cs")
                             ?? throw new InvalidOperationException(
                                 $"Expected diagnostic '{diagnosticId}' not found. Actual: [{string.Join(", ", diags.Select(d => $"{d.Id}: {d.GetMessage()}"))}]");

            List<CodeAction> actions = [];
            var context = new CodeFixContext(document, targetDiag, (action, _) => actions.Add(action),
                CancellationToken.None);

            await provider.RegisterCodeFixesAsync(context);
            return ([.. actions], source);
        }
    }

    public static async Task<string> ApplyCodeFixAsync(
        string source,
        string diagnosticId,
        CodeFixProvider provider,
        string? nestedActionTitle = null,
        bool includePatchCategory = false)
    {
        var (workspace, document) = CreateWorkspaceDocument(source, includePatchCategory);
        using (workspace)
        {
            var compilation = await document.Project.GetCompilationAsync();
            var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new HarmonyPatchAnalyzer());
            var withAnalyzers = compilation!.WithAnalyzers(analyzers);
            var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);

            var targetDiag = diags.FirstOrDefault(d =>
                                 d.Id == diagnosticId &&
                                 d.Location.SourceTree?.FilePath == "Test.cs")
                             ?? throw new InvalidOperationException(
                                 $"Expected diagnostic '{diagnosticId}' not found. Actual: [{string.Join(", ", diags.Select(d => $"{d.Id}: {d.GetMessage()}"))}]");

            List<CodeAction> actions = [];
            var context = new CodeFixContext(document, targetDiag, (action, _) => actions.Add(action),
                CancellationToken.None);

            await provider.RegisterCodeFixesAsync(context);
            if (actions.Count == 0)
                throw new InvalidOperationException($"No code actions registered for '{diagnosticId}'.");

            var actionToApply = actions[0];
            if (nestedActionTitle != null)
            {
                var nested = GetNestedActions(actionToApply);
                actionToApply = nested.FirstOrDefault(a => a.Title == nestedActionTitle)
                                ?? throw new InvalidOperationException(
                                    $"Nested action '{nestedActionTitle}' not found. Available: [{string.Join(", ", nested.Select(a => a.Title))}]");
            }

            var operations = await actionToApply.GetOperationsAsync(CancellationToken.None);
            var applyOp = operations.OfType<ApplyChangesOperation>().Single();
            var changedSolution = applyOp.ChangedSolution;
            var changedDoc = changedSolution.GetDocument(document.Id)!;
            var newText = await changedDoc.GetTextAsync(CancellationToken.None);
            return newText.ToString();
        }
    }

    public static async Task<ImmutableArray<CodeAction>> GetCodeRefactoringsAsync(
        string sourceWithCaret,
        CodeRefactoringProvider provider,
        bool includePatchCategory = false)
    {
        var (source, span) = ExtractCaretSpan(sourceWithCaret);
        var (workspace, document) = CreateWorkspaceDocument(source, includePatchCategory);
        using (workspace)
        {
            List<CodeAction> actions = [];
            var context =
                new CodeRefactoringContext(document, span, action => actions.Add(action), CancellationToken.None);
            await provider.ComputeRefactoringsAsync(context);
            return [.. actions];
        }
    }

    public static async Task<string> ApplyCodeRefactoringAsync(
        string sourceWithCaret,
        CodeRefactoringProvider provider,
        string? nestedActionTitle = null,
        bool includePatchCategory = false,
        string? actionTitle = null)
    {
        var (source, span) = ExtractCaretSpan(sourceWithCaret);
        var (workspace, document) = CreateWorkspaceDocument(source, includePatchCategory);
        using (workspace)
        {
            List<CodeAction> actions = [];
            var context =
                new CodeRefactoringContext(document, span, action => actions.Add(action), CancellationToken.None);
            await provider.ComputeRefactoringsAsync(context);
            if (actions.Count == 0)
                throw new InvalidOperationException("No code refactorings registered at the specified span.");

            var actionToApply = actions[0];
            if (actionTitle != null)
                actionToApply = actions.FirstOrDefault(a => a.Title == actionTitle)
                                ?? throw new InvalidOperationException(
                                    $"Action '{actionTitle}' not found. Available: [{string.Join(", ", actions.Select(a => a.Title))}]");

            if (nestedActionTitle != null)
            {
                var nested = GetNestedActions(actionToApply);
                actionToApply = nested.FirstOrDefault(a => a.Title == nestedActionTitle)
                                ?? throw new InvalidOperationException(
                                    $"Nested action '{nestedActionTitle}' not found. Available: [{string.Join(", ", nested.Select(a => a.Title))}]");
            }

            var operations = await actionToApply.GetOperationsAsync(CancellationToken.None);
            var applyOp = operations.OfType<ApplyChangesOperation>().Single();
            var changedSolution = applyOp.ChangedSolution;
            var changedDoc = changedSolution.GetDocument(document.Id)!;
            var newText = await changedDoc.GetTextAsync(CancellationToken.None);
            return newText.ToString();
        }
    }

    private static (string Source, TextSpan Span) ExtractCaretSpan(string sourceWithCaret)
    {
        var markerIndex = sourceWithCaret.IndexOf("$$", StringComparison.Ordinal);
        if (markerIndex < 0)
            throw new ArgumentException("Source must contain a '$$' caret marker.", nameof(sourceWithCaret));

        var source = sourceWithCaret.Remove(markerIndex, 2);
        return (source, new TextSpan(markerIndex, 0));
    }

    public static ImmutableArray<CodeAction> GetNestedActions(CodeAction action)
    {
        var prop = typeof(CodeAction).GetProperty("NestedCodeActions",
                       BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                   ?? typeof(CodeAction).GetProperty("NestedActions",
                       BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (prop?.GetValue(action) is ImmutableArray<CodeAction> arr)
            return arr;

        return ImmutableArray<CodeAction>.Empty;
    }

    public static (string? GeneratedSource, ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<Diagnostic>
        OutputDiagnostics) RunSourceGenerator(
            string source,
            bool includeHarmonyStubs = true,
            bool includePatchCategory = false)
    {
        var inputCompilation = CreateCompilation(source, includeHarmonyStubs, includePatchCategory);
        var driver = CSharpGeneratorDriver.Create(new PatchAllSourceGenerator());
        var runResult = driver.RunGeneratorsAndUpdateCompilation(
            inputCompilation,
            out var outputCompilation,
            out var generatorDiagnostics);

        var result = runResult.GetRunResult();
        var generatedTree = result.GeneratedTrees.FirstOrDefault();
        var generatedText = generatedTree?.ToString();

        var outputDiagnostics = outputCompilation.GetDiagnostics()
            .Where(static d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToImmutableArray();

        return (generatedText, generatorDiagnostics, outputDiagnostics);
    }

    private static (AdhocWorkspace Workspace, Document Document) CreateWorkspaceDocument(
        string source,
        bool includePatchCategory)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var version = VersionStamp.Create();

        List<DocumentInfo> documents =
        [
            DocumentInfo.Create(
                DocumentId.CreateNewId(projectId),
                "HarmonyStubs.cs",
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(HarmonyStubs.CoreStubs), version)),
                filePath: "HarmonyStubs.cs")
        ];

        if (includePatchCategory)
            documents.Add(DocumentInfo.Create(
                DocumentId.CreateNewId(projectId),
                "HarmonyPatchCategory.cs",
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(HarmonyStubs.PatchCategoryStub),
                    version)),
                filePath: "HarmonyPatchCategory.cs"));

        var testDocId = DocumentId.CreateNewId(projectId);
        documents.Add(DocumentInfo.Create(
            testDocId,
            "Test.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), version)),
            filePath: "Test.cs"));

        var projectInfo = ProjectInfo.Create(
            projectId,
            version,
            "TestProject",
            "TestAssembly",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable),
            parseOptions: CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest),
            documents: documents,
            metadataReferences: DefaultReferences.Value);

        var solution = workspace.CurrentSolution.AddProject(projectInfo);
        workspace.TryApplyChanges(solution);
        var document = workspace.CurrentSolution.GetDocument(testDocId)!;
        return (workspace, document);
    }
}