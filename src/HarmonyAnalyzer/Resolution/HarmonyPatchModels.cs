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
    Ambiguous = 3,
    NotFoundInReferenceAssembly = 4,
    MethodTypeMismatch = 5
}

internal enum MethodTypeMismatchKind
{
    None = 0,
    PropertyWithoutMethodType = 1,
    MethodWithPropertyMethodType = 2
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
    public AttributeArgumentSyntax? MethodTypeArgumentSyntax { get; set; }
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
            MethodTypeArgumentSyntax = MethodTypeArgumentSyntax,
            TargetAttributeSyntax = TargetAttributeSyntax,
            HasDynamicOrUnresolvableSpec = HasDynamicOrUnresolvableSpec,
            HasAnyPatchAttribute = HasAnyPatchAttribute
        };
    }
}

internal sealed class ResolvedTargetParameter(
    string name,
    ITypeSymbol? type,
    RefKind refKind,
    IParameterSymbol? symbol = null)
{
    public string Name { get; } = name;
    public ITypeSymbol? Type { get; } = type;
    public RefKind RefKind { get; } = refKind;
    public IParameterSymbol? Symbol { get; } = symbol;
}

internal sealed class ResolvedTargetMethod(
    INamedTypeSymbol declaringType,
    string name,
    bool isStatic,
    ITypeSymbol? returnType,
    bool returnsVoid,
    ImmutableArray<ResolvedTargetParameter> parameters,
    bool isGenericMethod,
    bool isAccessible,
    bool canBeReferencedByName,
    IMethodSymbol? symbol = null,
    bool isPropertyIndexer = false,
    string? propertyName = null)
{
    public INamedTypeSymbol DeclaringType { get; } = declaringType;
    public string Name { get; } = name;
    public bool IsStatic { get; } = isStatic;
    public ITypeSymbol? ReturnType { get; } = returnType;
    public bool ReturnsVoid { get; } = returnsVoid;
    public ImmutableArray<ResolvedTargetParameter> Parameters { get; } = parameters;
    public bool IsGenericMethod { get; } = isGenericMethod;
    public bool IsAccessible { get; } = isAccessible;
    public bool CanBeReferencedByName { get; } = canBeReferencedByName;
    public IMethodSymbol? Symbol { get; } = symbol;
    public bool IsPropertyIndexer { get; } = isPropertyIndexer;
    public string? PropertyName { get; } = propertyName;

    public static ResolvedTargetMethod FromSymbol(
        IMethodSymbol method,
        Compilation compilation,
        bool isPropertyIndexer = false,
        string? propertyName = null)
    {
        var paramsBuilder = ImmutableArray.CreateBuilder<ResolvedTargetParameter>(method.Parameters.Length);
        foreach (var p in method.Parameters)
            paramsBuilder.Add(new ResolvedTargetParameter(p.Name, p.Type, p.RefKind, p));

        return new ResolvedTargetMethod(
            method.ContainingType,
            method.Name,
            method.IsStatic,
            method.ReturnType,
            method.ReturnsVoid,
            paramsBuilder.MoveToImmutable(),
            method.IsGenericMethod,
            compilation.IsSymbolAccessibleWithin(method, compilation.Assembly),
            method.CanBeReferencedByName,
            method,
            isPropertyIndexer,
            propertyName);
    }
}

internal sealed class ResolvedTargetField(
    INamedTypeSymbol declaringType,
    string name,
    ITypeSymbol? fieldType,
    bool isStatic,
    IFieldSymbol? symbol = null)
{
    public INamedTypeSymbol DeclaringType { get; } = declaringType;
    public string Name { get; } = name;
    public ITypeSymbol? FieldType { get; } = fieldType;
    public bool IsStatic { get; } = isStatic;
    public IFieldSymbol? Symbol { get; } = symbol;

    public static ResolvedTargetField FromSymbol(IFieldSymbol field)
    {
        return new ResolvedTargetField(
            field.ContainingType,
            field.Name,
            field.Type,
            field.IsStatic,
            field);
    }
}

internal sealed class ResolvedPatchTarget(
    TargetResolutionStatus status,
    ITypeSymbol? targetType,
    bool isUnboundGenericTarget,
    ResolvedTargetMethod? method,
    IPropertySymbol? property,
    HarmonyMethodType methodType,
    string memberDisplayName,
    bool isOverloaded,
    MethodTypeMismatchKind mismatchKind = MethodTypeMismatchKind.None,
    bool propertyHasGetter = false,
    bool propertyHasSetter = false)
{
    public TargetResolutionStatus Status { get; } = status;
    public ITypeSymbol? TargetType { get; } = targetType;
    public bool IsUnboundGenericTarget { get; } = isUnboundGenericTarget;
    public ResolvedTargetMethod? Method { get; } = method;
    public IPropertySymbol? Property { get; } = property;
    public HarmonyMethodType MethodType { get; } = methodType;
    public string MemberDisplayName { get; } = memberDisplayName;
    public bool IsOverloaded { get; } = isOverloaded;
    public MethodTypeMismatchKind MismatchKind { get; } = mismatchKind;
    public bool PropertyHasGetter { get; } = propertyHasGetter;
    public bool PropertyHasSetter { get; } = propertyHasSetter;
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

internal enum TargetMemberKind
{
    Method = 0,
    Property = 1
}

internal sealed class TargetMemberCandidate(
    string name,
    TargetMemberKind kind,
    string declaringTypeName,
    bool isDeclaredOnTargetType,
    Accessibility accessibility,
    int overloadCount,
    bool hasGetter = false,
    bool hasSetter = false)
{
    public string Name { get; } = name;
    public TargetMemberKind Kind { get; } = kind;
    public string DeclaringTypeName { get; } = declaringTypeName;
    public bool IsDeclaredOnTargetType { get; } = isDeclaredOnTargetType;
    public Accessibility Accessibility { get; } = accessibility;
    public int OverloadCount { get; } = overloadCount;
    public bool HasGetter { get; } = hasGetter;
    public bool HasSetter { get; } = hasSetter;
}

internal readonly struct DuplicatePatchMetadataInfo(
    string metadataKind,
    AttributeSyntax? attributeSyntax)
{
    public string MetadataKind { get; } = metadataKind;
    public AttributeSyntax? AttributeSyntax { get; } = attributeSyntax;
}