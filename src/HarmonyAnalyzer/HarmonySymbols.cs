using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace HarmonyAnalyzer;

internal static class HarmonySymbols
{
    public const string Namespace = "HarmonyLib";

    public const string HarmonyType = "HarmonyLib.Harmony";
    public const string HarmonyPatchAttribute = "HarmonyLib.HarmonyPatch";
    public const string HarmonyPrefixAttribute = "HarmonyLib.HarmonyPrefix";
    public const string HarmonyPostfixAttribute = "HarmonyLib.HarmonyPostfix";
    public const string HarmonyTranspilerAttribute = "HarmonyLib.HarmonyTranspiler";
    public const string HarmonyILManipulatorAttribute = "HarmonyLib.HarmonyILManipulator";
    public const string HarmonyFinalizerAttribute = "HarmonyLib.HarmonyFinalizer";
    public const string HarmonyReversePatchAttribute = "HarmonyLib.HarmonyReversePatch";
    public const string CodeInstructionType = "HarmonyLib.CodeInstruction";
    public const string HarmonyTargetMethodAttribute = "HarmonyLib.HarmonyTargetMethod";
    public const string HarmonyTargetMethodsAttribute = "HarmonyLib.HarmonyTargetMethods";
    public const string HarmonyPrepareAttribute = "HarmonyLib.HarmonyPrepare";
    public const string HarmonyCleanupAttribute = "HarmonyLib.HarmonyCleanup";
    public const string HarmonyArgumentAttribute = "HarmonyLib.HarmonyArgument";
    public const string HarmonyPriorityAttribute = "HarmonyLib.HarmonyPriority";
    public const string HarmonyBeforeAttribute = "HarmonyLib.HarmonyBefore";
    public const string HarmonyAfterAttribute = "HarmonyLib.HarmonyAfter";
    public const string HarmonyPatchCategoryAttribute = "HarmonyLib.HarmonyPatchCategory";
    public const string HarmonyOptionalAttribute = "HarmonyLib.HarmonyOptional";
    public const string HarmonyPatchAllAttribute = "HarmonyLib.HarmonyPatchAll";
    public const string HarmonyDebugAttribute = "HarmonyLib.HarmonyDebug";
    public const string HarmonyDelegateAttribute = "HarmonyLib.HarmonyDelegate";
    public const string MethodTypeEnum = "HarmonyLib.MethodType";
    public const string ArgumentTypeEnum = "HarmonyLib.ArgumentType";

    public const string InstanceParam = "__instance";
    public const string ResultParam = "__result";
    public const string StateParam = "__state";
    public const string OriginalMethodParam = "__originalMethod";
    public const string ArgsParam = "__args";
    public const string RunOriginalParam = "__runOriginal";
    public const string ExceptionParam = "__exception";

    public static readonly HashSet<string> StandardSpecialParameters = new(StringComparer.Ordinal)
    {
        InstanceParam,
        ResultParam,
        StateParam,
        OriginalMethodParam,
        ArgsParam,
        RunOriginalParam,
        ExceptionParam
    };

    private static readonly HashSet<string> KnownHarmonyAttributes = new(StringComparer.Ordinal)
    {
        HarmonyPatchAttribute,
        HarmonyPrefixAttribute,
        HarmonyPostfixAttribute,
        HarmonyTranspilerAttribute,
        HarmonyILManipulatorAttribute,
        HarmonyFinalizerAttribute,
        HarmonyReversePatchAttribute,
        HarmonyTargetMethodAttribute,
        HarmonyTargetMethodsAttribute,
        HarmonyPrepareAttribute,
        HarmonyCleanupAttribute,
        HarmonyArgumentAttribute,
        HarmonyPriorityAttribute,
        HarmonyBeforeAttribute,
        HarmonyAfterAttribute,
        HarmonyPatchCategoryAttribute,
        HarmonyOptionalAttribute,
        HarmonyPatchAllAttribute,
        HarmonyDebugAttribute,
        HarmonyDelegateAttribute
    };

    public static readonly string[] PatchAttributeMetadataNames =
    [
        HarmonyPatchAttribute,
        HarmonyPrefixAttribute,
        HarmonyPostfixAttribute,
        HarmonyTranspilerAttribute,
        HarmonyILManipulatorAttribute,
        HarmonyFinalizerAttribute,
        HarmonyReversePatchAttribute
    ];

    public static string GetFullMetadataName(INamedTypeSymbol type)
    {
        if (type.ContainingType != null)
            return GetFullMetadataName(type.ContainingType) + "+" + type.MetadataName;

        if (type.ContainingNamespace == null || type.ContainingNamespace.IsGlobalNamespace)
            return type.MetadataName;

        return type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;
    }

    public static bool IsHarmonyAttribute(AttributeData attribute, string fullMetadataName)
    {
        var attrClass = attribute.AttributeClass;
        if (attrClass == null || attrClass.TypeKind == TypeKind.Error)
            return false;

        return string.Equals(GetFullMetadataName(attrClass), fullMetadataName, StringComparison.Ordinal);
    }

    public static bool IsUnknownHarmonyAttribute(AttributeData attribute)
    {
        var attrClass = attribute.AttributeClass;
        if (attrClass == null || attrClass.TypeKind == TypeKind.Error)
            return false;

        var ns = attrClass.ContainingNamespace?.ToDisplayString();
        if (!string.Equals(ns, Namespace, StringComparison.Ordinal))
            return false;

        var fullName = GetFullMetadataName(attrClass);
        return !KnownHarmonyAttributes.Contains(fullName);
    }

    public static bool HasAttribute(ISymbol symbol, string fullMetadataName)
    {
        return Enumerable.Any(symbol.GetAttributes(), attr => IsHarmonyAttribute(attr, fullMetadataName));
    }

    public static bool HasUnknownHarmonyAttribute(ISymbol symbol)
    {
        return Enumerable.Any(symbol.GetAttributes(), IsUnknownHarmonyAttribute);
    }

    public static bool CompilationHasAnyHarmonyPatchAttribute(Compilation compilation)
    {
        foreach (var name in PatchAttributeMetadataNames)
            if (compilation.GetTypeByMetadataName(name) != null)
                return true;

        return false;
    }
}