using System;
using HarmonyAnalyzer.Resolution;

namespace HarmonyAnalyzer.Generator;

internal sealed class CompilationContextModel : IEquatable<CompilationContextModel>
{
    public CompilationContextModel(bool hasHarmony, bool hasPatchCategory)
    {
        HasHarmony = hasHarmony;
        HasPatchCategory = hasPatchCategory;
    }

    public bool HasHarmony { get; }
    public bool HasPatchCategory { get; }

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

internal sealed class HarmonyMethodMetaModel : IEquatable<HarmonyMethodMetaModel>
{
    public HarmonyMethodMetaModel(
        bool hasPriority,
        int priority,
        EquatableArray<string> before,
        EquatableArray<string> after)
    {
        HasPriority = hasPriority;
        Priority = priority;
        Before = before;
        After = after;
    }

    public bool HasPriority { get; }
    public int Priority { get; }
    public EquatableArray<string> Before { get; }
    public EquatableArray<string> After { get; }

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

internal sealed class ReflectionTypeRef : IEquatable<ReflectionTypeRef>
{
    public ReflectionTypeRef(string baseTypeDisplay, bool isByRef, bool isPointer)
    {
        BaseTypeDisplay = baseTypeDisplay;
        IsByRef = isByRef;
        IsPointer = isPointer;
    }

    public string BaseTypeDisplay { get; }
    public bool IsByRef { get; }
    public bool IsPointer { get; }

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

internal sealed class PatchMethodRefModel : IEquatable<PatchMethodRefModel>
{
    public PatchMethodRefModel(
        PatchKind kind,
        string methodName,
        bool useNameof,
        EquatableArray<ReflectionTypeRef> parameterTypes,
        HarmonyMethodMetaModel metadata)
    {
        Kind = kind;
        MethodName = methodName;
        UseNameof = useNameof;
        ParameterTypes = parameterTypes;
        Metadata = metadata;
    }

    public PatchKind Kind { get; }
    public string MethodName { get; }
    public bool UseNameof { get; }
    public EquatableArray<ReflectionTypeRef> ParameterTypes { get; }
    public HarmonyMethodMetaModel Metadata { get; }

    public bool Equals(PatchMethodRefModel? other)
    {
        if (other is null)
            return false;

        return Kind == other.Kind &&
               string.Equals(MethodName, other.MethodName, StringComparison.Ordinal) &&
               UseNameof == other.UseNameof &&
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
            hash = (hash * 397) ^ UseNameof.GetHashCode();
            hash = (hash * 397) ^ ParameterTypes.GetHashCode();
            hash = (hash * 397) ^ Metadata.GetHashCode();
            return hash;
        }
    }
}

internal sealed class StaticPatchGroupModel : IEquatable<StaticPatchGroupModel>
{
    public StaticPatchGroupModel(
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
    {
        TargetTypeDisplay = targetTypeDisplay;
        MemberName = memberName;
        MethodType = methodType;
        IsIndexer = isIndexer;
        UseNameofForMember = useNameofForMember;
        IncludeParameterTypes = includeParameterTypes;
        TargetParameterTypes = targetParameterTypes;
        Prefix = prefix;
        Postfix = postfix;
        Transpiler = transpiler;
        Finalizer = finalizer;
    }

    public string TargetTypeDisplay { get; }
    public string MemberName { get; }
    public HarmonyMethodType MethodType { get; }
    public bool IsIndexer { get; }
    public bool UseNameofForMember { get; }
    public bool IncludeParameterTypes { get; }
    public EquatableArray<ReflectionTypeRef> TargetParameterTypes { get; }
    public PatchMethodRefModel? Prefix { get; }
    public PatchMethodRefModel? Postfix { get; }
    public PatchMethodRefModel? Transpiler { get; }
    public PatchMethodRefModel? Finalizer { get; }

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
    DynamicDirect = 2,
    DynamicNestedReflection = 3
}

internal sealed class PatchClassModel : IEquatable<PatchClassModel>
{
    public PatchClassModel(
        string fullMetadataName,
        string fullyQualifiedName,
        PatchClassEmissionKind emissionKind,
        string? accessibleAncestorQualifiedName,
        EquatableArray<string> nestedTypeMetadataNames,
        EquatableArray<string> categories,
        EquatableArray<StaticPatchGroupModel> staticGroups)
    {
        FullMetadataName = fullMetadataName;
        FullyQualifiedName = fullyQualifiedName;
        EmissionKind = emissionKind;
        AccessibleAncestorQualifiedName = accessibleAncestorQualifiedName;
        NestedTypeMetadataNames = nestedTypeMetadataNames;
        Categories = categories;
        StaticGroups = staticGroups;
    }

    public string FullMetadataName { get; }
    public string FullyQualifiedName { get; }
    public PatchClassEmissionKind EmissionKind { get; }
    public string? AccessibleAncestorQualifiedName { get; }
    public EquatableArray<string> NestedTypeMetadataNames { get; }
    public EquatableArray<string> Categories { get; }
    public EquatableArray<StaticPatchGroupModel> StaticGroups { get; }

    public bool Equals(PatchClassModel? other)
    {
        if (other is null)
            return false;

        return string.Equals(FullMetadataName, other.FullMetadataName, StringComparison.Ordinal) &&
               string.Equals(FullyQualifiedName, other.FullyQualifiedName, StringComparison.Ordinal) &&
               EmissionKind == other.EmissionKind &&
               string.Equals(AccessibleAncestorQualifiedName, other.AccessibleAncestorQualifiedName,
                   StringComparison.Ordinal) &&
               NestedTypeMetadataNames.Equals(other.NestedTypeMetadataNames) &&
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
            hash = (hash * 397) ^ (int)EmissionKind;
            hash = (hash * 397) ^ (AccessibleAncestorQualifiedName != null
                ? StringComparer.Ordinal.GetHashCode(AccessibleAncestorQualifiedName)
                : 0);
            hash = (hash * 397) ^ NestedTypeMetadataNames.GetHashCode();
            hash = (hash * 397) ^ Categories.GetHashCode();
            hash = (hash * 397) ^ StaticGroups.GetHashCode();
            return hash;
        }
    }
}