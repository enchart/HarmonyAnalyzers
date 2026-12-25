using System;
using HarmonyAnalyzer.Resolution;

namespace HarmonyAnalyzer.Generator;

internal sealed class CompilationContextModel(bool hasHarmony, bool hasPatchCategory)
    : IEquatable<CompilationContextModel>
{
    public bool HasHarmony { get; } = hasHarmony;
    public bool HasPatchCategory { get; } = hasPatchCategory;

    public bool Equals(CompilationContextModel? other)
    {
        if (other is null)
            return false;

        return HasHarmony == other.HasHarmony && HasPatchCategory == other.HasPatchCategory;
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as CompilationContextModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            return (HasHarmony.GetHashCode() * 397) ^ HasPatchCategory.GetHashCode();
        }
    }
}

internal sealed class HarmonyMethodMetaModel(
    bool hasPriority,
    int priority,
    EquatableArray<string> before,
    EquatableArray<string> after)
    : IEquatable<HarmonyMethodMetaModel>
{
    public bool HasPriority { get; } = hasPriority;
    public int Priority { get; } = priority;
    public EquatableArray<string> Before { get; } = before;
    public EquatableArray<string> After { get; } = after;

    public bool HasAnyMetadata => HasPriority || !Before.IsEmpty || !After.IsEmpty;

    public bool Equals(HarmonyMethodMetaModel? other)
    {
        if (other is null)
            return false;

        return HasPriority == other.HasPriority &&
               Priority == other.Priority &&
               Before.Equals(other.Before) &&
               After.Equals(other.After);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as HarmonyMethodMetaModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = HasPriority.GetHashCode();
            hash = (hash * 397) ^ Priority;
            hash = (hash * 397) ^ Before.GetHashCode();
            hash = (hash * 397) ^ After.GetHashCode();
            return hash;
        }
    }
}

internal sealed class ReflectionTypeRef(string baseTypeDisplay, bool isByRef, bool isPointer)
    : IEquatable<ReflectionTypeRef>
{
    public string BaseTypeDisplay { get; } = baseTypeDisplay;
    public bool IsByRef { get; } = isByRef;
    public bool IsPointer { get; } = isPointer;

    public bool Equals(ReflectionTypeRef? other)
    {
        if (other is null)
            return false;

        return string.Equals(BaseTypeDisplay, other.BaseTypeDisplay, StringComparison.Ordinal) &&
               IsByRef == other.IsByRef &&
               IsPointer == other.IsPointer;
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as ReflectionTypeRef);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(BaseTypeDisplay);
            hash = (hash * 397) ^ IsByRef.GetHashCode();
            hash = (hash * 397) ^ IsPointer.GetHashCode();
            return hash;
        }
    }
}

internal sealed class PartialTypeHeaderModel(
    string accessibility,
    bool isStatic,
    bool isReadOnly,
    bool isRef,
    string typeKeyword,
    string name)
    : IEquatable<PartialTypeHeaderModel>
{
    public string Accessibility { get; } = accessibility;
    public bool IsStatic { get; } = isStatic;
    public bool IsReadOnly { get; } = isReadOnly;
    public bool IsRef { get; } = isRef;
    public string TypeKeyword { get; } = typeKeyword;
    public string Name { get; } = name;

    public bool Equals(PartialTypeHeaderModel? other)
    {
        if (other is null)
            return false;

        return string.Equals(Accessibility, other.Accessibility, StringComparison.Ordinal) &&
               IsStatic == other.IsStatic &&
               IsReadOnly == other.IsReadOnly &&
               IsRef == other.IsRef &&
               string.Equals(TypeKeyword, other.TypeKeyword, StringComparison.Ordinal) &&
               string.Equals(Name, other.Name, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as PartialTypeHeaderModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(Accessibility);
            hash = (hash * 397) ^ IsStatic.GetHashCode();
            hash = (hash * 397) ^ IsReadOnly.GetHashCode();
            hash = (hash * 397) ^ IsRef.GetHashCode();
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(TypeKeyword);
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Name);
            return hash;
        }
    }
}

internal sealed class PatchMethodRefModel(
    PatchKind kind,
    string methodName,
    bool canBeReferencedByName,
    bool isAccessibleFromGeneratedClass,
    EquatableArray<ReflectionTypeRef> parameterTypes,
    HarmonyMethodMetaModel metadata)
    : IEquatable<PatchMethodRefModel>
{
    public PatchKind Kind { get; } = kind;
    public string MethodName { get; } = methodName;
    public bool CanBeReferencedByName { get; } = canBeReferencedByName;
    public bool IsAccessibleFromGeneratedClass { get; } = isAccessibleFromGeneratedClass;
    public bool UseNameofFromGeneratedClass => CanBeReferencedByName && IsAccessibleFromGeneratedClass;
    public EquatableArray<ReflectionTypeRef> ParameterTypes { get; } = parameterTypes;
    public HarmonyMethodMetaModel Metadata { get; } = metadata;

    public bool Equals(PatchMethodRefModel? other)
    {
        if (other is null)
            return false;

        return Kind == other.Kind &&
               string.Equals(MethodName, other.MethodName, StringComparison.Ordinal) &&
               CanBeReferencedByName == other.CanBeReferencedByName &&
               IsAccessibleFromGeneratedClass == other.IsAccessibleFromGeneratedClass &&
               ParameterTypes.Equals(other.ParameterTypes) &&
               Metadata.Equals(other.Metadata);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as PatchMethodRefModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = (int)Kind;
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(MethodName);
            hash = (hash * 397) ^ CanBeReferencedByName.GetHashCode();
            hash = (hash * 397) ^ IsAccessibleFromGeneratedClass.GetHashCode();
            hash = (hash * 397) ^ ParameterTypes.GetHashCode();
            hash = (hash * 397) ^ Metadata.GetHashCode();
            return hash;
        }
    }
}

internal sealed class StaticPatchGroupModel(
    string targetTypeDisplay,
    string memberName,
    HarmonyMethodType methodType,
    bool isIndexer,
    bool useNameofForMember,
    bool includeParameterTypes,
    EquatableArray<ReflectionTypeRef> targetParameterTypes,
    PatchMethodRefModel? prefix,
    PatchMethodRefModel? postfix,
    PatchMethodRefModel? transpiler,
    PatchMethodRefModel? finalizer)
    : IEquatable<StaticPatchGroupModel>
{
    public string TargetTypeDisplay { get; } = targetTypeDisplay;
    public string MemberName { get; } = memberName;
    public HarmonyMethodType MethodType { get; } = methodType;
    public bool IsIndexer { get; } = isIndexer;
    public bool UseNameofForMember { get; } = useNameofForMember;
    public bool IncludeParameterTypes { get; } = includeParameterTypes;
    public EquatableArray<ReflectionTypeRef> TargetParameterTypes { get; } = targetParameterTypes;
    public PatchMethodRefModel? Prefix { get; } = prefix;
    public PatchMethodRefModel? Postfix { get; } = postfix;
    public PatchMethodRefModel? Transpiler { get; } = transpiler;
    public PatchMethodRefModel? Finalizer { get; } = finalizer;

    public bool Equals(StaticPatchGroupModel? other)
    {
        if (other is null)
            return false;

        return string.Equals(TargetTypeDisplay, other.TargetTypeDisplay, StringComparison.Ordinal) &&
               string.Equals(MemberName, other.MemberName, StringComparison.Ordinal) &&
               MethodType == other.MethodType &&
               IsIndexer == other.IsIndexer &&
               UseNameofForMember == other.UseNameofForMember &&
               IncludeParameterTypes == other.IncludeParameterTypes &&
               TargetParameterTypes.Equals(other.TargetParameterTypes) &&
               Equals(Prefix, other.Prefix) &&
               Equals(Postfix, other.Postfix) &&
               Equals(Transpiler, other.Transpiler) &&
               Equals(Finalizer, other.Finalizer);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as StaticPatchGroupModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(TargetTypeDisplay);
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(MemberName);
            hash = (hash * 397) ^ (int)MethodType;
            hash = (hash * 397) ^ IsIndexer.GetHashCode();
            hash = (hash * 397) ^ UseNameofForMember.GetHashCode();
            hash = (hash * 397) ^ IncludeParameterTypes.GetHashCode();
            hash = (hash * 397) ^ TargetParameterTypes.GetHashCode();
            hash = (hash * 397) ^ (Prefix?.GetHashCode() ?? 0);
            hash = (hash * 397) ^ (Postfix?.GetHashCode() ?? 0);
            hash = (hash * 397) ^ (Transpiler?.GetHashCode() ?? 0);
            hash = (hash * 397) ^ (Finalizer?.GetHashCode() ?? 0);
            return hash;
        }
    }
}

internal enum PatchClassEmissionKind
{
    Skip = 0,
    Static = 1,
    StaticPartialHelper = 2,
    DynamicDirect = 3,
    DynamicNestedReflection = 4
}

internal sealed class PatchClassModel(
    string fullMetadataName,
    string fullyQualifiedName,
    string containingNamespace,
    PatchClassEmissionKind emissionKind,
    string? accessibleAncestorQualifiedName,
    EquatableArray<string> nestedTypeMetadataNames,
    EquatableArray<PartialTypeHeaderModel> partialTypeHierarchy,
    EquatableArray<string> categories,
    EquatableArray<StaticPatchGroupModel> staticGroups)
    : IEquatable<PatchClassModel>
{
    public string FullMetadataName { get; } = fullMetadataName;
    public string FullyQualifiedName { get; } = fullyQualifiedName;
    public string ContainingNamespace { get; } = containingNamespace;
    public PatchClassEmissionKind EmissionKind { get; } = emissionKind;
    public string? AccessibleAncestorQualifiedName { get; } = accessibleAncestorQualifiedName;
    public EquatableArray<string> NestedTypeMetadataNames { get; } = nestedTypeMetadataNames;
    public EquatableArray<PartialTypeHeaderModel> PartialTypeHierarchy { get; } = partialTypeHierarchy;
    public EquatableArray<string> Categories { get; } = categories;
    public EquatableArray<StaticPatchGroupModel> StaticGroups { get; } = staticGroups;

    public bool Equals(PatchClassModel? other)
    {
        if (other is null)
            return false;

        return string.Equals(FullMetadataName, other.FullMetadataName, StringComparison.Ordinal) &&
               string.Equals(FullyQualifiedName, other.FullyQualifiedName, StringComparison.Ordinal) &&
               string.Equals(ContainingNamespace, other.ContainingNamespace, StringComparison.Ordinal) &&
               EmissionKind == other.EmissionKind &&
               string.Equals(AccessibleAncestorQualifiedName, other.AccessibleAncestorQualifiedName,
                   StringComparison.Ordinal) &&
               NestedTypeMetadataNames.Equals(other.NestedTypeMetadataNames) &&
               PartialTypeHierarchy.Equals(other.PartialTypeHierarchy) &&
               Categories.Equals(other.Categories) &&
               StaticGroups.Equals(other.StaticGroups);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as PatchClassModel);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(FullMetadataName);
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(FullyQualifiedName);
            hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(ContainingNamespace);
            hash = (hash * 397) ^ (int)EmissionKind;
            hash = (hash * 397) ^ (AccessibleAncestorQualifiedName != null
                ? StringComparer.Ordinal.GetHashCode(AccessibleAncestorQualifiedName)
                : 0);
            hash = (hash * 397) ^ NestedTypeMetadataNames.GetHashCode();
            hash = (hash * 397) ^ PartialTypeHierarchy.GetHashCode();
            hash = (hash * 397) ^ Categories.GetHashCode();
            hash = (hash * 397) ^ StaticGroups.GetHashCode();
            return hash;
        }
    }
}