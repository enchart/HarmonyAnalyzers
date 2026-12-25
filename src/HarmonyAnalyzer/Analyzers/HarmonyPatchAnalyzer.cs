using System;
using System.Collections.Immutable;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HarmonyAnalyzer.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HarmonyPatchAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        DiagnosticDescriptors.TargetNotFound,
        DiagnosticDescriptors.AmbiguousTarget,
        DiagnosticDescriptors.PatchMustBeStatic,
        DiagnosticDescriptors.InvalidInstanceParameter,
        DiagnosticDescriptors.InvalidResultParameter,
        DiagnosticDescriptors.InvalidReturnType,
        DiagnosticDescriptors.InvalidInjectedParameter,
        DiagnosticDescriptors.MissingHarmonyPatchAttribute,
        DiagnosticDescriptors.UseNameofInsteadOfString,
        DiagnosticDescriptors.AvailableParameters);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            if (!HarmonySymbols.CompilationHasAnyHarmonyPatchAttribute(compilationContext.Compilation))
                return;

            compilationContext.RegisterSymbolAction(AnalyzeNamedType, SymbolKind.NamedType);
            compilationContext.RegisterSyntaxNodeAction(AnalyzeAttributeSyntax, SyntaxKind.Attribute);
        });
    }

    private static void AnalyzeAttributeSyntax(SyntaxNodeAnalysisContext context)
    {
        if (context.Node is not AttributeSyntax attrSyntax || attrSyntax.ArgumentList == null)
            return;

        // Fast check: only inspect attributes that contain at least one string literal argument.
        var hasStringLiteral = false;
        foreach (var arg in attrSyntax.ArgumentList.Arguments)
            if (arg.Expression is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
            {
                hasStringLiteral = true;
                break;
            }

        if (!hasStringLiteral)
            return;

        var attrSymbolInfo = context.SemanticModel.GetSymbolInfo(attrSyntax, context.CancellationToken);
        if (attrSymbolInfo.Symbol is not IMethodSymbol attrCtor ||
            attrCtor.ContainingType == null ||
            !string.Equals(HarmonySymbols.GetFullMetadataName(attrCtor.ContainingType),
                HarmonySymbols.HarmonyPatchAttribute, StringComparison.Ordinal))
            return;

        var compilation = context.Compilation;

        if (attrSyntax.Parent?.Parent is MethodDeclarationSyntax methodDecl &&
            context.SemanticModel.GetDeclaredSymbol(methodDecl,
                context.CancellationToken) is IMethodSymbol methodSymbol)
        {
            var patchInfo =
                HarmonyPatchResolver.AnalyzePatchMethod(methodSymbol, compilation, context.CancellationToken);
            if (patchInfo != null &&
                !patchInfo.ShouldSkipAllValidation &&
                !patchInfo.ShouldSkipTargetValidation &&
                patchInfo.Target.Status == TargetResolutionStatus.Resolved &&
                patchInfo.Spec.MethodNameArgumentSyntax != null &&
                patchInfo.Spec.MethodNameArgumentSyntax.Span.IntersectsWith(attrSyntax.Span))
                CheckNameofSuggestion(context.ReportDiagnostic, context.SemanticModel, patchInfo, patchInfo.Target);

            return;
        }

        if (attrSyntax.Parent?.Parent is TypeDeclarationSyntax typeDecl &&
            context.SemanticModel.GetDeclaredSymbol(typeDecl, context.CancellationToken) is INamedTypeSymbol typeSymbol)
        {
            var classInfo = HarmonyPatchResolver.AnalyzePatchClass(typeSymbol, compilation, context.CancellationToken);
            if (classInfo.ShouldSkipAllValidation)
                return;

            foreach (var patchInfo in classInfo.PatchMethods)
            {
                if (patchInfo.ShouldSkipAllValidation ||
                    patchInfo.ShouldSkipTargetValidation ||
                    patchInfo.Target.Status != TargetResolutionStatus.Resolved ||
                    patchInfo.Spec.MethodNameArgumentSyntax == null)
                    continue;

                if (patchInfo.Spec.MethodNameArgumentSyntax.Span.IntersectsWith(attrSyntax.Span))
                {
                    CheckNameofSuggestion(context.ReportDiagnostic, context.SemanticModel, patchInfo, patchInfo.Target);
                    break;
                }
            }
        }
    }

    private static void AnalyzeNamedType(SymbolAnalysisContext context)
    {
        if (context.Symbol is not INamedTypeSymbol namedType)
            return;

        if (namedType.TypeKind != TypeKind.Class && namedType.TypeKind != TypeKind.Struct)
            return;

        if (namedType.TypeKind == TypeKind.Error)
            return;

        var compilation = context.Compilation;
        var classInfo = HarmonyPatchResolver.AnalyzePatchClass(namedType, compilation, context.CancellationToken);

        if (!classInfo.HasHarmonyPatchAttribute &&
            !classInfo.ShouldSkipAllValidation &&
            classInfo.HasAnyPatchMemberForHarm008)
        {
            var classLocation = GetClassIdentifierLocation(namedType, classInfo, context);
            if (classLocation != null)
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.MissingHarmonyPatchAttribute,
                    classLocation,
                    namedType.Name));
        }

        foreach (var patchInfo in classInfo.PatchMethods)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (patchInfo.ShouldSkipAllValidation)
                continue;

            var patchMethod = patchInfo.Method;
            var methodDecl = GetMethodDeclaration(patchMethod, context);
            var methodIdLocation = methodDecl != null
                ? methodDecl.Identifier.GetLocation()
                : GetFirstLocation(patchMethod);

            // HARM003: Patch method must be static
            if (!patchMethod.IsStatic)
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.PatchMustBeStatic,
                    methodIdLocation,
                    patchMethod.Name));

            // HARM006: Prefix & Finalizer return types
            if (patchInfo.Kind == PatchKind.Prefix)
            {
                if (!patchMethod.ReturnsVoid &&
                    patchMethod.ReturnType.SpecialType != SpecialType.System_Boolean &&
                    patchMethod.ReturnType.TypeKind != TypeKind.Error)
                {
                    var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"Prefix method '{patchMethod.Name}' must return 'void' or 'bool', not '{patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                }
            }
            else if (patchInfo.Kind == PatchKind.Finalizer)
            {
                var exceptionType = compilation.GetTypeByMetadataName("System.Exception");
                if (!patchMethod.ReturnsVoid &&
                    patchMethod.ReturnType.TypeKind != TypeKind.Error &&
                    (exceptionType == null ||
                     !HarmonyPatchResolver.IsAssignableFrom(compilation, exceptionType, patchMethod.ReturnType)))
                {
                    var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"Finalizer method '{patchMethod.Name}' must return 'void' or a type assignable to 'System.Exception', not '{patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                }
            }

            if (patchInfo.ShouldSkipTargetValidation)
                continue;

            var target = patchInfo.Target;

            if (target.Status == TargetResolutionStatus.NotFound)
            {
                var loc = GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                var kindLabel = GetMemberKindLabel(target.MethodType);
                var targetTypeName = target.TargetType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ??
                                     "?";
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.TargetNotFound,
                    loc,
                    kindLabel,
                    target.MemberDisplayName,
                    targetTypeName));
                continue;
            }

            if (target.Status == TargetResolutionStatus.Ambiguous)
            {
                var loc = GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                var kindLabel = GetMemberKindLabel(target.MethodType);
                var targetTypeName = target.TargetType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ??
                                     "?";
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.AmbiguousTarget,
                    loc,
                    kindLabel,
                    target.MemberDisplayName,
                    targetTypeName));
                continue;
            }

            if (target.Status != TargetResolutionStatus.Resolved || target.Method == null || target.TargetType == null)
                continue;

            var targetMethod = target.Method;
            var targetType = target.TargetType;

            // HARM006: Postfix return type
            if (patchInfo.Kind == PatchKind.Postfix &&
                !patchMethod.ReturnsVoid &&
                patchMethod.ReturnType.TypeKind != TypeKind.Error)
            {
                var validPostfixReturn = !targetMethod.ReturnsVoid &&
                                         targetMethod.ReturnType.TypeKind != TypeKind.Error &&
                                         HarmonyPatchResolver.IsAssignableFrom(compilation, targetMethod.ReturnType,
                                             patchMethod.ReturnType);
                if (!validPostfixReturn)
                {
                    var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
                    var message = targetMethod.ReturnsVoid
                        ? $"Postfix method '{patchMethod.Name}' must return 'void' because target method '{targetMethod.Name}' returns 'void'"
                        : $"Postfix method '{patchMethod.Name}' must return 'void' or a type assignable to '{targetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}', not '{patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'";
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        message));
                }
            }

            // Parameter validation: HARM004, HARM005, HARM007
            ValidateParameters(context, compilation, patchMethod, targetMethod, targetType, methodDecl);

            // HARM010: Hidden autocomplete trigger for available Harmony parameters
            if (methodDecl != null &&
                (patchInfo.Kind == PatchKind.Prefix || patchInfo.Kind == PatchKind.Postfix ||
                 patchInfo.Kind == PatchKind.Finalizer))
            {
                var available = HarmonyPatchResolver.GetAvailableInjectedParameters(
                    patchMethod,
                    patchInfo.Kind,
                    targetMethod,
                    targetType,
                    compilation);

                if (available.Length > 0)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.AvailableParameters,
                        methodDecl.ParameterList.GetLocation(),
                        patchMethod.Name));
            }
        }
    }

    private static void ValidateParameters(
        SymbolAnalysisContext context,
        Compilation compilation,
        IMethodSymbol patchMethod,
        IMethodSymbol targetMethod,
        ITypeSymbol targetType,
        MethodDeclarationSyntax? methodDecl)
    {
        for (var i = 0; i < patchMethod.Parameters.Length; i++)
        {
            var param = patchMethod.Parameters[i];
            var paramLoc = methodDecl != null && i < methodDecl.ParameterList.Parameters.Count
                ? methodDecl.ParameterList.Parameters[i].GetLocation()
                : GetFirstLocation(param);

            var name = param.Name;

            if (string.Equals(name, HarmonySymbols.InstanceParam, StringComparison.Ordinal))
            {
                if (targetMethod.IsStatic)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInstanceParameter,
                        paramLoc,
                        $"Parameter '__instance' cannot be used when patching static member '{targetMethod.Name}'"));
                else
                {
                    var expectedInstanceType = HarmonyPatchResolver.IsUnboundGeneric(targetType)
                        ? targetMethod.ContainingType
                        : targetType;

                    if (!HarmonyPatchResolver.IsAssignableFrom(compilation, param.Type, expectedInstanceType))
                        context.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.InvalidInstanceParameter,
                            paramLoc,
                            $"Parameter '__instance' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' is not assignable from target type '{expectedInstanceType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                }

                continue;
            }

            if (string.Equals(name, HarmonySymbols.ResultParam, StringComparison.Ordinal))
            {
                if (targetMethod.ReturnsVoid)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidResultParameter,
                        paramLoc,
                        $"Parameter '__result' cannot be used when patching void member '{targetMethod.Name}'"));
                else if (!HarmonyPatchResolver.IsAssignableFrom(compilation, param.Type, targetMethod.ReturnType))
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidResultParameter,
                        paramLoc,
                        $"Parameter '__result' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' does not match target return type '{targetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                continue;
            }

            // Other standard special parameters are always allowed without false positives
            if (HarmonySymbols.StandardSpecialParameters.Contains(name))
                continue;

            // Field injection: ___fieldName
            if (name.StartsWith("___", StringComparison.Ordinal) && name.Length > 3)
            {
                var fieldName = name.Substring(3);
                var field = HarmonyPatchResolver.FindField(targetMethod.ContainingType, fieldName);
                if (field == null)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInjectedParameter,
                        paramLoc,
                        $"Injected field '{fieldName}' could not be found on type '{targetMethod.ContainingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' or its base types"));
                else if (targetMethod.IsStatic && !field.IsStatic)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInjectedParameter,
                        paramLoc,
                        $"Instance field '{fieldName}' cannot be injected when patching static member '{targetMethod.Name}'"));
                else if (!IsFieldTypeCompatible(compilation, param, field.Type))
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInjectedParameter,
                        paramLoc,
                        $"Injected field parameter '{name}' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' does not match field type '{field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                continue;
            }

            // Original parameter (via [HarmonyArgument], __0, or direct name)
            var origParam = HarmonyPatchResolver.ResolveOriginalParameter(patchMethod, param, targetMethod);
            if (origParam == null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidInjectedParameter,
                    paramLoc,
                    $"Parameter '{name}' does not match any parameter on target '{targetMethod.Name}'"));
                continue;
            }

            if (!IsOriginalParameterTypeCompatible(compilation, param, origParam))
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidInjectedParameter,
                    paramLoc,
                    $"Parameter '{name}' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' is not compatible with target parameter '{origParam.Name}' of type '{origParam.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
        }
    }

    private static bool IsFieldTypeCompatible(Compilation compilation, IParameterSymbol patchParam,
        ITypeSymbol fieldType)
    {
        if (patchParam.Type.TypeKind == TypeKind.Error || fieldType.TypeKind == TypeKind.Error)
            return true;

        if (patchParam.Type.TypeKind == TypeKind.Dynamic)
            return true;

        if (patchParam.RefKind == RefKind.Ref || patchParam.RefKind == RefKind.Out)
            return SymbolEqualityComparer.Default.Equals(patchParam.Type, fieldType);

        return HarmonyPatchResolver.IsAssignableFrom(compilation, patchParam.Type, fieldType);
    }

    private static bool IsOriginalParameterTypeCompatible(Compilation compilation, IParameterSymbol patchParam,
        IParameterSymbol origParam)
    {
        if (patchParam.Type.TypeKind == TypeKind.Error || origParam.Type.TypeKind == TypeKind.Error)
            return true;

        if (patchParam.Type.TypeKind == TypeKind.Dynamic)
            return true;

        if (origParam.Type.TypeKind == TypeKind.TypeParameter &&
            patchParam.Type.SpecialType == SpecialType.System_Object)
            return true;

        if (patchParam.RefKind == RefKind.Ref || patchParam.RefKind == RefKind.Out)
        {
            if (origParam.RefKind == RefKind.Ref || origParam.RefKind == RefKind.Out)
                return SymbolEqualityComparer.Default.Equals(patchParam.Type, origParam.Type);

            return SymbolEqualityComparer.Default.Equals(patchParam.Type, origParam.Type);
        }

        return HarmonyPatchResolver.IsAssignableFrom(compilation, patchParam.Type, origParam.Type);
    }

    private static void CheckNameofSuggestion(
        Action<Diagnostic> reportDiagnostic,
        SemanticModel semanticModel,
        HarmonyPatchMethodInfo patchInfo,
        ResolvedPatchTarget target)
    {
        if (target.IsUnboundGenericTarget || target.TargetType == null)
            return;

        var nameArg = patchInfo.Spec.MethodNameArgumentSyntax;
        if (nameArg?.Expression is not LiteralExpressionSyntax literal ||
            !literal.IsKind(SyntaxKind.StringLiteralExpression))
            return;

        if (target.MethodType == HarmonyMethodType.Getter || target.MethodType == HarmonyMethodType.Setter)
        {
            var prop = target.Property;
            if (prop == null || prop.IsIndexer || !prop.CanBeReferencedByName)
                return;

            if (!semanticModel.IsAccessible(literal.SpanStart, prop))
                return;

            var typeDisplay = target.TargetType.ToMinimalDisplayString(semanticModel, literal.SpanStart);
            reportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UseNameofInsteadOfString,
                literal.GetLocation(),
                typeDisplay,
                prop.Name));
        }
        else if (target.MethodType == HarmonyMethodType.Normal)
        {
            var method = target.Method;
            if (method == null || method.MethodKind != MethodKind.Ordinary || !method.CanBeReferencedByName)
                return;

            if (!semanticModel.IsAccessible(literal.SpanStart, method))
                return;

            var typeDisplay = target.TargetType.ToMinimalDisplayString(semanticModel, literal.SpanStart);
            reportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UseNameofInsteadOfString,
                literal.GetLocation(),
                typeDisplay,
                method.Name));
        }
    }

    private static string GetMemberKindLabel(HarmonyMethodType methodType)
    {
        return methodType switch
        {
            HarmonyMethodType.Getter => "property getter",
            HarmonyMethodType.Setter => "property setter",
            HarmonyMethodType.Constructor => "constructor",
            HarmonyMethodType.StaticConstructor => "static constructor",
            _ => "method"
        };
    }

    private static Location GetTargetDiagnosticLocation(HarmonyPatchMethodInfo patchInfo, Location fallback)
    {
        if (patchInfo.Spec.MethodNameArgumentSyntax != null)
            return patchInfo.Spec.MethodNameArgumentSyntax.Expression.GetLocation();

        if (patchInfo.Spec.TargetAttributeSyntax != null)
            return patchInfo.Spec.TargetAttributeSyntax.GetLocation();

        return fallback;
    }

    private static Location? GetClassIdentifierLocation(
        INamedTypeSymbol namedType,
        HarmonyClassPatchInfo classInfo,
        SymbolAnalysisContext context)
    {
        // Prefer the partial declaration that contains a patch method with explicit attribute or [HarmonyPatch]
        foreach (var pm in classInfo.PatchMethods)
            if (pm.HasMethodLevelHarmonyPatch ||
                (pm.HasExplicitPatchKindAttribute && pm.Kind != PatchKind.ReversePatch))
            {
                var methodDecl = GetMethodDeclaration(pm.Method, context);
                if (methodDecl?.Parent is TypeDeclarationSyntax parentType)
                    return parentType.Identifier.GetLocation();
            }

        foreach (var syntaxRef in namedType.DeclaringSyntaxReferences)
            if (syntaxRef.GetSyntax(context.CancellationToken) is TypeDeclarationSyntax typeDecl)
                return typeDecl.Identifier.GetLocation();

        return GetFirstLocation(namedType);
    }

    private static MethodDeclarationSyntax? GetMethodDeclaration(IMethodSymbol method, SymbolAnalysisContext context)
    {
        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
            if (syntaxRef.GetSyntax(context.CancellationToken) is MethodDeclarationSyntax methodDecl)
                return methodDecl;

        return null;
    }

    private static Location GetFirstLocation(ISymbol symbol)
    {
        return symbol.Locations.Length > 0 ? symbol.Locations[0] : Location.None;
    }
}