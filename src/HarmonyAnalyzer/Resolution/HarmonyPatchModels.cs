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

internal sealed class ResolvedPatchTarget
{
    public ResolvedPatchTarget(
        TargetResolutionStatus status,
        ITypeSymbol? targetType,
        bool isUnboundGenericTarget,
        IMethodSymbol? method,
        IPropertySymbol? property,
        HarmonyMethodType methodType,
        string memberDisplayName,
        bool isOverloaded)
    {
        Status = status;
        TargetType = targetType;
        IsUnboundGenericTarget = isUnboundGenericTarget;
        Method = method;
        Property = property;
        MethodType = methodType;
        MemberDisplayName = memberDisplayName;
        IsOverloaded = isOverloaded;
    }

    public TargetResolutionStatus Status { get; }
    public ITypeSymbol? TargetType { get; }
    public bool IsUnboundGenericTarget { get; }
    public IMethodSymbol? Method { get; }
    public IPropertySymbol? Property { get; }
    public HarmonyMethodType MethodType { get; }
    public string MemberDisplayName { get; }
    public bool IsOverloaded { get; }
}

internal sealed class HarmonyPatchMethodInfo
{
    public HarmonyPatchMethodInfo(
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
        Method = method;
        Kind = kind;
        HasExplicitPatchKindAttribute = hasExplicitPatchKindAttribute;
        HasMethodLevelHarmonyPatch = hasMethodLevelHarmonyPatch;
        ShouldSkipAllValidation = shouldSkipAllValidation;
        ShouldSkipTargetValidation = shouldSkipTargetValidation;
        IsDynamicOrUnsupported = isDynamicOrUnsupported;
        Spec = spec;
        Target = target;
    }

    public IMethodSymbol Method { get; }
    public PatchKind Kind { get; }
    public bool HasExplicitPatchKindAttribute { get; }
    public bool HasMethodLevelHarmonyPatch { get; }
    public bool ShouldSkipAllValidation { get; }
    public bool ShouldSkipTargetValidation { get; }
    public bool IsDynamicOrUnsupported { get; }
    public MergedPatchSpec Spec { get; }
    public ResolvedPatchTarget Target { get; }
}

internal sealed class HarmonyClassPatchInfo
{
    public HarmonyClassPatchInfo(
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
        TypeSymbol = typeSymbol;
        HasHarmonyPatchAttribute = hasHarmonyPatchAttribute;
        HasPrepareHook = hasPrepareHook;
        HasCleanupHook = hasCleanupHook;
        HasTargetMethodHook = hasTargetMethodHook;
        HasTargetMethodsHook = hasTargetMethodsHook;
        HasOptionalOrUnknownAttribute = hasOptionalOrUnknownAttribute;
        ShouldSkipAllValidation = shouldSkipAllValidation;
        HasAnyPatchMemberForHarm008 = hasAnyPatchMemberForHarm008;
        ClassSpec = classSpec;
        PatchMethods = patchMethods;
        Categories = categories;
    }

    public INamedTypeSymbol TypeSymbol { get; }
    public bool HasHarmonyPatchAttribute { get; }
    public bool HasPrepareHook { get; }
    public bool HasCleanupHook { get; }
    public bool HasTargetMethodHook { get; }
    public bool HasTargetMethodsHook { get; }
    public bool HasOptionalOrUnknownAttribute { get; }
    public bool HasDynamicHooks => HasPrepareHook || HasCleanupHook || HasTargetMethodHook || HasTargetMethodsHook;
    public bool ShouldSkipAllValidation { get; }
    public bool HasAnyPatchMemberForHarm008 { get; }
    public MergedPatchSpec ClassSpec { get; }
    public ImmutableArray<HarmonyPatchMethodInfo> PatchMethods { get; }
    public ImmutableArray<string> Categories { get; }
}

internal sealed class AvailableParameterCandidate
{
    public AvailableParameterCandidate(
        string name,
        ITypeSymbol? type,
        RefKind refKind,
        string? fallbackTypeName,
        string? fallbackNamespace,
        string description)
    {
        Name = name;
        Type = type;
        RefKind = refKind;
        FallbackTypeName = fallbackTypeName;
        FallbackNamespace = fallbackNamespace;
        Description = description;
    }

    public string Name { get; }
    public ITypeSymbol? Type { get; }
    public RefKind RefKind { get; }
    public string? FallbackTypeName { get; }
    public string? FallbackNamespace { get; }
    public string Description { get; }
}