using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HarmonyAnalyzer.Resolution;

internal enum HarmonyMethodType
{
    Normal = 0,
    Getter = 1,
    Setter = 2,
    Constructor = 3,
    StaticConstructor = 4,
    Enumerator = 5,
    Async = 6
}

internal enum HarmonyArgumentType
{
    Normal = 0,
    Ref = 1,
    Out = 2,
    Pointer = 3
}

internal enum PatchKind
{
    None = 0,
    Prefix = 1,
    Postfix = 2,
    Transpiler = 3,
    Finalizer = 4,
    ReversePatch = 5
}

internal enum TargetResolutionStatus
{
    NotApplicable = 0,
    Resolved = 1,
    NotFound = 2,
    Ambiguous = 3
}

internal sealed class MergedPatchSpec
{
    public ITypeSymbol? DeclaringType { get; set; }
    public string? MethodName { get; set; }
    public bool MethodNameSpecified { get; set; }
    public HarmonyMethodType MethodType { get; set; } = HarmonyMethodType.Normal;
    public bool MethodTypeSpecified { get; set; }
    public ImmutableArray<ITypeSymbol>? ArgumentTypes { get; set; }
    public ImmutableArray<HarmonyArgumentType>? ArgumentVariations { get; set; }
    public AttributeArgumentSyntax? MethodNameArgumentSyntax { get; set; }
    public AttributeSyntax? TargetAttributeSyntax { get; set; }
    public bool HasDynamicOrUnresolvableSpec { get; set; }
    public bool HasAnyPatchAttribute { get; set; }

    public MergedPatchSpec Clone()
    {
        return new MergedPatchSpec
        {
            DeclaringType = DeclaringType,
            MethodName = MethodName,
            MethodNameSpecified = MethodNameSpecified,
            MethodType = MethodType,
            MethodTypeSpecified = MethodTypeSpecified,
            ArgumentTypes = ArgumentTypes,
            ArgumentVariations = ArgumentVariations,
            MethodNameArgumentSyntax = MethodNameArgumentSyntax,
            TargetAttributeSyntax = TargetAttributeSyntax,
            HasDynamicOrUnresolvableSpec = HasDynamicOrUnresolvableSpec,
            HasAnyPatchAttribute = HasAnyPatchAttribute
        };
    }
}

internal sealed class ResolvedPatchTarget(
    TargetResolutionStatus status,
    ITypeSymbol? targetType,
    bool isUnboundGenericTarget,
    IMethodSymbol? method,
    IPropertySymbol? property,
    HarmonyMethodType methodType,
    string memberDisplayName,
    bool isOverloaded)
{
    public TargetResolutionStatus Status { get; } = status;
    public ITypeSymbol? TargetType { get; } = targetType;
    public bool IsUnboundGenericTarget { get; } = isUnboundGenericTarget;
    public IMethodSymbol? Method { get; } = method;
    public IPropertySymbol? Property { get; } = property;
    public HarmonyMethodType MethodType { get; } = methodType;
    public string MemberDisplayName { get; } = memberDisplayName;
    public bool IsOverloaded { get; } = isOverloaded;
}

internal sealed class HarmonyPatchMethodInfo(
    IMethodSymbol method,
    PatchKind kind,
    bool hasExplicitPatchKindAttribute,
    bool hasMethodLevelHarmonyPatch,
    bool shouldSkipAllValidation,
    bool shouldSkipTargetValidation,
    bool isDynamicOrUnsupported,
    MergedPatchSpec spec,
    ResolvedPatchTarget target)
{
    public IMethodSymbol Method { get; } = method;
    public PatchKind Kind { get; } = kind;
    public bool HasExplicitPatchKindAttribute { get; } = hasExplicitPatchKindAttribute;
    public bool HasMethodLevelHarmonyPatch { get; } = hasMethodLevelHarmonyPatch;
    public bool ShouldSkipAllValidation { get; } = shouldSkipAllValidation;
    public bool ShouldSkipTargetValidation { get; } = shouldSkipTargetValidation;
    public bool IsDynamicOrUnsupported { get; } = isDynamicOrUnsupported;
    public MergedPatchSpec Spec { get; } = spec;
    public ResolvedPatchTarget Target { get; } = target;
}

internal sealed class HarmonyClassPatchInfo(
    INamedTypeSymbol typeSymbol,
    bool hasHarmonyPatchAttribute,
    bool hasPrepareHook,
    bool hasCleanupHook,
    bool hasTargetMethodHook,
    bool hasTargetMethodsHook,
    bool hasOptionalOrUnknownAttribute,
    bool shouldSkipAllValidation,
    bool hasAnyPatchMemberForHarm008,
    MergedPatchSpec classSpec,
    ImmutableArray<HarmonyPatchMethodInfo> patchMethods,
    ImmutableArray<string> categories)
{
    public INamedTypeSymbol TypeSymbol { get; } = typeSymbol;
    public bool HasHarmonyPatchAttribute { get; } = hasHarmonyPatchAttribute;
    public bool HasPrepareHook { get; } = hasPrepareHook;
    public bool HasCleanupHook { get; } = hasCleanupHook;
    public bool HasTargetMethodHook { get; } = hasTargetMethodHook;
    public bool HasTargetMethodsHook { get; } = hasTargetMethodsHook;
    public bool HasOptionalOrUnknownAttribute { get; } = hasOptionalOrUnknownAttribute;
    public bool HasDynamicHooks => HasPrepareHook || HasCleanupHook || HasTargetMethodHook || HasTargetMethodsHook;
    public bool ShouldSkipAllValidation { get; } = shouldSkipAllValidation;
    public bool HasAnyPatchMemberForHarm008 { get; } = hasAnyPatchMemberForHarm008;
    public MergedPatchSpec ClassSpec { get; } = classSpec;
    public ImmutableArray<HarmonyPatchMethodInfo> PatchMethods { get; } = patchMethods;
    public ImmutableArray<string> Categories { get; } = categories;
}

internal sealed class AvailableParameterCandidate(
    string name,
    ITypeSymbol? type,
    RefKind refKind,
    string? fallbackTypeName,
    string? fallbackNamespace,
    string description)
{
    public string Name { get; } = name;
    public ITypeSymbol? Type { get; } = type;
    public RefKind RefKind { get; } = refKind;
    public string? FallbackTypeName { get; } = fallbackTypeName;
    public string? FallbackNamespace { get; } = fallbackNamespace;
    public string Description { get; } = description;
}