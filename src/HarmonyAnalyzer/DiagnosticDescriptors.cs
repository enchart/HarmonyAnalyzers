using Microsoft.CodeAnalysis;

namespace HarmonyAnalyzer;

internal static class DiagnosticDescriptors
{
    private const string UsageCategory = "Harmony.Usage";
    private const string StyleCategory = "Harmony.Style";

    public static readonly DiagnosticDescriptor TargetNotFound = new(
        DiagnosticIds.TargetNotFound, "Target member not found",
        "Target {0} '{1}' could not be found on type '{2}'", UsageCategory,
        DiagnosticSeverity.Error, true,
        "The target method, property, or constructor specified in [HarmonyPatch] could not be found on the target type or its base types.");

    public static readonly DiagnosticDescriptor AmbiguousTarget = new(
        DiagnosticIds.AmbiguousTarget, "Ambiguous target overload",
        "Target {0} '{1}' on type '{2}' is ambiguous; specify parameter types to disambiguate",
        UsageCategory, DiagnosticSeverity.Error, true,
        "Multiple overloads match the [HarmonyPatch] specification.");

    public static readonly DiagnosticDescriptor PatchMustBeStatic = new(
        DiagnosticIds.PatchMustBeStatic, "Patch method must be static",
        "Harmony patch method '{0}' must be declared static", UsageCategory,
        DiagnosticSeverity.Error, true,
        "Harmony requires patch methods to be static.");

    public static readonly DiagnosticDescriptor InvalidInstanceParameter = new(
        DiagnosticIds.InvalidInstanceParameter, "Invalid __instance parameter", "{0}",
        UsageCategory, DiagnosticSeverity.Error, true,
        "The __instance parameter cannot be used on static targets and must be assignable from the target declaring type.");

    public static readonly DiagnosticDescriptor InvalidResultParameter = new(
        DiagnosticIds.InvalidResultParameter, "Invalid __result parameter", "{0}",
        UsageCategory, DiagnosticSeverity.Error, true,
        "The __result parameter cannot be used on void targets and must match the target return type.");

    public static readonly DiagnosticDescriptor InvalidReturnType = new(
        DiagnosticIds.InvalidReturnType, "Invalid patch or hook return type", "{0}",
        UsageCategory, DiagnosticSeverity.Error, true,
        "The patch or hook method return type does not match what Harmony expects.");

    public static readonly DiagnosticDescriptor InvalidInjectedParameter = new(
        DiagnosticIds.InvalidInjectedParameter, "Invalid injected parameter or field", "{0}",
        UsageCategory, DiagnosticSeverity.Error, true,
        "The injected field or original parameter could not be matched to a compatible member on the target.");

    public static readonly DiagnosticDescriptor MissingHarmonyPatchAttribute = new(
        DiagnosticIds.MissingHarmonyPatchAttribute, "Patch class missing [HarmonyPatch] attribute",
        "Class '{0}' contains Harmony patch methods but lacks [HarmonyPatch], so PatchAll() will skip it",
        UsageCategory, DiagnosticSeverity.Warning, true,
        "Harmony's PatchAll() only discovers classes decorated with [HarmonyPatch].");

    public static readonly DiagnosticDescriptor UseNameofInsteadOfString = new(
        DiagnosticIds.UseNameofInsteadOfString, "Use nameof(...) instead of string literal",
        "Use 'nameof({0}.{1})' instead of string literal \"{1}\"", StyleCategory,
        DiagnosticSeverity.Info, true,
        "Prefer nameof(...) when referencing accessible target members in [HarmonyPatch].");

    public static readonly DiagnosticDescriptor MethodTypeMismatch = new(
        DiagnosticIds.MethodTypeMismatch, "MethodType mismatch for target member",
        "{0}", UsageCategory,
        DiagnosticSeverity.Error, true,
        "Property targets require MethodType.Getter or MethodType.Setter, and normal method targets must not specify MethodType.Getter or MethodType.Setter.");

    public static readonly DiagnosticDescriptor DuplicateHarmonyPatchMetadata = new(
        DiagnosticIds.DuplicateHarmonyPatchMetadata, "Duplicate Harmony patch metadata",
        "Duplicate Harmony patch {0} specified on '{1}'; Harmony behavior with conflicting patch attributes is undefined",
        UsageCategory, DiagnosticSeverity.Warning, true,
        "Multiple [HarmonyPatch] attributes on the same symbol must not specify the same metadata kind.");
}