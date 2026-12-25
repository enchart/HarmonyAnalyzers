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

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AddHarmonyPatchAttributeCodeFixProvider))]
[Shared]
public sealed class AddHarmonyPatchAttributeCodeFixProvider : CodeFixProvider
{
    private const string Title = "Add [HarmonyPatch] attribute";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(DiagnosticIds.MissingHarmonyPatchAttribute);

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
        var typeDecl = root.FindToken(diagnostic.Location.SourceSpan.Start)
            .Parent?
            .FirstAncestorOrSelf<TypeDeclarationSyntax>();

        if (typeDecl == null)
            return;

        context.RegisterCodeFix(
            CodeAction.Create(
                Title,
                ct => AddAttributeAsync(context.Document, typeDecl, ct),
                Title),
            diagnostic);
    }

    private static async Task<Document> AddAttributeAsync(
        Document document,
        TypeDeclarationSyntax typeDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null)
            return document;

        var leadingTrivia = typeDecl.GetLeadingTrivia();
        var indentation = leadingTrivia.LastOrDefault(static t => t.IsKind(SyntaxKind.WhitespaceTrivia));
        var endOfLine = root.DescendantTrivia()
            .FirstOrDefault(static t => t.IsKind(SyntaxKind.EndOfLineTrivia));
        if (endOfLine.RawKind == 0)
            endOfLine = SyntaxFactory.CarriageReturnLineFeed;

        var harmonyPatchAttr = SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("HarmonyPatch"));
        var attrList = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(harmonyPatchAttr))
            .WithLeadingTrivia(leadingTrivia)
            .WithTrailingTrivia(endOfLine);

        var typeLeading = indentation.RawKind != 0
            ? SyntaxFactory.TriviaList(indentation)
            : SyntaxTriviaList.Empty;

        var updatedType = typeDecl
            .WithLeadingTrivia(typeLeading)
            .WithAttributeLists(typeDecl.AttributeLists.Insert(0, attrList));

        var newRoot = root.ReplaceNode(typeDecl, updatedType);

        if (newRoot is CompilationUnitSyntax compilationUnit)
            newRoot = EnsureUsing(compilationUnit, HarmonySymbols.Namespace, endOfLine);

        return document.WithSyntaxRoot(newRoot);
    }

    internal static CompilationUnitSyntax EnsureUsing(
        CompilationUnitSyntax compilationUnit,
        string namespaceName,
        SyntaxTrivia endOfLine)
    {
        var alreadyImported = compilationUnit.Usings.Any(u =>
            u.Alias == null &&
            u.StaticKeyword.RawKind == 0 &&
            u.Name != null &&
            string.Equals(u.Name.ToString(), namespaceName, StringComparison.Ordinal));

        if (alreadyImported)
            return compilationUnit;

        var usingDirective = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(namespaceName))
            .WithTrailingTrivia(endOfLine);

        return compilationUnit.AddUsings(usingDirective);
    }
}