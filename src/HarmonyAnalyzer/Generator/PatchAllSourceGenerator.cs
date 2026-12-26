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
    private static readonly SymbolDisplayFormat NamespaceDisplayFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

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
        var containingNamespace = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : typeSymbol.ContainingNamespace.ToDisplayString(NamespaceDisplayFormat);
        var categories = new EquatableArray<string>(classInfo.Categories);

        var isAccessible = compilation.IsSymbolAccessibleWithin(typeSymbol, compilation.Assembly);
        if (!isAccessible)
        {
            // Try walking up to the nearest accessible enclosing type for nested private/protected classes.
            List<string> nestedSteps = [];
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
                    containingNamespace,
                    PatchClassEmissionKind.Skip,
                    null,
                    EquatableArray<string>.Empty,
                    EquatableArray<PartialTypeHeaderModel>.Empty,
                    categories,
                    EquatableArray<StaticPatchGroupModel>.Empty);

            nestedSteps.Reverse();
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                containingNamespace,
                PatchClassEmissionKind.DynamicNestedReflection,
                cursor.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                new EquatableArray<string>(nestedSteps.ToImmutableArray()),
                EquatableArray<PartialTypeHeaderModel>.Empty,
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);
        }

        // Empty [HarmonyPatch] class with no patch methods and no dynamic hooks: skip cleanly
        if (classInfo.PatchMethods.Length == 0 && !classInfo.HasDynamicHooks)
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                containingNamespace,
                PatchClassEmissionKind.Skip,
                null,
                EquatableArray<string>.Empty,
                EquatableArray<PartialTypeHeaderModel>.Empty,
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);

        // If the class uses dynamic hooks or optional/unknown attributes, fall back to CreateClassProcessor.
        if (classInfo.HasDynamicHooks || classInfo.HasOptionalOrUnknownAttribute || classInfo.PatchMethods.Length == 0)
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                containingNamespace,
                PatchClassEmissionKind.DynamicDirect,
                null,
                EquatableArray<string>.Empty,
                EquatableArray<PartialTypeHeaderModel>.Empty,
                categories,
                EquatableArray<StaticPatchGroupModel>.Empty);

        // Try building static patch groups for all patch methods in this class.
        if (TryBuildStaticGroups(classInfo, compilation, out var groups))
        {
            var canUsePartialHelper =
                TryBuildPartialTypeHierarchy(typeSymbol, cancellationToken, out var partialHierarchy);
            return new PatchClassModel(
                fullMetadataName,
                fullyQualifiedName,
                containingNamespace,
                canUsePartialHelper ? PatchClassEmissionKind.StaticPartialHelper : PatchClassEmissionKind.Static,
                null,
                EquatableArray<string>.Empty,
                canUsePartialHelper ? partialHierarchy : EquatableArray<PartialTypeHeaderModel>.Empty,
                categories,
                new EquatableArray<StaticPatchGroupModel>(groups));
        }

        return new PatchClassModel(
            fullMetadataName,
            fullyQualifiedName,
            containingNamespace,
            PatchClassEmissionKind.DynamicDirect,
            null,
            EquatableArray<string>.Empty,
            EquatableArray<PartialTypeHeaderModel>.Empty,
            categories,
            EquatableArray<StaticPatchGroupModel>.Empty);
    }

    private static bool TryBuildStaticGroups(
        HarmonyClassPatchInfo classInfo,
        Compilation compilation,
        out ImmutableArray<StaticPatchGroupModel> groups)
    {
        List<StaticGroupBuilder> builders = [];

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
                target.IsUnboundGenericTarget || target.Method.IsGenericMethod ||
                !IsTypeFullyAccessible(target.TargetType, compilation))
            {
                groups = ImmutableArray<StaticPatchGroupModel>.Empty;
                return false;
            }

            var isIndexer = target.MethodType is HarmonyMethodType.Getter or HarmonyMethodType.Setter &&
                            (target.Property is { IsIndexer: true } || target.Method.IsPropertyIndexer);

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
                    : target.Property?.Name ?? target.Method.PropertyName ?? target.MemberDisplayName,
                HarmonyMethodType.Setter => isIndexer
                    ? target.Method.Name
                    : target.Property?.Name ?? target.Method.PropertyName ?? target.MemberDisplayName,
                HarmonyMethodType.Constructor => ".ctor",
                HarmonyMethodType.StaticConstructor => ".cctor",
                _ => target.Method.Name
            };

            var useNameofForMember = false;
            switch (target.MethodType)
            {
                case HarmonyMethodType.Getter or HarmonyMethodType.Setter:
                {
                    if (target.Property is { IsIndexer: false, CanBeReferencedByName: true } &&
                        compilation.IsSymbolAccessibleWithin(target.Property, compilation.Assembly))
                        useNameofForMember = true;

                    break;
                }
                case HarmonyMethodType.Normal:
                {
                    if (target.Method.CanBeReferencedByName &&
                        target.Method.IsAccessible &&
                        target.Method.Symbol is { MethodKind: MethodKind.Ordinary } methodSymbol &&
                        compilation.IsSymbolAccessibleWithin(methodSymbol, compilation.Assembly))
                        useNameofForMember = true;

                    break;
                }
            }

            var canBeReferencedByName = pm.Method.CanBeReferencedByName;
            var isAccessibleFromGeneratedClass = compilation.IsSymbolAccessibleWithin(pm.Method, compilation.Assembly);

            var metadata = ExtractHarmonyMethodMeta(pm.Method);
            var patchRef = new PatchMethodRefModel(
                pm.Kind,
                pm.Method.Name,
                canBeReferencedByName,
                isAccessibleFromGeneratedClass,
                new EquatableArray<ReflectionTypeRef>(patchParamTypes.ToImmutable()),
                metadata);

            var targetParamArray = new EquatableArray<ReflectionTypeRef>(targetParamTypes.ToImmutable());

            // Try merging with an existing group for the same target member that doesn't already have this PatchKind
            var matchingGroup = builders.FirstOrDefault(existing =>
                string.Equals(existing.TargetTypeDisplay, targetTypeDisplay, StringComparison.Ordinal) &&
                string.Equals(existing.MemberName, memberName, StringComparison.Ordinal) &&
                existing.MethodType == target.MethodType && existing.IsIndexer == isIndexer &&
                existing.IncludeParameterTypes == includeTargetParamTypes &&
                existing.TargetParameterTypes.Equals(targetParamArray) && existing.GetPatch(pm.Kind) == null);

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
        return TryCreateReflectionTypeRef(parameter.Type, parameter.RefKind, compilation, out typeRef);
    }

    private static bool TryCreateReflectionTypeRef(
        ResolvedTargetParameter parameter,
        Compilation compilation,
        out ReflectionTypeRef? typeRef)
    {
        return TryCreateReflectionTypeRef(parameter.Type, parameter.RefKind, compilation, out typeRef);
    }

    private static bool TryCreateReflectionTypeRef(
        ITypeSymbol? type,
        RefKind refKind,
        Compilation compilation,
        out ReflectionTypeRef? typeRef)
    {
        if (type == null)
        {
            typeRef = null;
            return false;
        }

        var isByRef = refKind is RefKind.Ref or RefKind.Out or RefKind.In or RefKind.RefReadOnlyParameter;

        var isPointer = false;
        var baseType = type;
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
        var stack = new Stack<ITypeSymbol>();
        stack.Push(type);

        while (stack.Count > 0)
            switch (stack.Pop())
            {
                case IErrorTypeSymbol:
                case ITypeParameterSymbol:
                case IDynamicTypeSymbol:
                    return false;

                case IArrayTypeSymbol array:
                    stack.Push(array.ElementType);
                    break;

                case IPointerTypeSymbol pointer:
                    stack.Push(pointer.PointedAtType);
                    break;

                case INamedTypeSymbol named:
                    if (named.IsUnboundGenericType ||
                        !compilation.IsSymbolAccessibleWithin(named, compilation.Assembly))
                        return false;

                    foreach (var typeArg in named.TypeArguments)
                        stack.Push(typeArg);

                    break;

                case var other:
                    if (!compilation.IsSymbolAccessibleWithin(other, compilation.Assembly))
                        return false;

                    break;
            }

        return true;
    }

    private static HarmonyMethodMetaModel ExtractHarmonyMethodMeta(IMethodSymbol method)
    {
        var hasPriority = false;
        var priority = -1;
        List<string> before = [];
        List<string> after = [];

        foreach (var attr in method.GetAttributes())
            if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyPriorityAttribute) &&
                attr.ConstructorArguments is [{ Value: int prio } _])
            {
                hasPriority = true;
                priority = prio;
            }
            else if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyBeforeAttribute) &&
                     attr.ConstructorArguments is [{ Kind: TypedConstantKind.Array } _])
            {
                foreach (var item in attr.ConstructorArguments[0].Values)
                    if (item.Value is string id)
                        before.Add(id);
            }
            else if (HarmonySymbols.IsHarmonyAttribute(attr, HarmonySymbols.HarmonyAfterAttribute) &&
                     attr.ConstructorArguments is [{ Kind: TypedConstantKind.Array } _])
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
        var uniqueByName =
            new Dictionary<string, PatchClassModel>(StringComparer.Ordinal);
        foreach (var model in Enumerable.OfType<PatchClassModel>(collected)
                     .Where(model => model.EmissionKind != PatchClassEmissionKind.Skip)
                     .Where(model => !uniqueByName.ContainsKey(model.FullMetadataName)))
            uniqueByName.Add(model.FullMetadataName, model);

        if (uniqueByName.Count == 0)
            return;

        var classes = uniqueByName.Values
            .OrderBy(static c => c.FullMetadataName, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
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
            EmitPatchInvocation(sb, classes[i], i, "            ");
        sb.AppendLine("        }");

        if (compCtx.HasPatchCategory)
        {
            sb.AppendLine();
            sb.AppendLine(
                "        public static void PatchAllUncategorizedGenerated(this global::HarmonyLib.Harmony harmony)");
            sb.AppendLine("        {");
            for (var i = 0; i < classes.Count; i++)
                if (classes[i].Categories.IsEmpty)
                    EmitPatchInvocation(sb, classes[i], i, "            ");

            sb.AppendLine("        }");

            sb.AppendLine();
            sb.AppendLine(
                "        public static void PatchCategoryGenerated(this global::HarmonyLib.Harmony harmony, string category)");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (category)");
            sb.AppendLine("            {");

            var byCategory =
                new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
            for (var i = 0; i < classes.Count; i++)
                foreach (var cat in classes[i].Categories)
                {
                    if (!byCategory.TryGetValue(cat, out var list))
                    {
                        list = [];
                        byCategory.Add(cat, list);
                    }

                    list.Add(i);
                }

            foreach (var kvp in byCategory)
            {
                sb.AppendLine($"                case {FormatStringLiteral(kvp.Key)}:");
                foreach (var idx in kvp.Value)
                    EmitPatchInvocation(sb, classes[idx], idx, "                    ");
                sb.AppendLine("                    break;");
            }

            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }

        // Per-class helper methods
        for (var i = 0; i < classes.Count; i++)
        {
            if (classes[i].EmissionKind == PatchClassEmissionKind.StaticPartialHelper)
                continue;

            sb.AppendLine();
            sb.AppendLine($"        private static void ApplyPatch_{i}(global::HarmonyLib.Harmony harmony)");
            sb.AppendLine("        {");
            EmitPatchClassBody(sb, classes[i]);
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        foreach (var model in classes)
            if (model.EmissionKind == PatchClassEmissionKind.StaticPartialHelper)
            {
                sb.AppendLine();
                EmitPartialHelperType(sb, model);
            }

        context.AddSource("HarmonyGeneratedPatches.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitPatchInvocation(StringBuilder sb, PatchClassModel model, int index, string indent)
    {
        if (model.EmissionKind == PatchClassEmissionKind.StaticPartialHelper)
            sb.AppendLine($"{indent}{model.FullyQualifiedName}.__ApplyGeneratedPatches(harmony);");
        else
            sb.AppendLine($"{indent}ApplyPatch_{index}(harmony);");
    }

    private static void EmitPartialHelperType(StringBuilder sb, PatchClassModel model)
    {
        var baseIndent = 0;
        if (!string.IsNullOrEmpty(model.ContainingNamespace))
        {
            sb.AppendLine($"namespace {model.ContainingNamespace}");
            sb.AppendLine("{");
            baseIndent = 1;
        }

        var hierarchy = model.PartialTypeHierarchy;
        for (var i = 0; i < hierarchy.Length; i++)
        {
            var indent = new string(' ', (baseIndent + i) * 4);
            var header = hierarchy[i];
            var modifiers = new List<string>();
            if (!string.IsNullOrEmpty(header.Accessibility))
                modifiers.Add(header.Accessibility);
            if (header.IsStatic)
                modifiers.Add("static");
            if (header.IsReadOnly)
                modifiers.Add("readonly");
            if (header.IsRef)
                modifiers.Add("ref");
            modifiers.Add("partial");
            modifiers.Add(header.TypeKeyword);
            modifiers.Add(EscapeIdentifier(header.Name));

            sb.AppendLine($"{indent}{string.Join(" ", modifiers)}");
            sb.AppendLine($"{indent}{{");
        }

        var memberIndent = new string(' ', (baseIndent + hierarchy.Length) * 4);
        sb.AppendLine(
            $"{memberIndent}internal static void __ApplyGeneratedPatches(global::HarmonyLib.Harmony harmony)");
        sb.AppendLine($"{memberIndent}{{");
        EmitStaticPatchGroups(sb, model, memberIndent + "    ", true);
        sb.AppendLine($"{memberIndent}}}");

        for (var i = hierarchy.Length - 1; i >= 0; i--)
        {
            var indent = new string(' ', (baseIndent + i) * 4);
            sb.AppendLine($"{indent}}}");
        }

        if (!string.IsNullOrEmpty(model.ContainingNamespace))
            sb.AppendLine("}");
    }

    private static void EmitPatchClassBody(StringBuilder sb, PatchClassModel model)
    {
        switch (model.EmissionKind)
        {
            case PatchClassEmissionKind.DynamicDirect:
                sb.AppendLine($"            harmony.CreateClassProcessor(typeof({model.FullyQualifiedName})).Patch();");
                return;
            case PatchClassEmissionKind.DynamicNestedReflection:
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
        }

        EmitStaticPatchGroups(sb, model, "            ", false);
    }

    private static void EmitStaticPatchGroups(
        StringBuilder sb,
        PatchClassModel model,
        string indent,
        bool isInsidePatchType)
    {
        for (var g = 0; g < model.StaticGroups.Length; g++)
        {
            var group = model.StaticGroups[g];
            var origVar = $"original_{g}";
            var origExpr = FormatTargetLookupExpression(group);
            sb.AppendLine($"{indent}global::System.Reflection.MethodBase? {origVar} = {origExpr};");
            sb.AppendLine($"{indent}if ({origVar} != null)");
            sb.AppendLine($"{indent}{{");

            var bodyIndent = indent + "    ";
            var prefixArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Prefix, $"prefix_{g}",
                bodyIndent, isInsidePatchType);
            var postfixArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Postfix, $"postfix_{g}",
                bodyIndent, isInsidePatchType);
            var transpilerArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Transpiler,
                $"transpiler_{g}", bodyIndent, isInsidePatchType);
            var finalizerArg = EmitPatchMethodVariable(sb, model.FullyQualifiedName, group.Finalizer, $"finalizer_{g}",
                bodyIndent, isInsidePatchType);

            List<string> patchArgs = [origVar];
            if (prefixArg != "null")
                patchArgs.Add($"prefix: {prefixArg}");
            if (postfixArg != "null")
                patchArgs.Add($"postfix: {postfixArg}");
            if (transpilerArg != "null")
                patchArgs.Add($"transpiler: {transpilerArg}");
            if (finalizerArg != "null")
                patchArgs.Add($"finalizer: {finalizerArg}");

            sb.AppendLine($"{bodyIndent}harmony.Patch({string.Join(", ", patchArgs)});");
            sb.AppendLine($"{indent}}}");
        }
    }

    private static string EmitPatchMethodVariable(
        StringBuilder sb,
        string patchClassQualifiedName,
        PatchMethodRefModel? patchMethod,
        string varName,
        string indent,
        bool isInsidePatchType)
    {
        if (patchMethod == null)
            return "null";

        var useNameof = isInsidePatchType
            ? patchMethod.CanBeReferencedByName
            : patchMethod.UseNameofFromGeneratedClass;

        var nameExpr = useNameof
            ? isInsidePatchType
                ? $"nameof({EscapeIdentifier(patchMethod.MethodName)})"
                : $"nameof({patchClassQualifiedName}.{EscapeIdentifier(patchMethod.MethodName)})"
            : FormatStringLiteral(patchMethod.MethodName);

        var paramTypesExpr = FormatTypeArrayExpression(patchMethod.ParameterTypes);
        var methodInfoVar = $"{varName}_mi";

        sb.AppendLine(
            $"{indent}global::System.Reflection.MethodInfo? {methodInfoVar} = typeof({patchClassQualifiedName}).GetMethod({nameExpr}, global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic, null, {paramTypesExpr}, null);");

        var hmArgs = new StringBuilder();
        hmArgs.Append(methodInfoVar);
        if (patchMethod.Metadata.HasPriority)
            hmArgs.Append($", priority: {patchMethod.Metadata.Priority}");
        if (!patchMethod.Metadata.Before.IsEmpty)
            hmArgs.Append($", before: {FormatStringArrayLiteral(patchMethod.Metadata.Before)}");
        if (!patchMethod.Metadata.After.IsEmpty)
            hmArgs.Append($", after: {FormatStringArrayLiteral(patchMethod.Metadata.After)}");

        sb.AppendLine(
            $"{indent}global::HarmonyLib.HarmonyMethod? {varName} = {methodInfoVar} != null ? new global::HarmonyLib.HarmonyMethod({hmArgs}) : null;");

        return varName;
    }

    private static string FormatTargetLookupExpression(StaticPatchGroupModel group)
    {
        var typeofTarget = $"typeof({group.TargetTypeDisplay})";
        var memberExpr = group.UseNameofForMember
            ? $"nameof({group.TargetTypeDisplay}.{EscapeIdentifier(group.MemberName)})"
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

        var sb = new StringBuilder("new global::System.Type[] { ");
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
        var sb = new StringBuilder("new string[] { ");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");

            sb.Append(FormatStringLiteral(values[i]));
        }

        sb.Append(" }");
        return sb.ToString();
    }

    private static bool TryBuildPartialTypeHierarchy(
        INamedTypeSymbol typeSymbol,
        CancellationToken cancellationToken,
        out EquatableArray<PartialTypeHeaderModel> hierarchy)
    {
        List<PartialTypeHeaderModel> headers = [];
        var cursor = typeSymbol;
        while (cursor != null)
        {
            if (cursor.IsGenericType || cursor.DeclaringSyntaxReferences.Length == 0)
            {
                hierarchy = EquatableArray<PartialTypeHeaderModel>.Empty;
                return false;
            }

            foreach (var syntaxRef in cursor.DeclaringSyntaxReferences)
                if (syntaxRef.GetSyntax(cancellationToken) is not TypeDeclarationSyntax typeDecl ||
                    !typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    hierarchy = EquatableArray<PartialTypeHeaderModel>.Empty;
                    return false;
                }

            var accessibility = cursor.DeclaredAccessibility switch
            {
                Accessibility.Public => "public",
                Accessibility.Internal => "internal",
                Accessibility.Protected => "protected",
                Accessibility.ProtectedOrInternal => "protected internal",
                Accessibility.ProtectedAndInternal => "private protected",
                Accessibility.Private => "private",
                _ => string.Empty
            };

            var typeKeyword = cursor.TypeKind switch
            {
                TypeKind.Struct => cursor.IsRecord ? "record struct" : "struct",
                TypeKind.Interface => "interface",
                _ => cursor.IsRecord ? "record" : "class"
            };

            headers.Add(new PartialTypeHeaderModel(
                accessibility,
                cursor.IsStatic,
                cursor.TypeKind == TypeKind.Struct && cursor.IsReadOnly,
                cursor.IsRefLikeType,
                typeKeyword,
                cursor.Name));

            cursor = cursor.ContainingType;
        }

        headers.Reverse();
        hierarchy = new EquatableArray<PartialTypeHeaderModel>(headers.ToImmutableArray());
        return true;
    }

    private static string EscapeIdentifier(string identifier)
    {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;
    }

    private static string FormatStringLiteral(string value)
    {
        return SymbolDisplay.FormatLiteral(value, true);
    }

    private sealed class StaticGroupBuilder(
        string targetTypeDisplay,
        string memberName,
        HarmonyMethodType methodType,
        bool isIndexer,
        bool useNameofForMember,
        bool includeParameterTypes,
        EquatableArray<ReflectionTypeRef> targetParameterTypes)
    {
        private PatchMethodRefModel? _finalizer;
        private PatchMethodRefModel? _postfix;

        private PatchMethodRefModel? _prefix;
        private PatchMethodRefModel? _transpiler;
        public string TargetTypeDisplay { get; } = targetTypeDisplay;
        public string MemberName { get; } = memberName;
        public HarmonyMethodType MethodType { get; } = methodType;
        public bool IsIndexer { get; } = isIndexer;
        public bool UseNameofForMember { get; } = useNameofForMember;
        public bool IncludeParameterTypes { get; } = includeParameterTypes;
        public EquatableArray<ReflectionTypeRef> TargetParameterTypes { get; } = targetParameterTypes;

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