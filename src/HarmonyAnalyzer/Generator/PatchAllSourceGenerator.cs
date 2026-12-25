using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using HarmonyAnalyzer.Resolution;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HarmonyAnalyzer.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class PatchAllSourceGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var compilationContext = context.CompilationProvider.Select(static (compilation, _) =>
            new CompilationContextModel(
                compilation.GetTypeByMetadataName(HarmonySymbols.HarmonyType) != null,
                compilation.GetTypeByMetadataName(HarmonySymbols.HarmonyPatchCategoryAttribute) != null));

        var patchClasses = context.SyntaxProvider.ForAttributeWithMetadataName(
            HarmonySymbols.HarmonyPatchAttribute,
            static (node, _) => node is ClassDeclarationSyntax,
            ExtractPatchClassModel);

        var combined =
            compilationContext.Combine(patchClasses.Collect());

        context.RegisterSourceOutput(combined, static (spc, pair) => EmitSource(spc, pair.Left, pair.Right));
    }

    private static PatchClassModel? ExtractPatchClassModel(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        if (typeSymbol.TypeKind != TypeKind.Class || typeSymbol.IsGenericType || typeSymbol.IsAbstract)
            // Abstract or open-generic patch classes aren't patched directly by Harmony; skip safely.
            if (typeSymbol.IsGenericType)
                return null;

        var compilation = context.SemanticModel.Compilation;
        if (compilation.GetTypeByMetadataName(HarmonySymbols.HarmonyType) == null)
            return null;

        var classInfo = HarmonyPatchResolver.AnalyzePatchClass(typeSymbol, compilation, cancellationToken);
        if (!classInfo.HasHarmonyPatchAttribute)
            return null;

        var fullMetadataName = HarmonySymbols.GetFullMetadataName(typeSymbol);
        var fullyQualifiedName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        EquatableArray<string> categories = new(classInfo.Categories);

        var isAccessible = compilation.IsSymbolAccessibleWithin(typeSymbol, compilation.Assembly);
        if (!isAccessible)
        {
            // Try walking up to the nearest accessible enclosing type for nested private/protected classes.
            List<string> nestedSteps = new();
            var cursor = typeSymbol;
            while (cursor != null && !compilation.IsSymbolAccessibleWithin(cursor, compilation.Assembly))
            {
                nestedSteps.Add(cursor.MetadataName);
                cursor = cursor.ContainingType;
            }

            if (cursor == null || nestedSteps.Count == 0 || cursor.IsGenericType)
                return new PatchClassModel(
                    fullMetadataName,
                    fullyQualifiedName,
                    PatchClassEmissionKind.Skip,
                    null,
                    EquatableArray<string>.Empty,
                    categories,
                    EquatableArray<StaticPatchGroupModel>.Empty);

            nestedSteps.Reverse();
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                PatchClassEmissionKind.DynamicNestedReflection,
                cursor.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                new EquatableArray<string>(nestedSteps.ToImmutableArray()),
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);
        }

        // Empty [HarmonyPatch] class with no patch methods and no dynamic hooks: skip cleanly
        if (classInfo.PatchMethods.Length == 0 && !classInfo.HasDynamicHooks)
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                PatchClassEmissionKind.Skip,
                null,
                EquatableArray<string>.Empty,
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);

        // If the class uses dynamic hooks or optional/unknown attributes, fall back to CreateClassProcessor.
        if (classInfo.HasDynamicHooks || classInfo.HasOptionalOrUnknownAttribute || classInfo.PatchMethods.Length == 0)
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                PatchClassEmissionKind.DynamicDirect,
                null,
                EquatableArray<string>.Empty,
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);

        // Try building static patch groups for all patch methods in this class.
        if (TryBuildStaticGroups(classInfo, compilation, out var groups))
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                PatchClassEmissionKind.Static,
                null,
                EquatableArray<string>.Empty,
                categories,
                new EquatableArray<StaticPatchGroupModel>(groups));

        return new PatchClassModel(
            fullMetadataName,
            fullyQualifiedName,
            PatchClassEmissionKind.DynamicDirect,
            null,
            EquatableArray<string>.Empty,
            categories,
            EquatableArray<StaticPatchGroupModel>.Empty);
    }

    private static bool TryBuildStaticGroups(
        HarmonyClassPatchInfo classInfo,
        Compilation compilation,
        out ImmutableArray<StaticPatchGroupModel> groups)
    {
        List<StaticGroupBuilder> builders = new();

        foreach (var pm in classInfo.PatchMethods)
        {
            if (pm.IsDynamicOrUnsupported ||
                pm.ShouldSkipAllValidation ||
                pm.Kind == PatchKind.ReversePatch ||
                pm.Kind == PatchKind.None ||
                !pm.Method.IsStatic)
            {
                groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                return false;
            }

            var target = pm.Target;
            if (target.Status != TargetResolutionStatus.Resolved ||
                target.TargetType == null ||
                target.Method == null ||
                target.IsUnboundGenericTarget)
            {
                groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                return false;
            }

            if (target.Method.IsGenericMethod)
            {
                groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                return false;
            }

            if (!IsTypeFullyAccessible(target.TargetType, compilation))
            {
                groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                return false;
            }

            var isIndexer = (target.MethodType == HarmonyMethodType.Getter ||
                             target.MethodType == HarmonyMethodType.Setter) &&
                            target.Property != null &&
                            target.Property.IsIndexer;

            var includeTargetParamTypes = target.MethodType switch
            {
                HarmonyMethodType.Constructor => target.Method.Parameters.Length > 0 || target.IsOverloaded,
                HarmonyMethodType.StaticConstructor => false,
                HarmonyMethodType.Getter => isIndexer && (target.IsOverloaded || target.Method.Parameters.Length > 0),
                HarmonyMethodType.Setter => isIndexer && (target.IsOverloaded || target.Method.Parameters.Length > 0),
                _ => target.IsOverloaded
            };

            var targetParamTypes = ImmutableArray.CreateBuilder<ReflectionTypeRef>();
            if (includeTargetParamTypes)
                foreach (var param in target.Method.Parameters)
                {
                    if (!TryCreateReflectionTypeRef(param, compilation, out var typeRef))
                    {
                        groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                        return false;
                    }

                    targetParamTypes.Add(typeRef!);
                }

            var patchParamTypes = ImmutableArray.CreateBuilder<ReflectionTypeRef>();
            foreach (var param in pm.Method.Parameters)
            {
                if (!TryCreateReflectionTypeRef(param, compilation, out var typeRef))
                {
                    groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                    return false;
                }

                patchParamTypes.Add(typeRef!);
            }

            var targetTypeDisplay = target.TargetType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var memberName = target.MethodType switch
            {
                HarmonyMethodType.Getter => isIndexer
                    ? target.Method.Name
                    : target.Property?.Name ?? target.MemberDisplayName,
                HarmonyMethodType.Setter => isIndexer
                    ? target.Method.Name
                    : target.Property?.Name ?? target.MemberDisplayName,
                HarmonyMethodType.Constructor => ".ctor",
                HarmonyMethodType.StaticConstructor => ".cctor",
                _ => target.Method.Name
            };

            var useNameofForMember = false;
            if (target.MethodType == HarmonyMethodType.Getter || target.MethodType == HarmonyMethodType.Setter)
            {
                if (target.Property != null &&
                    !target.Property.IsIndexer &&
                    target.Property.CanBeReferencedByName &&
                    compilation.IsSymbolAccessibleWithin(target.Property, compilation.Assembly))
                    useNameofForMember = true;
            }
            else if (target.MethodType == HarmonyMethodType.Normal)
                if (target.Method.MethodKind == MethodKind.Ordinary &&
                    target.Method.CanBeReferencedByName &&
                    compilation.IsSymbolAccessibleWithin(target.Method, compilation.Assembly))
                    useNameofForMember = true;

            var useNameofForPatchMethod = pm.Method.CanBeReferencedByName &&
                                          compilation.IsSymbolAccessibleWithin(pm.Method, compilation.Assembly);

            var metadata = ExtractHarmonyMethodMeta(pm.Method);
            PatchMethodRefModel patchRef = new(
                pm.Kind,
                pm.Method.Name,
                useNameofForPatchMethod,
                new EquatableArray<ReflectionTypeRef>(patchParamTypes.ToImmutable()),
                metadata);

            EquatableArray<ReflectionTypeRef> targetParamArray = new(targetParamTypes.ToImmutable());

            // Try merging with an existing group for the same target member that doesn't already have this PatchKind
            StaticGroupBuilder? matchingGroup = null;
            foreach (var existing in builders)
                if (string.Equals(existing.TargetTypeDisplay, targetTypeDisplay, StringComparison.Ordinal) &&
                    string.Equals(existing.MemberName, memberName, StringComparison.Ordinal) &&
                    existing.MethodType == target.MethodType &&
                    existing.IsIndexer == isIndexer &&
                    existing.IncludeParameterTypes == includeTargetParamTypes &&
                    existing.TargetParameterTypes.Equals(targetParamArray) &&
                    existing.GetPatch(pm.Kind) == null)
                {
                    matchingGroup = existing;
                    break;
                }

            if (matchingGroup == null)
            {
                matchingGroup = new StaticGroupBuilder(
                    targetTypeDisplay,
                    memberName,
                    target.MethodType,
                    isIndexer,
                    useNameofForMember,
                    includeTargetParamTypes,
                    targetParamArray);
                builders.Add(matchingGroup);
            }

            matchingGroup.SetPatch(pm.Kind, patchRef);
        }

        var result = ImmutableArray.CreateBuilder<StaticPatchGroupModel>(builders.Count);
        foreach (var b in builders)
            result.Add(b.Build());

        groups = result.ToImmutable();
        return true;
    }

    private static bool TryCreateReflectionTypeRef(
        IParameterSymbol parameter,
        Compilation compilation,
        out ReflectionTypeRef? typeRef)
    {
        var isByRef = parameter.RefKind == RefKind.Ref ||
                      parameter.RefKind == RefKind.Out ||
                      parameter.RefKind == RefKind.In ||
                      parameter.RefKind == RefKind.RefReadOnlyParameter;

        var isPointer = false;
        var baseType = parameter.Type;
        if (baseType is IPointerTypeSymbol pointerType)
        {
            isPointer = true;
            baseType = pointerType.PointedAtType;
        }

        if (!IsTypeFullyAccessible(baseType, compilation))
        {
            typeRef = null;
            return false;
        }

        typeRef = new ReflectionTypeRef(
            baseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            isByRef,
            isPointer);
        return true;
    }

    private static bool IsTypeFullyAccessible(ITypeSymbol type, Compilation compilation)
    {
        switch (type)
        {
            case IErrorTypeSymbol:
            case ITypeParameterSymbol:
                return false;
            case IDynamicTypeSymbol:
                return false;
            case IArrayTypeSymbol array:
                return IsTypeFullyAccessible(array.ElementType, compilation);
            case IPointerTypeSymbol pointer:
                return IsTypeFullyAccessible(pointer.PointedAtType, compilation);
            case INamedTypeSymbol named:
                if (named.IsUnboundGenericType)
                    return false;

                if (!compilation.IsSymbolAccessibleWithin(named, compilation.Assembly))
                    return false;

                foreach (var typeArg in named.TypeArguments)
                    if (!IsTypeFullyAccessible(typeArg, compilation))
                        return false;

                return true;
            default:
                return compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);
        }
    }

    private static HarmonyMethodMetaModel ExtractHarmonyMethodMeta(IMethodSymbol method)
    {
        var hasPriority = false;
        var priority = -1;
        List<string> before = new();
        List<string> after = new();

        foreach (var attr in method.GetAttributes())
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPriorityAttribute) &&
                attr.ConstructorArguments.Length == 1 &&
                attr.ConstructorArguments[0].Value is int prio)
            {
                hasPriority = true;
                priority = prio;
            }
            else if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyBeforeAttribute) &&
                     attr.ConstructorArguments.Length == 1 &&
                     attr.ConstructorArguments[0].Kind == TypedConstantKind.Array)
            {
                foreach (var item in attr.ConstructorArguments[0].Values)
                    if (item.Value is string id)
                        before.Add(id);
            }
            else if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyAfterAttribute) &&
                     attr.ConstructorArguments.Length == 1 &&
                     attr.ConstructorArguments[0].Kind == TypedConstantKind.Array)
                foreach (var item in attr.ConstructorArguments[0].Values)
                    if (item.Value is string id)
                        after.Add(id);

        return new HarmonyMethodMetaModel(
            hasPriority,
            priority,
            new EquatableArray<string>(before.ToImmutableArray()),
            new EquatableArray<string>(after.ToImmutableArray()));
    }

    private static void EmitSource(
        SourceProductionContext context,
        CompilationContextModel compCtx,
        ImmutableArray<PatchClassModel?> collected)
    {
        if (!compCtx.HasHarmony || collected.IsDefaultOrEmpty)
            return;

        // Deduplicate partial classes by FullMetadataName and sort deterministically.
        Dictionary<string, PatchClassModel> uniqueByName = new(StringComparer.Ordinal);
        foreach (var model in collected)
        {
            if (model == null || model.EmissionKind == PatchClassEmissionKind.Skip)
                continue;

            if (!uniqueByName.ContainsKey(model.FullMetadataName))
                uniqueByName.Add(model.FullMetadataName, model);
        }

        if (uniqueByName.Count == 0)
            return;

        var classes = uniqueByName.Values
            .OrderBy(static c => c.FullMetadataName, StringComparer.Ordinal)
            .ToList();

        StringBuilder sb = new();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace HarmonyLib");
        sb.AppendLine("{");
        sb.AppendLine("    internal static class HarmonyGeneratedPatches");
        sb.AppendLine("    {");

        // PatchAllGenerated
        sb.AppendLine("        public static void PatchAllGenerated(this global::HarmonyLib.Harmony harmony)");
        sb.AppendLine("        {");
        for (var i = 0; i < classes.Count; i++)
            sb.AppendLine($"            ApplyPatch_{i}(harmony);");
        sb.AppendLine("        }");

        if (compCtx.HasPatchCategory)
        {
            sb.AppendLine();
            sb.AppendLine(
                "        public static void PatchAllUncategorizedGenerated(this global::HarmonyLib.Harmony harmony)");
            sb.AppendLine("        {");
            for (var i = 0; i < classes.Count; i++)
                if (classes[i].Categories.IsEmpty)
                    sb.AppendLine($"            ApplyPatch_{i}(harmony);");

            sb.AppendLine("        }");

            sb.AppendLine();
            sb.AppendLine(
                "        public static void PatchCategoryGenerated(this global::HarmonyLib.Harmony harmony, string category)");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (category)");
            sb.AppendLine("            {");

            SortedDictionary<string, List<int>> byCategory = new(StringComparer.Ordinal);
            for (var i = 0; i < classes.Count; i++)
                foreach (var cat in classes[i].Categories)
                {
                    if (!byCategory.TryGetValue(cat, out var list))
                    {
                        list = new List<int>();
                        byCategory.Add(cat, list);
                    }

                    list.Add(i);
                }

            foreach (var kvp in byCategory)
            {
                sb.AppendLine($"                case {FormatStringLiteral(kvp.Key)}:");
                foreach (var idx in kvp.Value)
                    sb.AppendLine($"                    ApplyPatch_{idx}(harmony);");
                sb.AppendLine("                    break;");
            }

            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }

        // Per-class helper methods
        for (var i = 0; i < classes.Count; i++)
        {
            sb.AppendLine();
            sb.AppendLine($"        private static void ApplyPatch_{i}(global::HarmonyLib.Harmony harmony)");
            sb.AppendLine("        {");
            EmitPatchClassBody(sb, classes[i]);
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource("HarmonyGeneratedPatches.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitPatchClassBody(StringBuilder sb, PatchClassModel model)
    {
        if (model.EmissionKind == PatchClassEmissionKind.DynamicDirect)
        {
            sb.AppendLine($"            harmony.CreateClassProcessor(typeof({model.FullyQualifiedName})).Patch();");
            return;
        }

        if (model.EmissionKind == PatchClassEmissionKind.DynamicNestedReflection)
        {
            sb.AppendLine(
                $"            global::System.Type? patchType = typeof({model.AccessibleAncestorQualifiedName});");
            foreach (var nestedName in model.NestedTypeMetadataNames)
                sb.AppendLine(
                    $"            patchType = patchType?.GetNestedType({FormatStringLiteral(nestedName)}, global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic);");
            sb.AppendLine("            if (patchType != null)");
            sb.AppendLine("            {");
            sb.AppendLine("                harmony.CreateClassProcessor(patchType).Patch();");
            sb.AppendLine("            }");
            return;
        }

        // Static emission
        for (var g = 0; g < model.StaticGroups.Length; g++)
        {
            var group = model.StaticGroups[g];
            var origVar = $"original_{g}";
            var origExpr = FormatTargetLookupExpression(group);
            sb.AppendLine($"            global::System.Reflection.MethodBase? {origVar} = {origExpr};");
            sb.AppendLine($"            if ({origVar} != null)");
            sb.AppendLine("            {");

            var prefixArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Prefix, $"prefix_{g}");
            var postfixArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Postfix, $"postfix_{g}");
            var transpilerArg =
                EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Transpiler, $"transpiler_{g}");
            var finalizerArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Finalizer, $"finalizer_{g}");

            List<string> patchArgs = new() { origVar };
            if (prefixArg != "null")
                patchArgs.Add($"prefix: {prefixArg}");
            if (postfixArg != "null")
                patchArgs.Add($"postfix: {postfixArg}");
            if (transpilerArg != "null")
                patchArgs.Add($"transpiler: {transpilerArg}");
            if (finalizerArg != "null")
                patchArgs.Add($"finalizer: {finalizerArg}");

            sb.AppendLine($"                harmony.Patch({string.Join(", ", patchArgs)});");
            sb.AppendLine("            }");
        }
    }

    private static string EmitPatchMethodVariable(
        StringBuilder sb,
        string patchClassQualifiedName,
        PatchMethodRefModel? patchMethod,
        string varName)
    {
        if (patchMethod == null)
            return "null";

        var nameExpr = patchMethod.UseNameof
            ? $"nameof({patchClassQualifiedName}.{patchMethod.MethodName})"
            : FormatStringLiteral(patchMethod.MethodName);

        var paramTypesExpr = FormatTypeArrayExpression(patchMethod.ParameterTypes);
        var methodInfoVar = $"{varName}_mi";

        sb.AppendLine(
            $"                global::System.Reflection.MethodInfo? {methodInfoVar} = typeof({patchClassQualifiedName}).GetMethod({nameExpr}, global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic, null, {paramTypesExpr}, null);");

        StringBuilder hmArgs = new();
        hmArgs.Append(methodInfoVar);
        if (patchMethod.Metadata.HasPriority)
            hmArgs.Append($", priority: {patchMethod.Metadata.Priority}");
        if (!patchMethod.Metadata.Before.IsEmpty)
            hmArgs.Append($", before: {FormatStringArrayLiteral(patchMethod.Metadata.Before)}");
        if (!patchMethod.Metadata.After.IsEmpty)
            hmArgs.Append($", after: {FormatStringArrayLiteral(patchMethod.Metadata.After)}");

        sb.AppendLine(
            $"                global::HarmonyLib.HarmonyMethod? {varName} = {methodInfoVar} != null ? new global::HarmonyLib.HarmonyMethod({hmArgs}) : null;");

        return varName;
    }

    private static string FormatTargetLookupExpression(StaticPatchGroupModel group)
    {
        var typeofTarget = $"typeof({group.TargetTypeDisplay})";
        var memberExpr = group.UseNameofForMember
            ? $"nameof({group.TargetTypeDisplay}.{group.MemberName})"
            : FormatStringLiteral(group.MemberName);

        var paramTypesSuffix = group.IncludeParameterTypes
            ? $", {FormatTypeArrayExpression(group.TargetParameterTypes)}"
            : string.Empty;

        return group.MethodType switch
        {
            HarmonyMethodType.StaticConstructor => $"{typeofTarget}.TypeInitializer",
            HarmonyMethodType.Constructor =>
                $"global::HarmonyLib.AccessTools.Constructor({typeofTarget}{paramTypesSuffix})",
            HarmonyMethodType.Getter => group.IsIndexer
                ? $"global::HarmonyLib.AccessTools.Method({typeofTarget}, {FormatStringLiteral(group.MemberName)}{paramTypesSuffix})"
                : $"global::HarmonyLib.AccessTools.PropertyGetter({typeofTarget}, {memberExpr})",
            HarmonyMethodType.Setter => group.IsIndexer
                ? $"global::HarmonyLib.AccessTools.Method({typeofTarget}, {FormatStringLiteral(group.MemberName)}{paramTypesSuffix})"
                : $"global::HarmonyLib.AccessTools.PropertySetter({typeofTarget}, {memberExpr})",
            _ => $"global::HarmonyLib.AccessTools.Method({typeofTarget}, {memberExpr}{paramTypesSuffix})"
        };
    }

    private static string FormatTypeArrayExpression(EquatableArray<ReflectionTypeRef> types)
    {
        if (types.IsEmpty)
            return "global::System.Type.EmptyTypes";

        StringBuilder sb = new("new global::System.Type[] { ");
        for (var i = 0; i < types.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");

            var t = types[i];
            sb.Append($"typeof({t.BaseTypeDisplay})");
            if (t.IsPointer)
                sb.Append(".MakePointerType()");
            if (t.IsByRef)
                sb.Append(".MakeByRefType()");
        }

        sb.Append(" }");
        return sb.ToString();
    }

    private static string FormatStringArrayLiteral(EquatableArray<string> values)
    {
        StringBuilder sb = new("new string[] { ");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");

            sb.Append(FormatStringLiteral(values[i]));
        }

        sb.Append(" }");
        return sb.ToString();
    }

    private static string FormatStringLiteral(string value)
    {
        return SymbolDisplay.FormatLiteral(value, true);
    }

    private sealed class StaticGroupBuilder
    {
        private PatchMethodRefModel? _finalizer;
        private PatchMethodRefModel? _postfix;

        private PatchMethodRefModel? _prefix;
        private PatchMethodRefModel? _transpiler;

        public StaticGroupBuilder(
            string targetTypeDisplay,
            string memberName,
            HarmonyMethodType methodType,
            bool isIndexer,
            bool useNameofForMember,
            bool includeParameterTypes,
            EquatableArray<ReflectionTypeRef> targetParameterTypes)
        {
            TargetTypeDisplay = targetTypeDisplay;
            MemberName = memberName;
            MethodType = methodType;
            IsIndexer = isIndexer;
            UseNameofForMember = useNameofForMember;
            IncludeParameterTypes = includeParameterTypes;
            TargetParameterTypes = targetParameterTypes;
        }

        public string TargetTypeDisplay { get; }
        public string MemberName { get; }
        public HarmonyMethodType MethodType { get; }
        public bool IsIndexer { get; }
        public bool UseNameofForMember { get; }
        public bool IncludeParameterTypes { get; }
        public EquatableArray<ReflectionTypeRef> TargetParameterTypes { get; }

        public PatchMethodRefModel? GetPatch(PatchKind kind)
        {
            return kind switch
            {
                PatchKind.Prefix => _prefix,
                PatchKind.Postfix => _postfix,
                PatchKind.Transpiler => _transpiler,
                PatchKind.Finalizer => _finalizer,
                _ => null
            };
        }

        public void SetPatch(PatchKind kind, PatchMethodRefModel patch)
        {
            switch (kind)
            {
                case PatchKind.Prefix:
                    _prefix = patch;
                    break;
                case PatchKind.Postfix:
                    _postfix = patch;
                    break;
                case PatchKind.Transpiler:
                    _transpiler = patch;
                    break;
                case PatchKind.Finalizer:
                    _finalizer = patch;
                    break;
            }
        }

        public StaticPatchGroupModel Build()
        {
            return new StaticPatchGroupModel(
                TargetTypeDisplay,
                MemberName,
                MethodType,
                IsIndexer,
                UseNameofForMember,
                IncludeParameterTypes,
                TargetParameterTypes,
                _prefix,
                _postfix,
                _transpiler,
                _finalizer);
        }
    }
}