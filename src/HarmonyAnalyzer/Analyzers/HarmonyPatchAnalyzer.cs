using System;
using System.Collections.Immutable;
using System.Linq;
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
        DiagnosticDescriptors.MethodTypeMismatch,
        DiagnosticDescriptors.DuplicateHarmonyPatchMetadata);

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
        {
            if (arg.Expression is not LiteralExpressionSyntax lit ||
                !lit.IsKind(SyntaxKind.StringLiteralExpression))
                continue;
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

        switch (attrSyntax.Parent?.Parent)
        {
            case MethodDeclarationSyntax methodDecl when
                context.SemanticModel.GetDeclaredSymbol(methodDecl, context.CancellationToken) is { } methodSymbol:
            {
                var patchInfo =
                    HarmonyPatchResolver.AnalyzePatchMethod(methodSymbol, compilation, context.CancellationToken);
                if (patchInfo is
                    {
                        ShouldSkipAllValidation: false, ShouldSkipTargetValidation: false,
                        Target.Status: TargetResolutionStatus.Resolved, Spec.MethodNameArgumentSyntax: not null
                    } &&
                    patchInfo.Spec.MethodNameArgumentSyntax.Span.IntersectsWith(attrSyntax.Span))
                    CheckNameofSuggestion(context.ReportDiagnostic, context.SemanticModel, patchInfo, patchInfo.Target);

                return;
            }
            case TypeDeclarationSyntax typeDecl when
                context.SemanticModel.GetDeclaredSymbol(typeDecl, context.CancellationToken) is { } typeSymbol:
            {
                var classInfo =
                    HarmonyPatchResolver.AnalyzePatchClass(typeSymbol, compilation, context.CancellationToken);
                if (classInfo.ShouldSkipAllValidation)
                    return;

                foreach (var patchInfo in classInfo.PatchMethods)
                {
                    if (patchInfo.ShouldSkipAllValidation ||
                        patchInfo.ShouldSkipTargetValidation ||
                        patchInfo.Target.Status != TargetResolutionStatus.Resolved ||
                        patchInfo.Spec.MethodNameArgumentSyntax == null)
                        continue;

                    if (!patchInfo.Spec.MethodNameArgumentSyntax.Span.IntersectsWith(attrSyntax.Span))
                        continue;
                    CheckNameofSuggestion(context.ReportDiagnostic, context.SemanticModel, patchInfo, patchInfo.Target);
                    break;
                }

                break;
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
        ReportDuplicateHarmonyPatchMetadata(context, namedType);
        foreach (var member in namedType.GetMembers())
            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
                ReportDuplicateHarmonyPatchMetadata(context, method);

        var classInfo = HarmonyPatchResolver.AnalyzePatchClass(namedType, compilation, context.CancellationToken);

        if (namedType is { TypeKind: TypeKind.Class, IsAbstract: false } &&
            classInfo is
            {
                HasHarmonyPatchAttribute: false, ShouldSkipAllValidation: false, HasAnyPatchMemberForHarm008: true
            } &&
            !HarmonySymbols.HasAttribute(namedType, HarmonySymbols.HarmonyPatchCategoryAttribute) &&
            !HarmonySymbols.HasAttribute(namedType, HarmonySymbols.HarmonyPatchAllAttribute))
        {
            var classLocation = GetClassIdentifierLocation(namedType, classInfo, context);
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.MissingHarmonyPatchAttribute,
                classLocation,
                namedType.Name));
        }

        if (!classInfo.ShouldSkipAllValidation)
            ValidateHookReturnTypes(context, compilation, namedType, classInfo.HasHarmonyPatchAttribute);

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

            switch (patchInfo.Kind)
            {
                // HARM006: Prefix, Finalizer & Transpiler return types
                case PatchKind.Prefix:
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

                    break;
                }
                case PatchKind.Finalizer:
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

                    break;
                }
                case PatchKind.Transpiler:
                {
                    if (patchMethod.ReturnType.TypeKind != TypeKind.Error &&
                        !IsEnumerableOfCodeInstruction(compilation, patchMethod.ReturnType))
                    {
                        var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
                        context.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.InvalidReturnType,
                            returnLoc,
                            $"Transpiler method '{patchMethod.Name}' must return 'IEnumerable<CodeInstruction>', not '{patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
                    }

                    break;
                }
            }

            if (patchInfo.ShouldSkipTargetValidation)
            {
                ValidateDynamicPostfixReturnType(context, patchInfo.Kind, patchMethod, methodDecl, methodIdLocation);
                continue;
            }

            var target = patchInfo.Target;

            switch (target.Status)
            {
                case TargetResolutionStatus.NotFoundInReferenceAssembly:
                    ValidateDynamicPostfixReturnType(context, patchInfo.Kind, patchMethod, methodDecl,
                        methodIdLocation);
                    continue;
                case TargetResolutionStatus.NotFound:
                {
                    var loc = GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                    var kindLabel = GetMemberKindLabel(target.MethodType);
                    var targetTypeName =
                        target.TargetType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "?";
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.TargetNotFound,
                        loc,
                        kindLabel,
                        target.MemberDisplayName,
                        targetTypeName));
                    continue;
                }
                case TargetResolutionStatus.Ambiguous:
                {
                    var loc = GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                    var kindLabel = GetMemberKindLabel(target.MethodType);
                    var targetTypeName =
                        target.TargetType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "?";
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.AmbiguousTarget,
                        loc,
                        kindLabel,
                        target.MemberDisplayName,
                        targetTypeName));
                    continue;
                }
                case TargetResolutionStatus.MethodTypeMismatch:
                {
                    var targetTypeName =
                        target.TargetType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "?";
                    switch (target.MismatchKind)
                    {
                        case MethodTypeMismatchKind.PropertyWithoutMethodType:
                        {
                            var loc = GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                            var suggestion = (target.PropertyHasGetter, target.PropertyHasSetter) switch
                            {
                                (true, true) => "MethodType.Getter or MethodType.Setter",
                                (true, false) => "MethodType.Getter",
                                (false, true) => "MethodType.Setter",
                                _ => "MethodType.Getter or MethodType.Setter"
                            };
                            var props = ImmutableDictionary.CreateBuilder<string, string?>();
                            props.Add(DiagnosticPropertyKeys.MismatchKind,
                                DiagnosticPropertyKeys.MismatchPropertyWithoutMethodType);
                            props.Add(DiagnosticPropertyKeys.HasGetter, target.PropertyHasGetter ? "true" : "false");
                            props.Add(DiagnosticPropertyKeys.HasSetter, target.PropertyHasSetter ? "true" : "false");
                            context.ReportDiagnostic(Diagnostic.Create(
                                DiagnosticDescriptors.MethodTypeMismatch,
                                loc,
                                props.ToImmutable(),
                                $"'{target.MemberDisplayName}' is a property on type '{targetTypeName}'; specify {suggestion}"));
                            break;
                        }
                        case MethodTypeMismatchKind.MethodWithPropertyMethodType:
                        {
                            var loc = patchInfo.Spec.MethodTypeArgumentSyntax?.Expression.GetLocation()
                                      ?? GetTargetDiagnosticLocation(patchInfo, methodIdLocation);
                            var methodTypeName = target.MethodType == HarmonyMethodType.Getter ? "Getter" : "Setter";
                            var props = ImmutableDictionary.CreateBuilder<string, string?>();
                            props.Add(DiagnosticPropertyKeys.MismatchKind,
                                DiagnosticPropertyKeys.MismatchMethodWithPropertyMethodType);
                            props.Add(DiagnosticPropertyKeys.MethodTypeName, methodTypeName);
                            context.ReportDiagnostic(Diagnostic.Create(
                                DiagnosticDescriptors.MethodTypeMismatch,
                                loc,
                                props.ToImmutable(),
                                $"'{target.MemberDisplayName}' is a method on type '{targetTypeName}', not a property; remove MethodType.{methodTypeName}"));
                            break;
                        }
                    }

                    continue;
                }
            }

            if (target.Status != TargetResolutionStatus.Resolved || target.Method == null || target.TargetType == null)
                continue;

            var targetMethod = target.Method;
            var targetType = target.TargetType;

            // HARM006: Postfix return type (void or pass-through postfix)
            var isPassThroughPostfix = false;
            if (patchInfo.Kind == PatchKind.Postfix &&
                !patchMethod.ReturnsVoid &&
                patchMethod.ReturnType.TypeKind != TypeKind.Error)
            {
                var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
                if (targetMethod.ReturnsVoid)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"Postfix method '{patchMethod.Name}' must return 'void' because target method '{targetMethod.Name}' returns 'void'"));
                else
                {
                    var hasMatchingParam = HasMatchingPassThroughParameter(patchMethod, out var hasErrorParam);
                    var isTargetCompatible =
                        targetMethod.ReturnType == null ||
                        targetMethod.ReturnType.TypeKind == TypeKind.Error ||
                        IsTypeCompatibleBidirectional(compilation, targetMethod.ReturnType, patchMethod.ReturnType);

                    if (!isTargetCompatible)
                    {
                        var targetRetDisplay =
                            targetMethod.ReturnType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                        var patchRetDisplay =
                            patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                        context.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.InvalidReturnType,
                            returnLoc,
                            $"Postfix method '{patchMethod.Name}' return type '{patchRetDisplay}' is not compatible with target return type '{targetRetDisplay}'"));
                    }
                    else if (!hasErrorParam && !hasMatchingParam)
                    {
                        var patchRetDisplay =
                            patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                        context.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.InvalidReturnType,
                            returnLoc,
                            $"Pass-through postfix method '{patchMethod.Name}' returning '{patchRetDisplay}' must have a matching by-value first parameter of type '{patchRetDisplay}'"));
                    }
                    else if (hasMatchingParam)
                        isPassThroughPostfix = true;
                }
            }

            // Parameter validation: HARM004, HARM005, HARM007
            ValidateParameters(context, compilation, patchMethod, targetMethod, targetType, methodDecl,
                isPassThroughPostfix);
        }
    }

    private static void ValidateHookReturnTypes(
        SymbolAnalysisContext context,
        Compilation compilation,
        INamedTypeSymbol namedType,
        bool hasHarmonyPatchAttr)
    {
        foreach (var member in namedType.GetMembers())
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
                continue;

            if (HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyOptionalAttribute) ||
                HarmonySymbols.HasUnknownHarmonyAttribute(method))
                continue;

            if (method.ReturnType.TypeKind == TypeKind.Error)
                continue;

            var isILManipulator = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyILManipulatorAttribute) ||
                                  (hasHarmonyPatchAttr && string.Equals(method.Name, "ILManipulator",
                                      StringComparison.Ordinal));
            var isPrepare = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyPrepareAttribute) ||
                            (hasHarmonyPatchAttr && string.Equals(method.Name, "Prepare", StringComparison.Ordinal));
            var isTargetMethod = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyTargetMethodAttribute) ||
                                 (hasHarmonyPatchAttr && string.Equals(method.Name, "TargetMethod",
                                     StringComparison.Ordinal));
            var isTargetMethods = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyTargetMethodsAttribute) ||
                                  (hasHarmonyPatchAttr && string.Equals(method.Name, "TargetMethods",
                                      StringComparison.Ordinal));

            if (!isILManipulator && !isPrepare && !isTargetMethod && !isTargetMethods)
                continue;

            var methodDecl = GetMethodDeclaration(method, context);
            var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : GetFirstLocation(method);
            var returnDisplay = method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

            if (isILManipulator)
            {
                if (!method.ReturnsVoid)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"ILManipulator method '{method.Name}' must return 'void', not '{returnDisplay}'"));
            }
            else if (isPrepare)
            {
                if (!method.ReturnsVoid && method.ReturnType.SpecialType != SpecialType.System_Boolean)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"Prepare method '{method.Name}' must return 'void' or 'bool', not '{returnDisplay}'"));
            }
            else if (isTargetMethod)
            {
                var methodBaseType = compilation.GetTypeByMetadataName("System.Reflection.MethodBase");
                if (methodBaseType != null &&
                    (method.ReturnsVoid ||
                     !HarmonyPatchResolver.IsAssignableFrom(compilation, methodBaseType, method.ReturnType)))
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"TargetMethod method '{method.Name}' must return 'MethodBase' or a derived type, not '{returnDisplay}'"));
            }
            else if (isTargetMethods)
                if (!IsEnumerableOfMethodBaseOrDerived(compilation, method.ReturnType))
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidReturnType,
                        returnLoc,
                        $"TargetMethods method '{method.Name}' must return 'IEnumerable<MethodBase>' (or derived element type), not '{returnDisplay}'"));
        }
    }

    private static void ValidateDynamicPostfixReturnType(
        SymbolAnalysisContext context,
        PatchKind kind,
        IMethodSymbol patchMethod,
        MethodDeclarationSyntax? methodDecl,
        Location methodIdLocation)
    {
        if (kind != PatchKind.Postfix ||
            patchMethod.ReturnsVoid ||
            patchMethod.ReturnType.TypeKind == TypeKind.Error)
            return;

        if (HasMatchingPassThroughParameter(patchMethod, out var hasErrorParam) || hasErrorParam)
            return;
        var returnLoc = methodDecl != null ? methodDecl.ReturnType.GetLocation() : methodIdLocation;
        var patchRetDisplay = patchMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.InvalidReturnType,
            returnLoc,
            $"Pass-through postfix method '{patchMethod.Name}' returning '{patchRetDisplay}' must have a matching by-value first parameter of type '{patchRetDisplay}'"));
    }

    private static bool HasMatchingPassThroughParameter(IMethodSymbol patchMethod, out bool hasErrorParam)
    {
        hasErrorParam = false;
        if (patchMethod.Parameters.Length == 0)
            return false;

        var firstParam = patchMethod.Parameters[0];
        if (firstParam.Type.TypeKind != TypeKind.Error)
            return firstParam.RefKind == RefKind.None &&
                   SymbolEqualityComparer.Default.Equals(firstParam.Type, patchMethod.ReturnType);
        hasErrorParam = true;
        return false;
    }

    private static bool IsTypeCompatibleBidirectional(Compilation compilation, ITypeSymbol typeA, ITypeSymbol typeB)
    {
        return HarmonyPatchResolver.IsAssignableFrom(compilation, typeA, typeB) ||
               HarmonyPatchResolver.IsAssignableFrom(compilation, typeB, typeA);
    }

    private static bool IsEnumerableOfCodeInstruction(Compilation compilation, ITypeSymbol returnType)
    {
        var codeInstructionType = compilation.GetTypeByMetadataName(HarmonySymbols.CodeInstructionType);
        if (codeInstructionType == null)
            return true;

        var ienumerableDef = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
        return returnType is INamedTypeSymbol named &&
               SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, ienumerableDef) &&
               named.TypeArguments.Length == 1 &&
               SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], codeInstructionType);
    }

    private static bool IsEnumerableOfMethodBaseOrDerived(Compilation compilation, ITypeSymbol returnType)
    {
        var methodBaseType = compilation.GetTypeByMetadataName("System.Reflection.MethodBase");
        if (methodBaseType == null)
            return true;

        var ienumerableDef = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
        if (ienumerableDef.TypeKind == TypeKind.Error)
            return true;

        var ienumerableMethodBase = ienumerableDef.Construct(methodBaseType);
        return HarmonyPatchResolver.IsAssignableFrom(compilation, ienumerableMethodBase, returnType);
    }

    private static void ValidateParameters(
        SymbolAnalysisContext context,
        Compilation compilation,
        IMethodSymbol patchMethod,
        ResolvedTargetMethod targetMethod,
        ITypeSymbol targetType,
        MethodDeclarationSyntax? methodDecl,
        bool isPassThroughPostfix)
    {
        for (var i = 0; i < patchMethod.Parameters.Length; i++)
        {
            if (i == 0 && isPassThroughPostfix)
                continue;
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
                        ? targetMethod.DeclaringType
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
                else if (targetMethod.ReturnType != null &&
                         !HarmonyPatchResolver.IsAssignableFrom(compilation, param.Type, targetMethod.ReturnType))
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
                var fieldName = name[3..];
                var field = HarmonyPatchResolver.FindField(targetMethod.DeclaringType, fieldName, compilation);
                if (field == null)
                {
                    if (!RawMetadataMemberResolver.IsInStrippedReferenceAssembly(targetMethod.DeclaringType,
                            compilation, true))
                        context.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.InvalidInjectedParameter,
                            paramLoc,
                            $"Injected field '{fieldName}' could not be found on type '{targetMethod.DeclaringType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' or its base types"));
                }
                else if (targetMethod.IsStatic && !field.IsStatic)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInjectedParameter,
                        paramLoc,
                        $"Instance field '{fieldName}' cannot be injected when patching static member '{targetMethod.Name}'"));
                else if (field.FieldType != null && !IsFieldTypeCompatible(compilation, param, field.FieldType))
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidInjectedParameter,
                        paramLoc,
                        $"Injected field parameter '{name}' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' does not match field type '{field.FieldType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));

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
                    $"Parameter '{name}' of type '{param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' is not compatible with target parameter '{origParam.Name}' of type '{origParam.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "?"}'"));
        }
    }

    private static bool IsFieldTypeCompatible(Compilation compilation, IParameterSymbol patchParam,
        ITypeSymbol fieldType)
    {
        if (patchParam.Type.TypeKind == TypeKind.Error || fieldType.TypeKind == TypeKind.Error)
            return true;

        if (patchParam.Type.TypeKind == TypeKind.Dynamic)
            return true;

        return patchParam.RefKind is RefKind.Ref or RefKind.Out
            ? SymbolEqualityComparer.Default.Equals(patchParam.Type, fieldType)
            : HarmonyPatchResolver.IsAssignableFrom(compilation, patchParam.Type, fieldType);
    }

    private static bool IsOriginalParameterTypeCompatible(Compilation compilation, IParameterSymbol patchParam,
        ResolvedTargetParameter origParam)
    {
        if (origParam.Type == null || patchParam.Type.TypeKind == TypeKind.Error ||
            origParam.Type.TypeKind == TypeKind.Error)
            return true;

        if (patchParam.Type.TypeKind == TypeKind.Dynamic)
            return true;

        if (origParam.Type.TypeKind == TypeKind.TypeParameter &&
            patchParam.Type.SpecialType == SpecialType.System_Object)
            return true;

        return patchParam.RefKind is RefKind.Ref or RefKind.Out
            ? SymbolEqualityComparer.Default.Equals(patchParam.Type, origParam.Type)
            : HarmonyPatchResolver.IsAssignableFrom(compilation, patchParam.Type, origParam.Type);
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

        switch (target.MethodType)
        {
            case HarmonyMethodType.Getter or HarmonyMethodType.Setter:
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
                break;
            }
            case HarmonyMethodType.Normal:
            {
                var method = target.Method;
                if (method is not { CanBeReferencedByName: true } ||
                    method.Symbol is not { MethodKind: MethodKind.Ordinary } methodSymbol)
                    return;

                if (!semanticModel.IsAccessible(literal.SpanStart, methodSymbol))
                    return;

                var typeDisplay = target.TargetType.ToMinimalDisplayString(semanticModel, literal.SpanStart);
                reportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.UseNameofInsteadOfString,
                    literal.GetLocation(),
                    typeDisplay,
                    method.Name));
                break;
            }
        }
    }

    private static void ReportDuplicateHarmonyPatchMetadata(SymbolAnalysisContext context, ISymbol symbol)
    {
        var duplicates = HarmonyPatchResolver.FindDuplicateHarmonyPatchMetadata(symbol, context.CancellationToken);
        if (duplicates.IsEmpty)
            return;

        foreach (var duplicate in duplicates)
        {
            var location = duplicate.AttributeSyntax?.GetLocation() ?? GetFirstLocation(symbol);
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.DuplicateHarmonyPatchMetadata,
                location,
                duplicate.MetadataKind,
                symbol.Name));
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

        return patchInfo.Spec.TargetAttributeSyntax != null
            ? patchInfo.Spec.TargetAttributeSyntax.GetLocation()
            : fallback;
    }

    private static Location GetClassIdentifierLocation(
        INamedTypeSymbol namedType,
        HarmonyClassPatchInfo classInfo,
        SymbolAnalysisContext context)
    {
        // Prefer the partial declaration that contains a patch method with explicit attribute or [HarmonyPatch]
        foreach (var methodDecl in from pm in classInfo.PatchMethods
                 where pm.HasMethodLevelHarmonyPatch ||
                       (pm.HasExplicitPatchKindAttribute && pm.Kind != PatchKind.ReversePatch)
                 select GetMethodDeclaration(pm.Method, context))
            if (methodDecl?.Parent is TypeDeclarationSyntax parentType)
                return parentType.Identifier.GetLocation();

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