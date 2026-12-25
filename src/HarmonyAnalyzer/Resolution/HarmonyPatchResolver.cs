using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.Resolution;

internal static class HarmonyPatchResolver
{
    public static HarmonyClassPatchInfo AnalyzePatchClass(
        INamedTypeSymbol typeSymbol,
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        var hasHarmonyPatchAttr = HarmonySymbols.HasAttribute(typeSymbol, HarmonySymbols.HarmonyPatchAttribute);
        var hasOptionalOrUnknown = HarmonySymbols.HasAttribute(typeSymbol, HarmonySymbols.HarmonyOptionalAttribute) ||
                                   HarmonySymbols.HasUnknownHarmonyAttribute(typeSymbol);

        var hasPrepare = false;
        var hasCleanup = false;
        var hasTargetMethod = false;
        var hasTargetMethods = false;

        List<string> categories = new();
        foreach (var attr in typeSymbol.GetAttributes())
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchCategoryAttribute) &&
                attr.ConstructorArguments.Length == 1 &&
                attr.ConstructorArguments[0].Value is string category &&
                !string.IsNullOrEmpty(category))
                if (!categories.Contains(category, StringComparer.Ordinal))
                    categories.Add(category);

        MergedPatchSpec classSpec = new();
        ApplyHarmonyPatchAttributes(typeSymbol, compilation, classSpec, cancellationToken);

        var hasAnyPatchMemberForHarm008 = false;
        var members = typeSymbol.GetMembers();

        // First pass: detect auxiliary / dynamic hooks
        foreach (var member in members)
        {
            if (member is not IMethodSymbol method || method.MethodKind != MethodKind.Ordinary)
                continue;

            if (HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyPrepareAttribute) ||
                (hasHarmonyPatchAttr && string.Equals(method.Name, "Prepare", StringComparison.Ordinal)))
                hasPrepare = true;

            if (HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyCleanupAttribute) ||
                (hasHarmonyPatchAttr && string.Equals(method.Name, "Cleanup", StringComparison.Ordinal)))
                hasCleanup = true;

            if (HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyTargetMethodAttribute) ||
                (hasHarmonyPatchAttr && string.Equals(method.Name, "TargetMethod", StringComparison.Ordinal)))
                hasTargetMethod = true;

            if (HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyTargetMethodsAttribute) ||
                (hasHarmonyPatchAttr && string.Equals(method.Name, "TargetMethods", StringComparison.Ordinal)))
                hasTargetMethods = true;
        }

        var classSkipsAll = hasOptionalOrUnknown;
        var patchMethods = ImmutableArray.CreateBuilder<HarmonyPatchMethodInfo>();

        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (member is not IMethodSymbol method || method.MethodKind != MethodKind.Ordinary)
                continue;

            var hasMethodHarmonyPatch = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyPatchAttribute);
            var hasMethodOptionalOrUnknown =
                HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyOptionalAttribute) ||
                HarmonySymbols.HasUnknownHarmonyAttribute(method);

            var kind = DetectPatchKind(method, hasHarmonyPatchAttr || hasMethodHarmonyPatch,
                out var hasExplicitKindAttr);

            if (hasMethodHarmonyPatch ||
                (hasExplicitKindAttr && kind != PatchKind.ReversePatch))
                hasAnyPatchMemberForHarm008 = true;

            if (kind == PatchKind.None)
                continue;

            var mergedSpec = classSpec.Clone();
            if (hasMethodHarmonyPatch)
                ApplyHarmonyPatchAttributes(method, compilation, mergedSpec, cancellationToken);

            var skipAll = classSkipsAll || hasMethodOptionalOrUnknown;
            var isDynamicOrUnsupported =
                hasTargetMethod ||
                hasTargetMethods ||
                hasMethodOptionalOrUnknown ||
                classSkipsAll ||
                kind == PatchKind.ReversePatch ||
                mergedSpec.MethodType == HarmonyMethodType.Enumerator ||
                mergedSpec.MethodType == HarmonyMethodType.Async ||
                mergedSpec.HasDynamicOrUnresolvableSpec;

            var skipTargetValidation =
                skipAll ||
                hasTargetMethod ||
                hasTargetMethods ||
                kind == PatchKind.Transpiler ||
                kind == PatchKind.ReversePatch ||
                mergedSpec.MethodType == HarmonyMethodType.Enumerator ||
                mergedSpec.MethodType == HarmonyMethodType.Async ||
                mergedSpec.HasDynamicOrUnresolvableSpec ||
                mergedSpec.DeclaringType == null ||
                !HasRequiredMemberName(mergedSpec);

            var target = skipTargetValidation
                ? new ResolvedPatchTarget(
                    TargetResolutionStatus.NotApplicable,
                    mergedSpec.DeclaringType,
                    IsUnboundGeneric(mergedSpec.DeclaringType),
                    null,
                    null,
                    mergedSpec.MethodType,
                    GetMemberDisplayName(mergedSpec),
                    false)
                : ResolveTarget(mergedSpec);

            patchMethods.Add(new HarmonyPatchMethodInfo(
                method,
                kind,
                hasExplicitKindAttr,
                hasMethodHarmonyPatch,
                skipAll,
                skipTargetValidation,
                isDynamicOrUnsupported,
                mergedSpec,
                target));
        }

        // Also check nested/unrelated methods with HarmonyReversePatch attribute? Not required for HARM008 per spec.
        return new HarmonyClassPatchInfo(
            typeSymbol,
            hasHarmonyPatchAttr,
            hasPrepare,
            hasCleanup,
            hasTargetMethod,
            hasTargetMethods,
            hasOptionalOrUnknown,
            classSkipsAll,
            hasAnyPatchMemberForHarm008,
            classSpec,
            patchMethods.ToImmutable(),
            categories.ToImmutableArray());
    }

    public static HarmonyPatchMethodInfo? AnalyzePatchMethod(
        IMethodSymbol method,
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        if (method.ContainingType == null)
            return null;

        var classInfo = AnalyzePatchClass(method.ContainingType, compilation, cancellationToken);
        foreach (var pm in classInfo.PatchMethods)
            if (SymbolEqualityComparer.Default.Equals(pm.Method, method))
                return pm;

        return null;
    }

    private static bool HasRequiredMemberName(MergedPatchSpec spec)
    {
        return spec.MethodType switch
        {
            HarmonyMethodType.Constructor => true,
            HarmonyMethodType.StaticConstructor => true,
            HarmonyMethodType.Getter => spec.MethodNameSpecified && !string.IsNullOrEmpty(spec.MethodName),
            HarmonyMethodType.Setter => spec.MethodNameSpecified && !string.IsNullOrEmpty(spec.MethodName),
            _ => spec.MethodNameSpecified && !string.IsNullOrEmpty(spec.MethodName)
        };
    }

    private static string GetMemberDisplayName(MergedPatchSpec spec)
    {
        return spec.MethodType switch
        {
            HarmonyMethodType.Constructor => ".ctor",
            HarmonyMethodType.StaticConstructor => ".cctor",
            _ => spec.MethodName ?? string.Empty
        };
    }

    private static PatchKind DetectPatchKind(IMethodSymbol method, bool allowConventionalName,
        out bool hasExplicitAttribute)
    {
        hasExplicitAttribute = false;

        foreach (var attr in method.GetAttributes())
        {
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPrefixAttribute))
            {
                hasExplicitAttribute = true;
                return PatchKind.Prefix;
            }

            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPostfixAttribute))
            {
                hasExplicitAttribute = true;
                return PatchKind.Postfix;
            }

            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyTranspilerAttribute))
            {
                hasExplicitAttribute = true;
                return PatchKind.Transpiler;
            }

            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyFinalizerAttribute))
            {
                hasExplicitAttribute = true;
                return PatchKind.Finalizer;
            }

            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyReversePatchAttribute))
            {
                hasExplicitAttribute = true;
                return PatchKind.ReversePatch;
            }
        }

        if (allowConventionalName)
            return method.Name switch
            {
                "Prefix" => PatchKind.Prefix,
                "Postfix" => PatchKind.Postfix,
                "Transpiler" => PatchKind.Transpiler,
                "Finalizer" => PatchKind.Finalizer,
                "ReversePatch" => PatchKind.ReversePatch,
                _ => PatchKind.None
            };

        return PatchKind.None;
    }

    private static void ApplyHarmonyPatchAttributes(
        ISymbol symbol,
        Compilation compilation,
        MergedPatchSpec spec,
        CancellationToken cancellationToken)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (!HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchAttribute))
                continue;

            spec.HasAnyPatchAttribute = true;
            var attrSyntax = attr.ApplicationSyntaxReference?.GetSyntax(cancellationToken) as AttributeSyntax;
            if (attrSyntax != null)
                spec.TargetAttributeSyntax = attrSyntax;

            var argSyntaxes = attrSyntax?.ArgumentList?.Arguments;
            var ctor = attr.AttributeConstructor;
            if (ctor != null)
            {
                var argCount = attr.ConstructorArguments.Length;
                for (var i = 0; i < argCount; i++)
                {
                    var arg = attr.ConstructorArguments[i];
                    var param = ctor.Parameters[i];
                    var argSyntax = argSyntaxes != null && i < argSyntaxes.Value.Count
                        ? argSyntaxes.Value[i]
                        : null;

                    if (arg.Kind == TypedConstantKind.Error)
                    {
                        spec.HasDynamicOrUnresolvableSpec = true;
                        continue;
                    }

                    var paramTypeName = param.Type.ToDisplayString();

                    if (string.Equals(paramTypeName, "System.Type", StringComparison.Ordinal))
                    {
                        if (arg.Value is ITypeSymbol typeVal && typeVal.TypeKind != TypeKind.Error)
                            spec.DeclaringType = typeVal;
                        else
                            spec.HasDynamicOrUnresolvableSpec = true;
                    }
                    else if (string.Equals(paramTypeName, "string", StringComparison.Ordinal))
                    {
                        // HarmonyPatch(string typeName, string methodName, ...) vs HarmonyPatch(string methodName, ...)
                        var isTypeNameParam = string.Equals(param.Name, "typeName", StringComparison.Ordinal);
                        if (arg.Value is string strVal)
                        {
                            if (isTypeNameParam)
                            {
                                var resolvedType = compilation.GetTypeByMetadataName(strVal);
                                if (resolvedType != null)
                                    spec.DeclaringType = resolvedType;
                                else
                                    spec.HasDynamicOrUnresolvableSpec = true;
                            }
                            else
                            {
                                spec.MethodName = strVal;
                                spec.MethodNameSpecified = true;
                                if (argSyntax != null)
                                    spec.MethodNameArgumentSyntax = argSyntax;
                            }
                        }
                        else
                            spec.HasDynamicOrUnresolvableSpec = true;
                    }
                    else if (string.Equals(paramTypeName, HarmonySymbols.MethodTypeEnum, StringComparison.Ordinal))
                    {
                        if (arg.Value != null)
                        {
                            spec.MethodType = (HarmonyMethodType)Convert.ToInt32(arg.Value);
                            spec.MethodTypeSpecified = true;
                        }
                    }
                    else if (param.Type is IArrayTypeSymbol arrayType)
                    {
                        var elemTypeName = arrayType.ElementType.ToDisplayString();
                        if (string.Equals(elemTypeName, "System.Type", StringComparison.Ordinal))
                        {
                            // params Type[] with no syntax argument supplied means "not specified"
                            var isOmittedParams = param.IsParams &&
                                                  arg.Values.Length == 0 &&
                                                  (argSyntaxes == null || argSyntaxes.Value.Count <= i);
                            if (!isOmittedParams && !arg.IsNull)
                            {
                                if (TryReadTypeArray(arg, out var types))
                                    spec.ArgumentTypes = types;
                                else
                                    spec.HasDynamicOrUnresolvableSpec = true;
                            }
                        }
                        else if (string.Equals(elemTypeName, HarmonySymbols.ArgumentTypeEnum, StringComparison.Ordinal))
                        {
                            var isOmittedParams = param.IsParams &&
                                                  arg.Values.Length == 0 &&
                                                  (argSyntaxes == null || argSyntaxes.Value.Count <= i);
                            if (!isOmittedParams && !arg.IsNull)
                            {
                                if (TryReadArgumentTypeArray(arg, out var variations))
                                    spec.ArgumentVariations = variations;
                                else
                                    spec.HasDynamicOrUnresolvableSpec = true;
                            }
                        }
                    }
                }
            }

            // Named arguments (e.g., declaringType = ..., methodName = ..., methodType = ..., argumentTypes = ...)
            foreach (var named in attr.NamedArguments)
            {
                if (named.Value.Kind == TypedConstantKind.Error)
                {
                    spec.HasDynamicOrUnresolvableSpec = true;
                    continue;
                }

                switch (named.Key)
                {
                    case "declaringType":
                        if (named.Value.Value is ITypeSymbol dt && dt.TypeKind != TypeKind.Error)
                            spec.DeclaringType = dt;
                        else
                            spec.HasDynamicOrUnresolvableSpec = true;
                        break;

                    case "methodName":
                        if (named.Value.Value is string mn)
                        {
                            spec.MethodName = mn;
                            spec.MethodNameSpecified = true;
                            spec.MethodNameArgumentSyntax = FindNamedArgumentSyntax(attrSyntax, "methodName");
                        }
                        else
                            spec.HasDynamicOrUnresolvableSpec = true;

                        break;

                    case "methodType":
                        if (named.Value.Value != null)
                        {
                            spec.MethodType = (HarmonyMethodType)Convert.ToInt32(named.Value.Value);
                            spec.MethodTypeSpecified = true;
                        }

                        break;

                    case "argumentTypes":
                        if (!named.Value.IsNull)
                        {
                            if (TryReadTypeArray(named.Value, out var types))
                                spec.ArgumentTypes = types;
                            else
                                spec.HasDynamicOrUnresolvableSpec = true;
                        }

                        break;

                    case "argumentVariations":
                        if (!named.Value.IsNull)
                        {
                            if (TryReadArgumentTypeArray(named.Value, out var variations))
                                spec.ArgumentVariations = variations;
                            else
                                spec.HasDynamicOrUnresolvableSpec = true;
                        }

                        break;
                }
            }

            // If constructor/static constructor was inferred via MethodType with no name
            if (attrSyntax != null && !spec.MethodNameSpecified)
            {
                // Keep MethodNameArgumentSyntax null if not specified
            }
        }
    }

    private static AttributeArgumentSyntax? FindNamedArgumentSyntax(AttributeSyntax? attrSyntax, string name)
    {
        if (attrSyntax?.ArgumentList == null)
            return null;

        foreach (var arg in attrSyntax.ArgumentList.Arguments)
            if (arg.NameEquals != null &&
                string.Equals(arg.NameEquals.Name.Identifier.ValueText, name, StringComparison.Ordinal))
                return arg;

        return null;
    }

    private static bool TryReadTypeArray(TypedConstant constant, out ImmutableArray<ITypeSymbol> result)
    {
        if (constant.Kind != TypedConstantKind.Array)
        {
            result = ImmutableArray<ITypeSymbol>.Empty;
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>(constant.Values.Length);
        foreach (var item in constant.Values)
            if (item.Value is ITypeSymbol t && t.TypeKind != TypeKind.Error)
                builder.Add(t);
            else
            {
                result = ImmutableArray<ITypeSymbol>.Empty;
                return false;
            }

        result = builder.ToImmutable();
        return true;
    }

    private static bool TryReadArgumentTypeArray(TypedConstant constant, out ImmutableArray<HarmonyArgumentType> result)
    {
        if (constant.Kind != TypedConstantKind.Array)
        {
            result = ImmutableArray<HarmonyArgumentType>.Empty;
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<HarmonyArgumentType>(constant.Values.Length);
        foreach (var item in constant.Values)
            if (item.Value != null)
                builder.Add((HarmonyArgumentType)Convert.ToInt32(item.Value));
            else
            {
                result = ImmutableArray<HarmonyArgumentType>.Empty;
                return false;
            }

        result = builder.ToImmutable();
        return true;
    }

    public static bool IsUnboundGeneric(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol named && named.IsUnboundGenericType;
    }

    private static ITypeSymbol GetSearchType(ITypeSymbol targetType)
    {
        if (targetType is INamedTypeSymbol named && named.IsUnboundGenericType)
            return named.OriginalDefinition;

        return targetType;
    }

    private static ResolvedPatchTarget ResolveTarget(MergedPatchSpec spec)
    {
        var targetType = spec.DeclaringType!;
        var isUnboundGeneric = IsUnboundGeneric(targetType);
        var searchType = GetSearchType(targetType);
        var displayName = GetMemberDisplayName(spec);

        return spec.MethodType switch
        {
            HarmonyMethodType.Constructor => ResolveConstructor(targetType, searchType, isUnboundGeneric, spec,
                displayName),
            HarmonyMethodType.StaticConstructor => ResolveStaticConstructor(targetType, searchType, isUnboundGeneric,
                displayName),
            HarmonyMethodType.Getter => ResolvePropertyAccessor(targetType, searchType, isUnboundGeneric, spec, true),
            HarmonyMethodType.Setter => ResolvePropertyAccessor(targetType, searchType, isUnboundGeneric, spec, false),
            _ => ResolveMethod(targetType, searchType, isUnboundGeneric, spec)
        };
    }

    private static ResolvedPatchTarget ResolveConstructor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec,
        string displayName)
    {
        if (searchType is not INamedTypeSymbol named)
            return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, false);

        List<IMethodSymbol> ctors = new();
        foreach (var ctor in named.InstanceConstructors)
            if (ctor.MethodKind == MethodKind.Constructor && !ctor.IsStatic)
                ctors.Add(ctor);

        var isOverloaded = ctors.Count > 1;
        if (ctors.Count == 0)
            return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, false);

        if (spec.ArgumentTypes == null)
        {
            if (ctors.Count == 1)
                return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, ctors[0],
                    null, HarmonyMethodType.Constructor, displayName, false);

            return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, true);
        }

        var matches = FilterBySignature(ctors, spec.ArgumentTypes.Value, spec.ArgumentVariations);
        if (matches.Count == 1)
            return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, matches[0],
                null, HarmonyMethodType.Constructor, displayName, isOverloaded);

        if (matches.Count > 1)
            return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, isOverloaded);

        return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
            HarmonyMethodType.Constructor, displayName, isOverloaded);
    }

    private static ResolvedPatchTarget ResolveStaticConstructor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        string displayName)
    {
        if (searchType is INamedTypeSymbol named)
            foreach (var cctor in named.StaticConstructors)
                if (!cctor.IsImplicitlyDeclared || named.StaticConstructors.Length == 1)
                    return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, cctor,
                        null, HarmonyMethodType.StaticConstructor, displayName, false);

        return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
            HarmonyMethodType.StaticConstructor, displayName, false);
    }

    private static ResolvedPatchTarget ResolvePropertyAccessor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec,
        bool isGetter)
    {
        var propName = spec.MethodName ?? string.Empty;
        var methodType = isGetter ? HarmonyMethodType.Getter : HarmonyMethodType.Setter;

        var totalCount = 0;
        List<IPropertySymbol> allMatchingProps = new();

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            List<IPropertySymbol> levelMatches = new();
            foreach (var member in current.GetMembers())
            {
                if (member is not IPropertySymbol prop)
                    continue;

                var nameMatches = propName.Length == 0
                    ? prop.IsIndexer
                    : string.Equals(prop.Name, propName, StringComparison.Ordinal) ||
                      string.Equals(prop.MetadataName, propName, StringComparison.Ordinal);

                if (!nameMatches)
                    continue;

                var accessor = isGetter ? prop.GetMethod : prop.SetMethod;
                if (accessor == null)
                    continue;

                levelMatches.Add(prop);
            }

            if (levelMatches.Count > 0)
            {
                totalCount += levelMatches.Count;
                allMatchingProps.AddRange(levelMatches);
            }
        }

        var isOverloaded = totalCount > 1;
        if (allMatchingProps.Count == 0)
            return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
                methodType, propName, false);

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            List<IPropertySymbol> levelProps = new();
            foreach (var prop in allMatchingProps)
                if (SymbolEqualityComparer.Default.Equals(prop.ContainingType, current))
                    levelProps.Add(prop);

            if (levelProps.Count == 0)
                continue;

            if (spec.ArgumentTypes == null)
            {
                if (levelProps.Count == 1)
                {
                    var p = levelProps[0];
                    var accessor = (isGetter ? p.GetMethod : p.SetMethod)!;
                    return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                        accessor, p, methodType, propName, isOverloaded);
                }

                return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                    null, methodType, propName, true);
            }

            List<IPropertySymbol> sigMatches = new();
            foreach (var p in levelProps)
            {
                var accessor = (isGetter ? p.GetMethod : p.SetMethod)!;
                if (ParametersMatch(p.Parameters, spec.ArgumentTypes.Value, spec.ArgumentVariations) ||
                    ParametersMatch(accessor.Parameters, spec.ArgumentTypes.Value, spec.ArgumentVariations))
                    sigMatches.Add(p);
            }

            if (sigMatches.Count == 1)
            {
                var p = sigMatches[0];
                var accessor = (isGetter ? p.GetMethod : p.SetMethod)!;
                return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, accessor,
                    p, methodType, propName, isOverloaded);
            }

            if (sigMatches.Count > 1)
                return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                    null, methodType, propName, isOverloaded);
        }

        return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
            methodType, propName, isOverloaded);
    }

    private static ResolvedPatchTarget ResolveMethod(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec)
    {
        var methodName = spec.MethodName ?? string.Empty;
        var totalCandidates = 0;

        foreach (var current in EnumerateTypeHierarchy(searchType))
        foreach (var member in current.GetMembers(methodName))
            if (member is IMethodSymbol m &&
                m.MethodKind != MethodKind.Constructor &&
                m.MethodKind != MethodKind.StaticConstructor &&
                m.MethodKind != MethodKind.Destructor)
                totalCandidates++;

        var isOverloaded = totalCandidates > 1;
        if (totalCandidates == 0)
            return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
                spec.MethodType, methodName, false);

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            List<IMethodSymbol> levelMethods = new();
            foreach (var member in current.GetMembers(methodName))
                if (member is IMethodSymbol m &&
                    m.MethodKind != MethodKind.Constructor &&
                    m.MethodKind != MethodKind.StaticConstructor &&
                    m.MethodKind != MethodKind.Destructor)
                    levelMethods.Add(m);

            if (levelMethods.Count == 0)
                continue;

            if (spec.ArgumentTypes == null)
            {
                if (levelMethods.Count == 1)
                    return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                        levelMethods[0], null, spec.MethodType, methodName, isOverloaded);

                // If a subclass overrides/hides multiple overloads vs defines multiple overloads:
                return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                    null, spec.MethodType, methodName, true);
            }

            var matches = FilterBySignature(levelMethods, spec.ArgumentTypes.Value, spec.ArgumentVariations);
            if (matches.Count == 1)
                return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                    matches[0], null, spec.MethodType, methodName, isOverloaded);

            if (matches.Count > 1)
                return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                    null, spec.MethodType, methodName, isOverloaded);
        }

        return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
            spec.MethodType, methodName, isOverloaded);
    }

    public static IEnumerable<ITypeSymbol> EnumerateTypeHierarchy(ITypeSymbol type)
    {
        HashSet<ITypeSymbol> visited = new(SymbolEqualityComparer.Default);
        var current = type;
        while (current != null)
        {
            if (visited.Add(current))
                yield return current;

            current = current.BaseType;
        }

        if (type.TypeKind == TypeKind.Interface)
            foreach (var iface in type.AllInterfaces)
                if (visited.Add(iface))
                    yield return iface;
    }

    private static List<IMethodSymbol> FilterBySignature(
        List<IMethodSymbol> methods,
        ImmutableArray<ITypeSymbol> argTypes,
        ImmutableArray<HarmonyArgumentType>? argVariations)
    {
        List<IMethodSymbol> matches = new();
        foreach (var m in methods)
            if (ParametersMatch(m.Parameters, argTypes, argVariations))
                matches.Add(m);

        return matches;
    }

    private static bool ParametersMatch(
        ImmutableArray<IParameterSymbol> parameters,
        ImmutableArray<ITypeSymbol> argTypes,
        ImmutableArray<HarmonyArgumentType>? argVariations)
    {
        if (parameters.Length != argTypes.Length)
            return false;

        for (var i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];
            var expectedType = argTypes[i];

            if (argVariations.HasValue && i < argVariations.Value.Length)
            {
                var variation = argVariations.Value[i];
                switch (variation)
                {
                    case HarmonyArgumentType.Ref:
                        if (param.RefKind != RefKind.Ref && param.RefKind != RefKind.In &&
                            param.RefKind != RefKind.RefReadOnlyParameter)
                            return false;
                        break;
                    case HarmonyArgumentType.Out:
                        if (param.RefKind != RefKind.Out)
                            return false;
                        break;
                    case HarmonyArgumentType.Pointer:
                        if (param.Type is not IPointerTypeSymbol)
                            return false;
                        break;
                    case HarmonyArgumentType.Normal:
                        if (param.RefKind != RefKind.None)
                            return false;
                        break;
                }

                if (variation == HarmonyArgumentType.Pointer && param.Type is IPointerTypeSymbol ptr)
                {
                    if (SymbolEqualityComparer.Default.Equals(ptr, expectedType) ||
                        SymbolEqualityComparer.Default.Equals(ptr.PointedAtType, expectedType))
                        continue;

                    return false;
                }
            }

            if (!SymbolEqualityComparer.Default.Equals(param.Type, expectedType))
                return false;
        }

        return true;
    }

    public static bool IsAssignableFrom(Compilation compilation, ITypeSymbol targetParamType, ITypeSymbol sourceType)
    {
        if (targetParamType.TypeKind == TypeKind.Error || sourceType.TypeKind == TypeKind.Error)
            return true;

        if (targetParamType.TypeKind == TypeKind.Dynamic)
            return true;

        if (SymbolEqualityComparer.Default.Equals(targetParamType, sourceType))
            return true;

        if (sourceType is ITypeParameterSymbol && targetParamType.SpecialType == SpecialType.System_Object)
            return true;

        if (sourceType.TypeKind == TypeKind.TypeParameter || targetParamType.TypeKind == TypeKind.TypeParameter)
            if (targetParamType.SpecialType == SpecialType.System_Object)
                return true;

        var conversion = compilation.ClassifyConversion(sourceType, targetParamType);
        return conversion.IsIdentity || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));
    }

    public static IFieldSymbol? FindField(ITypeSymbol type, string fieldName)
    {
        var searchType = GetSearchType(type);
        foreach (var current in EnumerateTypeHierarchy(searchType))
        foreach (var member in current.GetMembers(fieldName))
            if (member is IFieldSymbol field)
                return field;

        return null;
    }

    public static IParameterSymbol? ResolveOriginalParameter(
        IMethodSymbol patchMethod,
        IParameterSymbol patchParam,
        IMethodSymbol targetMethod)
    {
        // 1. Parameter-level [HarmonyArgument("name")] or [HarmonyArgument(index)]
        foreach (var attr in patchParam.GetAttributes())
        {
            if (!HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyArgumentAttribute))
                continue;

            if (attr.ConstructorArguments.Length >= 1)
            {
                var first = attr.ConstructorArguments[0];
                if (first.Value is string origName)
                    return FindParameterByName(targetMethod, origName);
                if (first.Value is int origIndex)
                    return origIndex >= 0 && origIndex < targetMethod.Parameters.Length
                        ? targetMethod.Parameters[origIndex]
                        : null;
            }
        }

        // 2. Method-level and class-level [HarmonyArgument("orig", "alias")] / [HarmonyArgument(index, "alias")]
        var aliased = FindParameterFromAliasAttributes(patchMethod, patchParam.Name, targetMethod);
        if (aliased != null)
            return aliased;

        if (patchMethod.ContainingType != null)
        {
            aliased = FindParameterFromAliasAttributes(patchMethod.ContainingType, patchParam.Name, targetMethod);
            if (aliased != null)
                return aliased;
        }

        // 3. Positional __0, __1, ...
        if (patchParam.Name.Length >= 3 &&
            patchParam.Name[0] == '_' &&
            patchParam.Name[1] == '_' &&
            int.TryParse(patchParam.Name.Substring(2), out var posIndex) &&
            posIndex >= 0)
            return posIndex < targetMethod.Parameters.Length
                ? targetMethod.Parameters[posIndex]
                : null;

        // 4. Direct name match
        return FindParameterByName(targetMethod, patchParam.Name);
    }

    private static IParameterSymbol? FindParameterFromAliasAttributes(
        ISymbol symbol,
        string aliasName,
        IMethodSymbol targetMethod)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (!HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyArgumentAttribute))
                continue;

            if (attr.ConstructorArguments.Length == 2 &&
                attr.ConstructorArguments[1].Value is string newName &&
                string.Equals(newName, aliasName, StringComparison.Ordinal))
            {
                var first = attr.ConstructorArguments[0];
                if (first.Value is string origName)
                    return FindParameterByName(targetMethod, origName);
                if (first.Value is int origIndex)
                    return origIndex >= 0 && origIndex < targetMethod.Parameters.Length
                        ? targetMethod.Parameters[origIndex]
                        : null;
            }
        }

        return null;
    }

    private static IParameterSymbol? FindParameterByName(IMethodSymbol targetMethod, string name)
    {
        foreach (var p in targetMethod.Parameters)
            if (string.Equals(p.Name, name, StringComparison.Ordinal))
                return p;

        return null;
    }

    public static ImmutableArray<AvailableParameterCandidate> GetAvailableInjectedParameters(
        IMethodSymbol patchMethod,
        PatchKind kind,
        IMethodSymbol targetMethod,
        ITypeSymbol targetType,
        Compilation compilation)
    {
        if (kind != PatchKind.Prefix && kind != PatchKind.Postfix && kind != PatchKind.Finalizer)
            return ImmutableArray<AvailableParameterCandidate>.Empty;

        HashSet<string> existingNames = new(StringComparer.Ordinal);
        HashSet<IParameterSymbol> satisfiedOriginals = new(SymbolEqualityComparer.Default);

        foreach (var p in patchMethod.Parameters)
        {
            existingNames.Add(p.Name);
            var orig = ResolveOriginalParameter(patchMethod, p, targetMethod);
            if (orig != null)
                satisfiedOriginals.Add(orig);
        }

        var candidates = ImmutableArray.CreateBuilder<AvailableParameterCandidate>();

        // 1. __instance (only if target is non-static; ref for value type)
        if (!targetMethod.IsStatic && !existingNames.Contains(HarmonySymbols.InstanceParam))
        {
            var instanceType = IsUnboundGeneric(targetType) ? targetMethod.ContainingType : targetType;
            var refKind = instanceType.IsValueType ? RefKind.Ref : RefKind.None;
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.InstanceParam,
                instanceType,
                refKind,
                null,
                null,
                "instance"));
        }

        // 2. __result (only if target is non-void)
        if (!targetMethod.ReturnsVoid && !existingNames.Contains(HarmonySymbols.ResultParam))
        {
            var returnType = targetMethod.ReturnType;
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.ResultParam,
                returnType,
                RefKind.Ref,
                null,
                null,
                "result (ref)"));
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.ResultParam,
                returnType,
                RefKind.None,
                null,
                null,
                "result"));
        }

        // 3. Original parameters
        foreach (var origParam in targetMethod.Parameters)
        {
            if (satisfiedOriginals.Contains(origParam) || existingNames.Contains(origParam.Name))
                continue;

            candidates.Add(new AvailableParameterCandidate(
                origParam.Name,
                origParam.Type,
                origParam.RefKind,
                null,
                null,
                "original parameter"));
        }

        // 4. Common specials
        if (!existingNames.Contains(HarmonySymbols.StateParam))
        {
            ITypeSymbol objectType = compilation.GetSpecialType(SpecialType.System_Object);
            var stateRefKind = kind == PatchKind.Prefix ? RefKind.Out : RefKind.None;
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.StateParam,
                objectType,
                stateRefKind,
                null,
                null,
                "state"));
        }

        if (!existingNames.Contains(HarmonySymbols.OriginalMethodParam))
        {
            ITypeSymbol? methodBaseType = compilation.GetTypeByMetadataName("System.Reflection.MethodBase");
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.OriginalMethodParam,
                methodBaseType,
                RefKind.None,
                "MethodBase",
                "System.Reflection",
                "originalMethod"));
        }

        if ((kind == PatchKind.Postfix || kind == PatchKind.Finalizer) &&
            !existingNames.Contains(HarmonySymbols.RunOriginalParam))
        {
            ITypeSymbol boolType = compilation.GetSpecialType(SpecialType.System_Boolean);
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.RunOriginalParam,
                boolType,
                RefKind.None,
                null,
                null,
                "runOriginal"));
        }

        if (kind == PatchKind.Finalizer && !existingNames.Contains(HarmonySymbols.ExceptionParam))
        {
            ITypeSymbol? exceptionType = compilation.GetTypeByMetadataName("System.Exception");
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.ExceptionParam,
                exceptionType,
                RefKind.None,
                "Exception",
                "System",
                "exception"));
        }

        return candidates.ToImmutable();
    }
}