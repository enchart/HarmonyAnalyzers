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

        List<string> categories = [];
        foreach (var attr in typeSymbol.GetAttributes())
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchCategoryAttribute) &&
                attr.ConstructorArguments is [{ Value: string category } _] &&
                !string.IsNullOrEmpty(category))
                if (!categories.Contains(category, StringComparer.Ordinal))
                    categories.Add(category);

        var classSpec = new MergedPatchSpec();
        ApplyHarmonyPatchAttributes(typeSymbol, compilation, classSpec, cancellationToken);

        var hasAnyPatchMemberForHarm008 = false;
        var members = typeSymbol.GetMembers();

        // First pass: detect auxiliary / dynamic hooks
        foreach (var member in members)
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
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

        var patchMethods = ImmutableArray.CreateBuilder<HarmonyPatchMethodInfo>();

        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
                continue;

            var hasMethodHarmonyPatch = HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyPatchAttribute);
            var hasMethodOptionalOrUnknown =
                HarmonySymbols.HasAttribute(method, HarmonySymbols.HarmonyOptionalAttribute) ||
                HarmonySymbols.HasUnknownHarmonyAttribute(method);

            var kind = DetectPatchKind(method, hasHarmonyPatchAttr || hasMethodHarmonyPatch,
                out var hasExplicitKindAttr);

            if (!hasAnyPatchMemberForHarm008 && HarmonySymbols.HasAnyPatchMethodAttribute(method))
                hasAnyPatchMemberForHarm008 = true;

            if (kind == PatchKind.None)
                continue;

            var mergedSpec = classSpec.Clone();
            if (hasMethodHarmonyPatch)
                ApplyHarmonyPatchAttributes(method, compilation, mergedSpec, cancellationToken);

            var skipAll = hasOptionalOrUnknown || hasMethodOptionalOrUnknown;
            var isDynamicOrUnsupported =
                hasTargetMethod ||
                hasTargetMethods ||
                hasMethodOptionalOrUnknown ||
                hasOptionalOrUnknown ||
                kind == PatchKind.ReversePatch ||
                mergedSpec.MethodType == HarmonyMethodType.Enumerator ||
                mergedSpec.MethodType == HarmonyMethodType.Async ||
                mergedSpec.HasDynamicOrUnresolvableSpec;

            var hasExplicitBlankName = HasExplicitBlankMethodName(mergedSpec);

            var skipTargetValidation =
                skipAll ||
                hasTargetMethod ||
                hasTargetMethods ||
                kind == PatchKind.Transpiler ||
                kind == PatchKind.ReversePatch ||
                mergedSpec.HasDynamicOrUnresolvableSpec ||
                mergedSpec.DeclaringType == null ||
                (!hasExplicitBlankName &&
                 (mergedSpec.MethodType == HarmonyMethodType.Enumerator ||
                  mergedSpec.MethodType == HarmonyMethodType.Async ||
                  !HasRequiredMemberName(mergedSpec)));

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
                : hasExplicitBlankName
                    ? new ResolvedPatchTarget(
                        TargetResolutionStatus.NotFound,
                        mergedSpec.DeclaringType,
                        IsUnboundGeneric(mergedSpec.DeclaringType),
                        null,
                        null,
                        mergedSpec.MethodType,
                        GetMemberDisplayName(mergedSpec),
                        false)
                    : ResolveTarget(mergedSpec, compilation);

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
            hasOptionalOrUnknown,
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
        return Enumerable.FirstOrDefault(classInfo.PatchMethods,
            pm => SymbolEqualityComparer.Default.Equals(pm.Method, method));
    }

    public static MergedPatchSpec ResolvePatchSpecForSymbol(
        ISymbol symbol,
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        var spec = new MergedPatchSpec();
        if (symbol is IMethodSymbol { ContainingType: { } containingType })
            ApplyHarmonyPatchAttributes(containingType, compilation, spec, cancellationToken);

        ApplyHarmonyPatchAttributes(symbol, compilation, spec, cancellationToken);
        return spec;
    }

    public static ImmutableArray<TargetMemberCandidate> EnumerateTargetMethods(
        INamedTypeSymbol targetType,
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        var searchType = targetType.IsUnboundGenericType ? targetType.OriginalDefinition : targetType;
        var cacheKey = BuildTargetTypeCacheKey(searchType);
        if (RawMetadataMemberResolver.TryGetCachedTargetMethods(compilation, cacheKey, out var cached))
            return cached;

        var useFallback = compilation.Options.MetadataImportOptions != MetadataImportOptions.All;
        var byName =
            new Dictionary<string, (INamedTypeSymbol DeclaringType, bool IsDeclaredOnTarget, Accessibility Accessibility
                , int OverloadCount, bool HasOverride)>(StringComparer.Ordinal);

        var isFirst = true;
        foreach (var current in EnumerateCompletionTypeHierarchy(searchType))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isDeclaredOnTarget = isFirst;
            isFirst = false;

            if (useFallback &&
                RawMetadataMemberResolver.IsExternalAssemblyType(current, compilation) &&
                RawMetadataMemberResolver.TryEnumerateMethods(current, compilation, out var rawMethods,
                    cancellationToken))
            {
                foreach (var rawMethod in rawMethods)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddMethodCandidate(byName, rawMethod.Name, current, isDeclaredOnTarget, rawMethod.Accessibility,
                        rawMethod.IsOverride, rawMethod.IsVirtual);
                }

                continue;
            }

            foreach (var member in current.GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsImplicitlyDeclared: false } method)
                    continue;

                if (RawMetadataMemberResolver.IsExcludedMethodName(method.Name))
                    continue;

                var isVirtual = method.IsVirtual || method.IsOverride || method.IsAbstract;
                AddMethodCandidate(byName, method.Name, current, isDeclaredOnTarget, method.DeclaredAccessibility,
                    method.IsOverride, isVirtual);
            }
        }

        var builder = ImmutableArray.CreateBuilder<TargetMemberCandidate>(byName.Count);
        foreach (var kvp in byName)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var info = kvp.Value;
            builder.Add(new TargetMemberCandidate(
                kvp.Key,
                TargetMemberKind.Method,
                info.DeclaringType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                info.IsDeclaredOnTarget,
                info.Accessibility,
                info.OverloadCount));
        }

        var result = builder.MoveToImmutable();
        RawMetadataMemberResolver.CacheTargetMethods(compilation, cacheKey, result);
        return result;
    }

    public static ImmutableArray<TargetMemberCandidate> EnumerateTargetProperties(
        INamedTypeSymbol targetType,
        Compilation compilation,
        CancellationToken cancellationToken = default)
    {
        var searchType = targetType.IsUnboundGenericType ? targetType.OriginalDefinition : targetType;
        var cacheKey = BuildTargetTypeCacheKey(searchType);
        if (RawMetadataMemberResolver.TryGetCachedTargetProperties(compilation, cacheKey, out var cached))
            return cached;

        var useFallback = compilation.Options.MetadataImportOptions != MetadataImportOptions.All;
        var byName =
            new Dictionary<string, (INamedTypeSymbol DeclaringType, bool IsDeclaredOnTarget, Accessibility Accessibility
                , bool HasGetter, bool HasSetter)>(StringComparer.Ordinal);

        var isFirst = true;
        foreach (var current in EnumerateCompletionTypeHierarchy(searchType))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isDeclaredOnTarget = isFirst;
            isFirst = false;

            if (useFallback &&
                RawMetadataMemberResolver.IsExternalAssemblyType(current, compilation) &&
                RawMetadataMemberResolver.TryEnumerateProperties(current, compilation, out var rawProperties,
                    cancellationToken))
            {
                foreach (var rawProp in rawProperties)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddPropertyCandidate(byName, rawProp.Name, current, isDeclaredOnTarget, rawProp.Accessibility,
                        rawProp.HasGetter, rawProp.HasSetter);
                }

                continue;
            }

            foreach (var member in current.GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (member is not IPropertySymbol { IsImplicitlyDeclared: false } prop)
                    continue;

                var propName = prop.IsIndexer ? prop.MetadataName : prop.Name;
                if (string.IsNullOrEmpty(propName) || propName.IndexOf('<') >= 0 || propName.IndexOf('>') >= 0)
                    continue;

                var hasGetter = prop.GetMethod != null;
                var hasSetter = prop.SetMethod != null;
                if (!hasGetter && !hasSetter)
                    continue;

                AddPropertyCandidate(byName, propName, current, isDeclaredOnTarget, prop.DeclaredAccessibility,
                    hasGetter, hasSetter);
            }
        }

        var builder = ImmutableArray.CreateBuilder<TargetMemberCandidate>(byName.Count);
        foreach (var kvp in byName)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var info = kvp.Value;
            builder.Add(new TargetMemberCandidate(
                kvp.Key,
                TargetMemberKind.Property,
                info.DeclaringType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                info.IsDeclaredOnTarget,
                info.Accessibility,
                1,
                info.HasGetter,
                info.HasSetter));
        }

        var result = builder.MoveToImmutable();
        RawMetadataMemberResolver.CacheTargetProperties(compilation, cacheKey, result);
        return result;
    }

    private static string BuildTargetTypeCacheKey(INamedTypeSymbol searchType)
    {
        var assemblyIdentity = searchType.ContainingAssembly?.Identity.ToString() ?? string.Empty;
        var typeName = searchType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return assemblyIdentity + "|" + typeName;
    }

    private static void AddMethodCandidate(
        Dictionary<string, (INamedTypeSymbol DeclaringType, bool IsDeclaredOnTarget, Accessibility Accessibility, int
            OverloadCount, bool HasOverride)> byName,
        string name,
        INamedTypeSymbol declaringType,
        bool isDeclaredOnTarget,
        Accessibility accessibility,
        bool isOverride,
        bool isVirtual)
    {
        if (byName.TryGetValue(name, out var existing))
        {
            var sameDeclaringType = SymbolEqualityComparer.Default.Equals(existing.DeclaringType, declaringType);
            var updatedAccessibility = sameDeclaringType
                ? RawMetadataMemberResolver.GetHigherAccessibility(existing.Accessibility, accessibility)
                : existing.Accessibility;
            var isOverriddenBaseSlot = !sameDeclaringType && existing.HasOverride && isVirtual;
            var updatedCount = isOverriddenBaseSlot
                ? existing.OverloadCount
                : existing.OverloadCount + 1;
            byName[name] = (
                existing.DeclaringType,
                existing.IsDeclaredOnTarget,
                updatedAccessibility,
                updatedCount,
                existing.HasOverride || isOverride);
        }
        else
            byName.Add(name, (declaringType, isDeclaredOnTarget, accessibility, 1, isOverride));
    }

    private static void AddPropertyCandidate(
        Dictionary<string, (INamedTypeSymbol DeclaringType, bool IsDeclaredOnTarget, Accessibility Accessibility, bool
            HasGetter, bool HasSetter)> byName,
        string name,
        INamedTypeSymbol declaringType,
        bool isDeclaredOnTarget,
        Accessibility accessibility,
        bool hasGetter,
        bool hasSetter)
    {
        if (byName.TryGetValue(name, out var existing))
        {
            var sameDeclaringType = SymbolEqualityComparer.Default.Equals(existing.DeclaringType, declaringType);
            var updatedAccessibility = sameDeclaringType
                ? RawMetadataMemberResolver.GetHigherAccessibility(existing.Accessibility, accessibility)
                : existing.Accessibility;
            byName[name] = (
                existing.DeclaringType,
                existing.IsDeclaredOnTarget,
                updatedAccessibility,
                existing.HasGetter || hasGetter,
                existing.HasSetter || hasSetter);
        }
        else
            byName.Add(name, (declaringType, isDeclaredOnTarget, accessibility, hasGetter, hasSetter));
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateCompletionTypeHierarchy(INamedTypeSymbol targetType)
    {
        var targetIsObject = targetType.SpecialType == SpecialType.System_Object;
        var visited = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var current = targetType;
        while (current != null)
        {
            if (!targetIsObject && current.SpecialType == SpecialType.System_Object)
                break;

            if (visited.Add(current))
                yield return current;

            current = current.BaseType;
        }

        if (targetType.TypeKind != TypeKind.Interface)
            yield break;

        foreach (var iface in targetType.AllInterfaces)
            if (visited.Add(iface))
                yield return iface;
    }

    private static bool IsMethodTypeRequiringName(HarmonyMethodType methodType)
    {
        return methodType is
            HarmonyMethodType.Normal or
            HarmonyMethodType.Getter or
            HarmonyMethodType.Setter or
            HarmonyMethodType.Enumerator or
            HarmonyMethodType.Async;
    }

    private static bool HasExplicitBlankMethodName(MergedPatchSpec spec)
    {
        return spec.MethodNameSpecified &&
               spec.MethodName != null &&
               string.IsNullOrWhiteSpace(spec.MethodName) &&
               IsMethodTypeRequiringName(spec.MethodType);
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

    public static ImmutableArray<DuplicatePatchMetadataInfo> FindDuplicateHarmonyPatchMetadata(
        ISymbol symbol,
        CancellationToken cancellationToken = default)
    {
        var attributes = symbol.GetAttributes();
        var patchAttrCount = 0;
        foreach (var attr in attributes)
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchAttribute))
            {
                patchAttrCount++;
                if (patchAttrCount >= 2)
                    break;
            }

        if (patchAttrCount < 2)
            return ImmutableArray<DuplicatePatchMetadataInfo>.Empty;

        var seenDeclaringType = false;
        var seenMethodName = false;
        var seenMethodType = false;
        var seenArgumentTypes = false;
        ImmutableArray<DuplicatePatchMetadataInfo>.Builder? duplicates = null;

        foreach (var attr in attributes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchAttribute))
                continue;

            var hasDeclaringType = false;
            var hasMethodName = false;
            var hasMethodType = false;
            var hasArgumentTypes = false;

            var attrSyntax = attr.ApplicationSyntaxReference?.GetSyntax(cancellationToken) as AttributeSyntax;
            var argSyntaxes = attrSyntax?.ArgumentList?.Arguments;
            var ctor = attr.AttributeConstructor;
            if (ctor != null)
            {
                var argCount = attr.ConstructorArguments.Length;
                for (var i = 0; i < argCount; i++)
                {
                    var arg = attr.ConstructorArguments[i];
                    var param = ctor.Parameters[i];
                    var argSyntax = FindConstructorArgumentSyntax(argSyntaxes, i, param.Name);

                    if (param.HasExplicitDefaultValue && argSyntaxes != null && argSyntax == null)
                        continue;

                    if (arg.Kind == TypedConstantKind.Error)
                        continue;

                    var paramTypeName = param.Type.ToDisplayString();

                    if (string.Equals(paramTypeName, "System.Type", StringComparison.Ordinal))
                        hasDeclaringType = true;
                    else if (string.Equals(paramTypeName, "string", StringComparison.Ordinal))
                    {
                        if (string.Equals(param.Name, "typeName", StringComparison.Ordinal))
                            hasDeclaringType = true;
                        else
                            hasMethodName = true;
                    }
                    else if (string.Equals(paramTypeName, HarmonySymbols.MethodTypeEnum, StringComparison.Ordinal))
                    {
                        if (arg.Value != null)
                            hasMethodType = true;
                    }
                    else if (param.Type is IArrayTypeSymbol arrayType &&
                             string.Equals(arrayType.ElementType.ToDisplayString(), "System.Type",
                                 StringComparison.Ordinal))
                    {
                        var isOmittedParams = param.IsParams &&
                                              arg.Values.Length == 0 &&
                                              (argSyntaxes == null || argSyntax == null);
                        if (!isOmittedParams && !arg.IsNull)
                            hasArgumentTypes = true;
                    }
                }
            }

            foreach (var named in attr.NamedArguments)
            {
                if (named.Value.Kind == TypedConstantKind.Error)
                    continue;

                switch (named.Key)
                {
                    case "declaringType":
                        hasDeclaringType = true;
                        break;

                    case "methodName":
                        hasMethodName = true;
                        break;

                    case "methodType":
                        if (named.Value.Value != null)
                            hasMethodType = true;
                        break;

                    case "argumentTypes":
                        if (!named.Value.IsNull)
                            hasArgumentTypes = true;
                        break;
                }
            }

            if (hasDeclaringType && seenDeclaringType)
                (duplicates ??= ImmutableArray.CreateBuilder<DuplicatePatchMetadataInfo>())
                    .Add(new DuplicatePatchMetadataInfo("declaring type", attrSyntax));

            if (hasMethodName && seenMethodName)
                (duplicates ??= ImmutableArray.CreateBuilder<DuplicatePatchMetadataInfo>())
                    .Add(new DuplicatePatchMetadataInfo("method name", attrSyntax));

            if (hasMethodType && seenMethodType)
                (duplicates ??= ImmutableArray.CreateBuilder<DuplicatePatchMetadataInfo>())
                    .Add(new DuplicatePatchMetadataInfo("method type", attrSyntax));

            if (hasArgumentTypes && seenArgumentTypes)
                (duplicates ??= ImmutableArray.CreateBuilder<DuplicatePatchMetadataInfo>())
                    .Add(new DuplicatePatchMetadataInfo("argument types", attrSyntax));

            seenDeclaringType |= hasDeclaringType;
            seenMethodName |= hasMethodName;
            seenMethodType |= hasMethodType;
            seenArgumentTypes |= hasArgumentTypes;
        }

        return duplicates?.ToImmutable() ?? ImmutableArray<DuplicatePatchMetadataInfo>.Empty;
    }

    private static void ApplyHarmonyPatchAttributes(
        ISymbol symbol,
        Compilation compilation,
        MergedPatchSpec spec,
        CancellationToken cancellationToken)
    {
        foreach (var attr in symbol.GetAttributes().Where(attr =>
                     HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPatchAttribute)))
        {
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
                    var argSyntax = FindConstructorArgumentSyntax(argSyntaxes, i, param.Name);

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
                        if (arg.Value == null)
                            continue;
                        spec.MethodType = (HarmonyMethodType)Convert.ToInt32(arg.Value);
                        spec.MethodTypeSpecified = true;
                        if (argSyntax != null)
                            spec.MethodTypeArgumentSyntax = argSyntax;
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
                            if (isOmittedParams || arg.IsNull)
                                continue;
                            if (TryReadTypeArray(arg, out var types))
                                spec.ArgumentTypes = types;
                            else
                                spec.HasDynamicOrUnresolvableSpec = true;
                        }
                        else if (string.Equals(elemTypeName, HarmonySymbols.ArgumentTypeEnum, StringComparison.Ordinal))
                        {
                            var isOmittedParams = param.IsParams &&
                                                  arg.Values.Length == 0 &&
                                                  (argSyntaxes == null || argSyntaxes.Value.Count <= i);
                            if (isOmittedParams || arg.IsNull)
                                continue;
                            if (TryReadArgumentTypeArray(arg, out var variations))
                                spec.ArgumentVariations = variations;
                            else
                                spec.HasDynamicOrUnresolvableSpec = true;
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
                            spec.MethodTypeArgumentSyntax = FindNamedArgumentSyntax(attrSyntax, "methodType");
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

    private static AttributeArgumentSyntax? FindConstructorArgumentSyntax(
        SeparatedSyntaxList<AttributeArgumentSyntax>? argSyntaxes,
        int parameterIndex,
        string parameterName)
    {
        if (argSyntaxes == null)
            return null;

        foreach (var arg in argSyntaxes.Value)
            if (arg.NameColon != null &&
                string.Equals(arg.NameColon.Name.Identifier.ValueText, parameterName, StringComparison.Ordinal))
                return arg;

        if (parameterIndex < argSyntaxes.Value.Count)
        {
            var positional = argSyntaxes.Value[parameterIndex];
            if (positional.NameColon == null && positional.NameEquals == null)
                return positional;
        }

        return null;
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
        return type is INamedTypeSymbol { IsUnboundGenericType: true };
    }

    private static ITypeSymbol GetSearchType(ITypeSymbol targetType)
    {
        if (targetType is INamedTypeSymbol { IsUnboundGenericType: true } named)
            return named.OriginalDefinition;

        return targetType;
    }

    private static ResolvedPatchTarget ResolveTarget(MergedPatchSpec spec, Compilation compilation)
    {
        var targetType = spec.DeclaringType!;
        var isUnboundGeneric = IsUnboundGeneric(targetType);
        var searchType = GetSearchType(targetType);
        var displayName = GetMemberDisplayName(spec);

        return spec.MethodType switch
        {
            HarmonyMethodType.Constructor => ResolveConstructor(targetType, searchType, isUnboundGeneric, spec,
                displayName, compilation),
            HarmonyMethodType.StaticConstructor => ResolveStaticConstructor(targetType, searchType, isUnboundGeneric,
                displayName, compilation),
            HarmonyMethodType.Getter => ResolvePropertyAccessor(targetType, searchType, isUnboundGeneric, spec, true,
                compilation),
            HarmonyMethodType.Setter => ResolvePropertyAccessor(targetType, searchType, isUnboundGeneric, spec, false,
                compilation),
            _ => ResolveMethod(targetType, searchType, isUnboundGeneric, spec, compilation)
        };
    }

    private static ResolvedPatchTarget ResolveConstructor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec,
        string displayName,
        Compilation compilation)
    {
        if (searchType is not INamedTypeSymbol named)
            return new ResolvedPatchTarget(TargetResolutionStatus.NotFound, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, false);

        List<ResolvedTargetMethod> ctors =
        [
            .. named.InstanceConstructors
                .Where(ctor => ctor.MethodKind == MethodKind.Constructor && !ctor.IsStatic)
                .Select(ctor => ResolvedTargetMethod.FromSymbol(ctor, compilation))
        ];

        if (ctors.Count == 0 && RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation))
            ctors = RawMetadataMemberResolver.FindConstructors(named, compilation);

        var isOverloaded = ctors.Count > 1;
        if (ctors.Count == 0)
        {
            var notFoundStatus = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, false)
                ? TargetResolutionStatus.NotFoundInReferenceAssembly
                : TargetResolutionStatus.NotFound;
            return new ResolvedPatchTarget(notFoundStatus, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, false);
        }

        if (spec.ArgumentTypes == null)
            return ctors.Count == 1
                ? new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, ctors[0], null,
                    HarmonyMethodType.Constructor, displayName, false)
                : new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null, null,
                    HarmonyMethodType.Constructor, displayName, true);

        var matches = FilterBySignature(ctors, spec.ArgumentTypes.Value, spec.ArgumentVariations);
        return matches.Count switch
        {
            1 => new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric, matches[0],
                null, HarmonyMethodType.Constructor, displayName, isOverloaded),
            > 1 => new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, isOverloaded),
            _ => new ResolvedPatchTarget(
                RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, false)
                    ? TargetResolutionStatus.NotFoundInReferenceAssembly
                    : TargetResolutionStatus.NotFound,
                targetType, isUnboundGeneric, null, null,
                HarmonyMethodType.Constructor, displayName, isOverloaded)
        };
    }

    private static ResolvedPatchTarget ResolveStaticConstructor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        string displayName,
        Compilation compilation)
    {
        if (searchType is INamedTypeSymbol named)
        {
            foreach (var cctor in named.StaticConstructors.Where(cctor =>
                         !cctor.IsImplicitlyDeclared || named.StaticConstructors.Length == 1))
                return new ResolvedPatchTarget(
                    TargetResolutionStatus.Resolved,
                    targetType,
                    isUnboundGeneric,
                    ResolvedTargetMethod.FromSymbol(cctor, compilation),
                    null,
                    HarmonyMethodType.StaticConstructor,
                    displayName,
                    false);

            if (RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation))
            {
                var rawCctor = RawMetadataMemberResolver.FindStaticConstructor(named, compilation);
                if (rawCctor != null)
                    return new ResolvedPatchTarget(
                        TargetResolutionStatus.Resolved,
                        targetType,
                        isUnboundGeneric,
                        rawCctor,
                        null,
                        HarmonyMethodType.StaticConstructor,
                        displayName,
                        false);
            }
        }

        var notFoundStatus = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, false)
            ? TargetResolutionStatus.NotFoundInReferenceAssembly
            : TargetResolutionStatus.NotFound;
        return new ResolvedPatchTarget(notFoundStatus, targetType, isUnboundGeneric, null, null,
            HarmonyMethodType.StaticConstructor, displayName, false);
    }

    private static ResolvedPatchTarget ResolvePropertyAccessor(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec,
        bool isGetter,
        Compilation compilation)
    {
        var propName = spec.MethodName ?? string.Empty;
        var methodType = isGetter ? HarmonyMethodType.Getter : HarmonyMethodType.Setter;

        var totalCount = 0;
        List<IPropertySymbol> allMatchingProps = [];

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            List<IPropertySymbol> levelMatches = [];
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

            if (levelMatches.Count <= 0)
                continue;
            totalCount += levelMatches.Count;
            allMatchingProps.AddRange(levelMatches);
        }

        if (allMatchingProps.Count > 0)
        {
            var isOverloaded = totalCount > 1;
            foreach (var current in EnumerateTypeHierarchy(searchType))
            {
                List<IPropertySymbol> levelProps =
                [
                    .. allMatchingProps.Where(prop =>
                        SymbolEqualityComparer.Default.Equals(prop.ContainingType, current))
                ];

                if (levelProps.Count == 0)
                    continue;

                if (spec.ArgumentTypes == null)
                {
                    if (levelProps.Count == 1)
                    {
                        var p = levelProps[0];
                        var accessor = (isGetter ? p.GetMethod : p.SetMethod)!;
                        return new ResolvedPatchTarget(
                            TargetResolutionStatus.Resolved,
                            targetType,
                            isUnboundGeneric,
                            ResolvedTargetMethod.FromSymbol(accessor, compilation, p.IsIndexer, p.Name),
                            p,
                            methodType,
                            propName,
                            isOverloaded);
                    }

                    return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                        null, methodType, propName, true);
                }

                List<IPropertySymbol> sigMatches =
                [
                    .. from p in levelProps
                    let accessor = (isGetter ? p.GetMethod : p.SetMethod)!
                    where ParametersMatch(p.Parameters, spec.ArgumentTypes.Value, spec.ArgumentVariations) ||
                          ParametersMatch(accessor.Parameters, spec.ArgumentTypes.Value, spec.ArgumentVariations)
                    select p
                ];

                switch (sigMatches.Count)
                {
                    case 1:
                    {
                        var p = sigMatches[0];
                        var accessor = (isGetter ? p.GetMethod : p.SetMethod)!;
                        return new ResolvedPatchTarget(
                            TargetResolutionStatus.Resolved,
                            targetType,
                            isUnboundGeneric,
                            ResolvedTargetMethod.FromSymbol(accessor, compilation, p.IsIndexer, p.Name),
                            p,
                            methodType,
                            propName,
                            isOverloaded);
                    }
                    case > 1:
                        return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric,
                            null, null, methodType, propName, isOverloaded);
                }
            }

            var fastNotFound = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
                ? TargetResolutionStatus.NotFoundInReferenceAssembly
                : TargetResolutionStatus.NotFound;
            return new ResolvedPatchTarget(fastNotFound, targetType, isUnboundGeneric, null, null, methodType, propName,
                isOverloaded);
        }

        // Raw metadata fallback for unpublicized external DLLs
        if (RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation))
        {
            var rawLevels =
                new List<List<(ResolvedTargetMethod Accessor, ImmutableArray<ResolvedTargetParameter> PropertyParameters
                    )>>();
            var rawTotalCount = 0;

            foreach (var current in EnumerateTypeHierarchy(searchType))
            {
                if (current is not INamedTypeSymbol namedCurrent)
                    continue;

                List<(ResolvedTargetMethod Accessor, ImmutableArray<ResolvedTargetParameter> PropertyParameters)>
                    levelAccessors;
                if (RawMetadataMemberResolver.IsExternalAssemblyType(namedCurrent, compilation))
                    levelAccessors =
                        RawMetadataMemberResolver.FindPropertyAccessors(namedCurrent, propName, isGetter, compilation);
                else
                {
                    levelAccessors = [];
                    foreach (var member in namedCurrent.GetMembers())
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

                        var resolvedAccessor =
                            ResolvedTargetMethod.FromSymbol(accessor, compilation, prop.IsIndexer, prop.Name);
                        var propParams = prop.Parameters
                            .Select(p => new ResolvedTargetParameter(p.Name, p.Type, p.RefKind, p)).ToImmutableArray();
                        levelAccessors.Add((resolvedAccessor, propParams));
                    }
                }

                if (levelAccessors.Count > 0)
                {
                    rawTotalCount += levelAccessors.Count;
                    rawLevels.Add(levelAccessors);
                }
            }

            if (rawLevels.Count > 0)
            {
                var isOverloaded = rawTotalCount > 1;
                foreach (var levelAccessors in rawLevels)
                {
                    if (spec.ArgumentTypes == null)
                        return levelAccessors.Count == 1
                            ? new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                                levelAccessors[0].Accessor, null, methodType, propName, isOverloaded)
                            : new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric,
                                null, null, methodType, propName, true);

                    var sigMatches = levelAccessors
                        .Where(a => ParametersMatch(a.PropertyParameters, spec.ArgumentTypes.Value,
                                        spec.ArgumentVariations) ||
                                    ParametersMatch(a.Accessor.Parameters, spec.ArgumentTypes.Value,
                                        spec.ArgumentVariations))
                        .ToList();

                    switch (sigMatches.Count)
                    {
                        case 1:
                            return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType,
                                isUnboundGeneric, sigMatches[0].Accessor, null, methodType, propName, isOverloaded);
                        case > 1:
                            return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType,
                                isUnboundGeneric, null, null, methodType, propName, isOverloaded);
                    }
                }

                var rawNotFound = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
                    ? TargetResolutionStatus.NotFoundInReferenceAssembly
                    : TargetResolutionStatus.NotFound;
                return new ResolvedPatchTarget(rawNotFound, targetType, isUnboundGeneric, null, null, methodType,
                    propName, isOverloaded);
            }
        }

        if (propName.Length > 0 && HasNormalMethod(searchType, propName, compilation))
            return new ResolvedPatchTarget(
                TargetResolutionStatus.MethodTypeMismatch,
                targetType,
                isUnboundGeneric,
                null,
                null,
                methodType,
                propName,
                false,
                MethodTypeMismatchKind.MethodWithPropertyMethodType);

        var notFoundStatus = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
            ? TargetResolutionStatus.NotFoundInReferenceAssembly
            : TargetResolutionStatus.NotFound;
        return new ResolvedPatchTarget(notFoundStatus, targetType, isUnboundGeneric, null, null, methodType, propName,
            false);
    }

    private static ResolvedPatchTarget ResolveMethod(
        ITypeSymbol targetType,
        ITypeSymbol searchType,
        bool isUnboundGeneric,
        MergedPatchSpec spec,
        Compilation compilation)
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

        if (totalCandidates > 0)
        {
            var isOverloaded = totalCandidates > 1;
            foreach (var current in EnumerateTypeHierarchy(searchType))
            {
                List<ResolvedTargetMethod> levelMethods = [];
                foreach (var member in current.GetMembers(methodName))
                    if (member is IMethodSymbol m &&
                        m.MethodKind != MethodKind.Constructor &&
                        m.MethodKind != MethodKind.StaticConstructor &&
                        m.MethodKind != MethodKind.Destructor)
                        levelMethods.Add(ResolvedTargetMethod.FromSymbol(m, compilation));

                if (levelMethods.Count == 0)
                    continue;

                if (spec.ArgumentTypes == null)
                    return levelMethods.Count == 1
                        ? new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                            levelMethods[0], null, spec.MethodType, methodName, isOverloaded)
                        : // If a subclass overrides/hides multiple overloads vs defines multiple overloads:
                        new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric, null,
                            null, spec.MethodType, methodName, true);

                var matches = FilterBySignature(levelMethods, spec.ArgumentTypes.Value, spec.ArgumentVariations);
                switch (matches.Count)
                {
                    case 1:
                        return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                            matches[0], null, spec.MethodType, methodName, isOverloaded);
                    case > 1:
                        return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric,
                            null, null, spec.MethodType, methodName, isOverloaded);
                }
            }

            var fastNotFound = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
                ? TargetResolutionStatus.NotFoundInReferenceAssembly
                : TargetResolutionStatus.NotFound;
            return new ResolvedPatchTarget(fastNotFound, targetType, isUnboundGeneric, null, null, spec.MethodType,
                methodName, isOverloaded);
        }

        // Raw metadata fallback for unpublicized external DLLs
        if (RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation))
        {
            var rawLevels = new List<List<ResolvedTargetMethod>>();
            var rawTotalCandidates = 0;

            foreach (var current in EnumerateTypeHierarchy(searchType))
            {
                if (current is not INamedTypeSymbol namedCurrent)
                    continue;

                List<ResolvedTargetMethod> levelMethods;
                if (RawMetadataMemberResolver.IsExternalAssemblyType(namedCurrent, compilation))
                    levelMethods = RawMetadataMemberResolver.FindMethods(namedCurrent, methodName, compilation);
                else
                {
                    levelMethods = [];
                    foreach (var member in namedCurrent.GetMembers(methodName))
                        if (member is IMethodSymbol m &&
                            m.MethodKind != MethodKind.Constructor &&
                            m.MethodKind != MethodKind.StaticConstructor &&
                            m.MethodKind != MethodKind.Destructor)
                            levelMethods.Add(ResolvedTargetMethod.FromSymbol(m, compilation));
                }

                if (levelMethods.Count > 0)
                {
                    rawTotalCandidates += levelMethods.Count;
                    rawLevels.Add(levelMethods);
                }
            }

            if (rawLevels.Count > 0)
            {
                var isOverloaded = rawTotalCandidates > 1;
                foreach (var levelMethods in rawLevels)
                {
                    if (spec.ArgumentTypes == null)
                        return levelMethods.Count == 1
                            ? new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType, isUnboundGeneric,
                                levelMethods[0], null, spec.MethodType, methodName, isOverloaded)
                            : new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType, isUnboundGeneric,
                                null, null, spec.MethodType, methodName, true);

                    var matches = FilterBySignature(levelMethods, spec.ArgumentTypes.Value, spec.ArgumentVariations);
                    switch (matches.Count)
                    {
                        case 1:
                            return new ResolvedPatchTarget(TargetResolutionStatus.Resolved, targetType,
                                isUnboundGeneric, matches[0], null, spec.MethodType, methodName, isOverloaded);
                        case > 1:
                            return new ResolvedPatchTarget(TargetResolutionStatus.Ambiguous, targetType,
                                isUnboundGeneric, null, null, spec.MethodType, methodName, isOverloaded);
                    }
                }

                var rawNotFound = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
                    ? TargetResolutionStatus.NotFoundInReferenceAssembly
                    : TargetResolutionStatus.NotFound;
                return new ResolvedPatchTarget(rawNotFound, targetType, isUnboundGeneric, null, null, spec.MethodType,
                    methodName, isOverloaded);
            }
        }

        if (spec.MethodType == HarmonyMethodType.Normal &&
            methodName.Length > 0 &&
            TryFindPropertyInfo(searchType, methodName, compilation, out var hasGetter, out var hasSetter))
            return new ResolvedPatchTarget(
                TargetResolutionStatus.MethodTypeMismatch,
                targetType,
                isUnboundGeneric,
                null,
                null,
                spec.MethodType,
                methodName,
                false,
                MethodTypeMismatchKind.PropertyWithoutMethodType,
                hasGetter,
                hasSetter);

        var notFoundStatus = RawMetadataMemberResolver.IsInStrippedReferenceAssembly(searchType, compilation, true)
            ? TargetResolutionStatus.NotFoundInReferenceAssembly
            : TargetResolutionStatus.NotFound;
        return new ResolvedPatchTarget(notFoundStatus, targetType, isUnboundGeneric, null, null, spec.MethodType,
            methodName, false);
    }

    private static bool TryFindPropertyInfo(
        ITypeSymbol searchType,
        string propertyName,
        Compilation compilation,
        out bool hasGetter,
        out bool hasSetter)
    {
        hasGetter = false;
        hasSetter = false;

        var useFallback = RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation);

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            var levelHasGetter = false;
            var levelHasSetter = false;

            if (useFallback &&
                current is INamedTypeSymbol namedCurrent &&
                RawMetadataMemberResolver.IsExternalAssemblyType(namedCurrent, compilation) &&
                RawMetadataMemberResolver.TryFindPropertyAccessors(namedCurrent, propertyName, compilation,
                    out var rawGet, out var rawSet))
            {
                levelHasGetter = rawGet;
                levelHasSetter = rawSet;
            }
            else
                foreach (var member in current.GetMembers(propertyName))
                    if (member is IPropertySymbol { IsIndexer: false } prop)
                    {
                        levelHasGetter |= prop.GetMethod != null;
                        levelHasSetter |= prop.SetMethod != null;
                    }

            if (levelHasGetter || levelHasSetter)
            {
                hasGetter = levelHasGetter;
                hasSetter = levelHasSetter;
                return true;
            }
        }

        return false;
    }

    private static bool HasNormalMethod(
        ITypeSymbol searchType,
        string methodName,
        Compilation compilation)
    {
        if (RawMetadataMemberResolver.IsExcludedMethodName(methodName))
            return false;

        var useFallback = RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation);

        foreach (var current in EnumerateTypeHierarchy(searchType))
        {
            if (useFallback &&
                current is INamedTypeSymbol namedCurrent &&
                RawMetadataMemberResolver.IsExternalAssemblyType(namedCurrent, compilation))
            {
                if (RawMetadataMemberResolver.HasNormalMethod(namedCurrent, methodName, compilation))
                    return true;

                continue;
            }

            foreach (var member in current.GetMembers(methodName))
                if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary, IsImplicitlyDeclared: false })
                    return true;
        }

        return false;
    }

    public static IEnumerable<ITypeSymbol> EnumerateTypeHierarchy(ITypeSymbol type)
    {
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var current = type;
        while (current != null)
        {
            if (visited.Add(current))
                yield return current;

            current = current.BaseType;
        }

        if (type.TypeKind != TypeKind.Interface)
            yield break;
        foreach (var iface in type.AllInterfaces.Where(visited.Add))
            yield return iface;
    }

    private static List<ResolvedTargetMethod> FilterBySignature(
        List<ResolvedTargetMethod> methods,
        ImmutableArray<ITypeSymbol> argTypes,
        ImmutableArray<HarmonyArgumentType>? argVariations)
    {
        List<ResolvedTargetMethod> matches =
        [
            .. methods.Where(m => ParametersMatch(m.Parameters, argTypes, argVariations))
        ];

        return matches;
    }

    private static bool ParametersMatch(
        ImmutableArray<IParameterSymbol> parameters,
        ImmutableArray<ITypeSymbol> argTypes,
        ImmutableArray<HarmonyArgumentType>? argVariations)
    {
        if (parameters.Length != argTypes.Length)
            return false;

        var builder = ImmutableArray.CreateBuilder<ResolvedTargetParameter>(parameters.Length);
        foreach (var p in parameters)
            builder.Add(new ResolvedTargetParameter(p.Name, p.Type, p.RefKind, p));

        return ParametersMatch(builder.MoveToImmutable(), argTypes, argVariations);
    }

    private static bool ParametersMatch(
        ImmutableArray<ResolvedTargetParameter> parameters,
        ImmutableArray<ITypeSymbol> argTypes,
        ImmutableArray<HarmonyArgumentType>? argVariations)
    {
        if (parameters.Length != argTypes.Length)
            return false;

        for (var i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];
            if (param.Type == null)
                return false;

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

    public static ResolvedTargetField? FindField(ITypeSymbol type, string fieldName, Compilation compilation)
    {
        var searchType = GetSearchType(type);
        foreach (var current in EnumerateTypeHierarchy(searchType))
        foreach (var member in current.GetMembers(fieldName))
            if (member is IFieldSymbol field)
                return ResolvedTargetField.FromSymbol(field);

        if (RawMetadataMemberResolver.ShouldUseFallback(searchType, compilation))
            foreach (var current in EnumerateTypeHierarchy(searchType))
                if (current is INamedTypeSymbol namedCurrent &&
                    RawMetadataMemberResolver.IsExternalAssemblyType(namedCurrent, compilation))
                {
                    var rawField = RawMetadataMemberResolver.FindField(namedCurrent, fieldName, compilation);
                    if (rawField != null)
                        return rawField;
                }

        return null;
    }

    public static ResolvedTargetParameter? ResolveOriginalParameter(
        IMethodSymbol patchMethod,
        IParameterSymbol patchParam,
        ResolvedTargetMethod targetMethod)
    {
        // 1. Parameter-level [HarmonyArgument("name")] or [HarmonyArgument(index)]
        foreach (var first in from attr in patchParam.GetAttributes()
                 where HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyArgumentAttribute)
                 where attr.ConstructorArguments.Length >= 1
                 select attr.ConstructorArguments[0])
            switch (first.Value)
            {
                case string origName:
                    return FindParameterByName(targetMethod, origName);
                case int origIndex:
                    return origIndex >= 0 && origIndex < targetMethod.Parameters.Length
                        ? targetMethod.Parameters[origIndex]
                        : null;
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
        if (patchParam.Name is ['_', '_', _, ..] &&
            int.TryParse(patchParam.Name.Substring(2), out var posIndex) &&
            posIndex >= 0)
            return posIndex < targetMethod.Parameters.Length
                ? targetMethod.Parameters[posIndex]
                : null;

        // 4. Direct name match
        return FindParameterByName(targetMethod, patchParam.Name);
    }

    private static ResolvedTargetParameter? FindParameterFromAliasAttributes(
        ISymbol symbol,
        string aliasName,
        ResolvedTargetMethod targetMethod)
    {
        foreach (var attr in symbol.GetAttributes().Where(attr =>
                     HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyArgumentAttribute)))
            if (attr.ConstructorArguments is [_, { Value: string newName } _] &&
                string.Equals(newName, aliasName, StringComparison.Ordinal))
            {
                var first = attr.ConstructorArguments[0];
                switch (first.Value)
                {
                    case string origName:
                        return FindParameterByName(targetMethod, origName);
                    case int origIndex:
                        return origIndex >= 0 && origIndex < targetMethod.Parameters.Length
                            ? targetMethod.Parameters[origIndex]
                            : null;
                }
            }

        return null;
    }

    private static ResolvedTargetParameter? FindParameterByName(ResolvedTargetMethod targetMethod, string name)
    {
        return Enumerable.FirstOrDefault(targetMethod.Parameters,
            p => string.Equals(p.Name, name, StringComparison.Ordinal));
    }

    public static ImmutableArray<AvailableParameterCandidate> GetAvailableInjectedParameters(
        IMethodSymbol patchMethod,
        PatchKind kind,
        ResolvedTargetMethod targetMethod,
        ITypeSymbol targetType,
        Compilation compilation)
    {
        if (kind != PatchKind.Prefix && kind != PatchKind.Postfix && kind != PatchKind.Finalizer)
            return ImmutableArray<AvailableParameterCandidate>.Empty;

        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        var satisfiedOriginals = new HashSet<ResolvedTargetParameter>();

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
            var instanceType = IsUnboundGeneric(targetType) ? targetMethod.DeclaringType : targetType;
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
                returnType == null ? "object" : null,
                null,
                "result (ref)"));
            candidates.Add(new AvailableParameterCandidate(
                HarmonySymbols.ResultParam,
                returnType,
                RefKind.None,
                returnType == null ? "object" : null,
                null,
                "result"));
        }

        // 3. Original parameters
        foreach (var origParam in targetMethod.Parameters.Where(origParam =>
                     !string.IsNullOrEmpty(origParam.Name) &&
                     !satisfiedOriginals.Contains(origParam) &&
                     !existingNames.Contains(origParam.Name)))
            candidates.Add(new AvailableParameterCandidate(
                origParam.Name,
                origParam.Type,
                origParam.RefKind,
                origParam.Type == null ? "object" : null,
                null,
                "original parameter"));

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

        if (kind is PatchKind.Postfix or PatchKind.Finalizer &&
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