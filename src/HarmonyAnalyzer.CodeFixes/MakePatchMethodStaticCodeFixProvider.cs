using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MakePatchMethodStaticCodeFixProvider))]
[Shared]
public sealed class MakePatchMethodStaticCodeFixProvider : CodeFixProvider
{
    private const string Title = "Make patch method static";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(DiagnosticIds.PatchMustBeStatic);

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
        var methodDecl = root.FindToken(diagnostic.Location.SourceSpan.Start)
            .Parent?
            .FirstAncestorOrSelf<MethodDeclarationSyntax>();

        if (methodDecl == null)
            return;

        context.RegisterCodeFix(
            CodeAction.Create(
                Title,
                ct => MakeStaticAsync(context.Document, methodDecl, ct),
                Title),
            diagnostic);
    }

    private static async Task<Document> MakeStaticAsync(
        Document document,
        MethodDeclarationSyntax methodDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root == null)
            return document;

        if (methodDecl.Modifiers.Any(SyntaxKind.StaticKeyword))
            return document;

        var staticToken = SyntaxFactory.Token(SyntaxKind.StaticKeyword)
            .WithTrailingTrivia(SyntaxFactory.Space);

        var insertIndex = 0;
        for (var i = 0; i < methodDecl.Modifiers.Count; i++)
        {
            var kind = methodDecl.Modifiers[i].Kind();
            if (kind == SyntaxKind.PublicKeyword ||
                kind == SyntaxKind.PrivateKeyword ||
                kind == SyntaxKind.ProtectedKeyword ||
                kind == SyntaxKind.InternalKeyword)
                insertIndex = i + 1;
        }

        MethodDeclarationSyntax updatedMethod;
        if (methodDecl.Modifiers.Count == 0)
        {
            var leadingTrivia = methodDecl.ReturnType.GetLeadingTrivia();
            var newReturnType = methodDecl.ReturnType.WithLeadingTrivia();
            staticToken = staticToken.WithLeadingTrivia(leadingTrivia);
            updatedMethod = methodDecl
                .WithReturnType(newReturnType)
                .WithModifiers(SyntaxFactory.TokenList(staticToken));
        }
        else if (insertIndex == 0)
        {
            var first = methodDecl.Modifiers[0];
            var leadingTrivia = first.LeadingTrivia;
            var newModifiers = methodDecl.Modifiers
                .Replace(first, first.WithLeadingTrivia())
                .Insert(0, staticToken.WithLeadingTrivia(leadingTrivia));
            updatedMethod = methodDecl.WithModifiers(newModifiers);
        }
        else
        {
            var newModifiers = methodDecl.Modifiers.Insert(insertIndex, staticToken);
            updatedMethod = methodDecl.WithModifiers(newModifiers);
        }

        return document.WithSyntaxRoot(root.ReplaceNode(methodDecl, updatedMethod));
    }
}