using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace HarmonyAnalyzer.Resolution;

internal static class RawMetadataMemberResolver
{
    private const string ReferenceAssemblyAttributeName = "System.Runtime.CompilerServices.ReferenceAssemblyAttribute";

    private static readonly ConditionalWeakTable<Compilation, CompilationMetadataCache> Cache = new();

    public static bool ShouldUseFallback(ITypeSymbol searchType, Compilation compilation)
    {
        if (compilation.Options.MetadataImportOptions == MetadataImportOptions.All)
            return false;

        foreach (var current in HarmonyPatchResolver.EnumerateTypeHierarchy(searchType))
            if (IsExternalAssemblyType(current, compilation))
                return true;

        return false;
    }

    public static bool IsExternalAssemblyType(ITypeSymbol type, Compilation compilation)
    {
        return type is INamedTypeSymbol { ContainingAssembly: not null } named &&
               !SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, compilation.Assembly);
    }

    public static bool IsInStrippedReferenceAssembly(
        ITypeSymbol searchType,
        Compilation compilation,
        bool checkBaseTypes)
    {
        var isFirst = true;
        foreach (var current in HarmonyPatchResolver.EnumerateTypeHierarchy(searchType))
        {
            if (!isFirst)
            {
                if (!checkBaseTypes)
                    break;

                // Core runtime base types almost always come from ref/ assemblies (e.g. System.Runtime / netstandard).
                if (current.SpecialType is SpecialType.System_Object
                    or SpecialType.System_ValueType
                    or SpecialType.System_Enum
                    or SpecialType.System_Delegate
                    or SpecialType.System_MulticastDelegate)
                    continue;
            }

            isFirst = false;

            if (current is not INamedTypeSymbol { ContainingAssembly: { } asm } ||
                SymbolEqualityComparer.Default.Equals(asm, compilation.Assembly))
                continue;

            if (HasReferenceAssemblyAttribute(asm))
                return true;
        }

        return false;
    }

    private static bool HasReferenceAssemblyAttribute(IAssemblySymbol assembly)
    {
        foreach (var attr in assembly.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass == null || attrClass.TypeKind == TypeKind.Error)
                continue;

            if (string.Equals(HarmonySymbols.GetFullMetadataName(attrClass), ReferenceAssemblyAttributeName,
                    StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static List<ResolvedTargetMethod> FindMethods(
        INamedTypeSymbol declaringType,
        string methodName,
        Compilation compilation)
    {
        var results = new List<ResolvedTargetMethod>();
        if (string.Equals(methodName, ".ctor", StringComparison.Ordinal) ||
            string.Equals(methodName, ".cctor", StringComparison.Ordinal))
            return results;

        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return results;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        var provider = new RoslynSignatureTypeProvider(compilation, declaringType.ContainingAssembly);
        var genericContext = BuildGenericContext(declaringType);

        foreach (var methodHandle in typeDef.GetMethods())
        {
            var methodDef = reader.GetMethodDefinition(methodHandle);
            if (!reader.StringComparer.Equals(methodDef.Name, methodName))
                continue;

            var decoded = DecodeMethod(
                declaringType,
                reader,
                methodDef,
                methodName,
                provider,
                genericContext,
                false,
                null);
            if (decoded != null)
                results.Add(decoded);
        }

        return results;
    }

    public static List<ResolvedTargetMethod> FindConstructors(
        INamedTypeSymbol declaringType,
        Compilation compilation)
    {
        var results = new List<ResolvedTargetMethod>();
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return results;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        var provider = new RoslynSignatureTypeProvider(compilation, declaringType.ContainingAssembly);
        var genericContext = BuildGenericContext(declaringType);

        foreach (var methodHandle in typeDef.GetMethods())
        {
            var methodDef = reader.GetMethodDefinition(methodHandle);
            if ((methodDef.Attributes & MethodAttributes.Static) != 0 ||
                !reader.StringComparer.Equals(methodDef.Name, ".ctor"))
                continue;

            var decoded = DecodeMethod(
                declaringType,
                reader,
                methodDef,
                ".ctor",
                provider,
                genericContext,
                false,
                null);
            if (decoded != null)
                results.Add(decoded);
        }

        return results;
    }

    public static ResolvedTargetMethod? FindStaticConstructor(
        INamedTypeSymbol declaringType,
        Compilation compilation)
    {
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return null;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        var provider = new RoslynSignatureTypeProvider(compilation, declaringType.ContainingAssembly);
        var genericContext = BuildGenericContext(declaringType);

        foreach (var methodHandle in typeDef.GetMethods())
        {
            var methodDef = reader.GetMethodDefinition(methodHandle);
            if ((methodDef.Attributes & MethodAttributes.Static) == 0 ||
                !reader.StringComparer.Equals(methodDef.Name, ".cctor"))
                continue;

            return DecodeMethod(
                declaringType,
                reader,
                methodDef,
                ".cctor",
                provider,
                genericContext,
                false,
                null);
        }

        return null;
    }

    public static List<(ResolvedTargetMethod Accessor, ImmutableArray<ResolvedTargetParameter> PropertyParameters)>
        FindPropertyAccessors(
            INamedTypeSymbol declaringType,
            string propName,
            bool isGetter,
            Compilation compilation)
    {
        var results = new List<(ResolvedTargetMethod, ImmutableArray<ResolvedTargetParameter>)>();
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return results;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        var provider = new RoslynSignatureTypeProvider(compilation, declaringType.ContainingAssembly);
        var genericContext = BuildGenericContext(declaringType);
        var seenMethods = new HashSet<MethodDefinitionHandle>();

        foreach (var propHandle in typeDef.GetProperties())
        {
            var propDef = reader.GetPropertyDefinition(propHandle);
            var accessors = propDef.GetAccessors();
            var accessorHandle = isGetter ? accessors.Getter : accessors.Setter;
            if (accessorHandle.IsNil)
                continue;

            var name = reader.GetString(propDef.Name);
            var accessorDef = reader.GetMethodDefinition(accessorHandle);
            var accessorName = reader.GetString(accessorDef.Name);

            // Decode to determine indexer arity accurately.
            var decoded = DecodeMethod(
                declaringType,
                reader,
                accessorDef,
                accessorName,
                provider,
                genericContext,
                false,
                name);
            if (decoded == null)
                continue;

            var isIndexer = isGetter
                ? decoded.Parameters.Length > 0
                : decoded.Parameters.Length > 1;

            var nameMatches = propName.Length == 0
                ? isIndexer
                : string.Equals(name, propName, StringComparison.Ordinal);

            if (!nameMatches)
                continue;

            if (isIndexer)
                decoded = new ResolvedTargetMethod(
                    decoded.DeclaringType,
                    decoded.Name,
                    decoded.IsStatic,
                    decoded.ReturnType,
                    decoded.ReturnsVoid,
                    decoded.Parameters,
                    decoded.IsGenericMethod,
                    decoded.IsAccessible,
                    decoded.CanBeReferencedByName,
                    decoded.Symbol,
                    true,
                    name);

            var propertyParameters = isGetter
                ? decoded.Parameters
                : decoded.Parameters.Length > 0
                    ? decoded.Parameters.RemoveAt(decoded.Parameters.Length - 1)
                    : ImmutableArray<ResolvedTargetParameter>.Empty;

            seenMethods.Add(accessorHandle);
            results.Add((decoded, propertyParameters));
        }

        if (propName.Length > 0)
        {
            var expectedAccessorName = (isGetter ? "get_" : "set_") + propName;
            foreach (var methodHandle in typeDef.GetMethods())
            {
                if (seenMethods.Contains(methodHandle))
                    continue;

                var methodDef = reader.GetMethodDefinition(methodHandle);
                if (!reader.StringComparer.Equals(methodDef.Name, expectedAccessorName))
                    continue;

                var decoded = DecodeMethod(
                    declaringType,
                    reader,
                    methodDef,
                    expectedAccessorName,
                    provider,
                    genericContext,
                    false,
                    propName);
                if (decoded == null)
                    continue;

                var propertyParameters = isGetter
                    ? decoded.Parameters
                    : decoded.Parameters.Length > 0
                        ? decoded.Parameters.RemoveAt(decoded.Parameters.Length - 1)
                        : ImmutableArray<ResolvedTargetParameter>.Empty;

                results.Add((decoded, propertyParameters));
            }
        }

        return results;
    }

    public static bool TryEnumerateMethods(
        INamedTypeSymbol declaringType,
        Compilation compilation,
        out List<RawMethodInfo> methods,
        CancellationToken cancellationToken = default)
    {
        methods = new List<RawMethodInfo>();
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return false;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        foreach (var methodHandle in typeDef.GetMethods())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var methodDef = reader.GetMethodDefinition(methodHandle);
            if ((methodDef.Attributes & (MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)) != 0)
                continue;

            var name = reader.GetString(methodDef.Name);
            if (IsExcludedMethodName(name))
                continue;

            var accessibility = MapMethodAccessibility(methodDef.Attributes);
            var isVirtual = (methodDef.Attributes & MethodAttributes.Virtual) != 0;
            var isOverride = isVirtual && (methodDef.Attributes & MethodAttributes.NewSlot) == 0;
            methods.Add(new RawMethodInfo(name, accessibility, isOverride, isVirtual));
        }

        return true;
    }

    public static bool TryEnumerateProperties(
        INamedTypeSymbol declaringType,
        Compilation compilation,
        out List<RawPropertyInfo> properties,
        CancellationToken cancellationToken = default)
    {
        properties = new List<RawPropertyInfo>();
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return false;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        foreach (var propHandle in typeDef.GetProperties())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var propDef = reader.GetPropertyDefinition(propHandle);
            var name = reader.GetString(propDef.Name);
            if (string.IsNullOrEmpty(name) || name.IndexOf('<') >= 0 || name.IndexOf('>') >= 0)
                continue;

            var accessors = propDef.GetAccessors();
            var hasGetter = !accessors.Getter.IsNil;
            var hasSetter = !accessors.Setter.IsNil;
            if (!hasGetter && !hasSetter)
                continue;

            var getterAcc = hasGetter
                ? MapMethodAccessibility(reader.GetMethodDefinition(accessors.Getter).Attributes)
                : Accessibility.NotApplicable;
            var setterAcc = hasSetter
                ? MapMethodAccessibility(reader.GetMethodDefinition(accessors.Setter).Attributes)
                : Accessibility.NotApplicable;
            var accessibility = GetHigherAccessibility(getterAcc, setterAcc);

            properties.Add(new RawPropertyInfo(name, accessibility, hasGetter, hasSetter));
        }

        return true;
    }

    public static bool TryFindPropertyAccessors(
        INamedTypeSymbol declaringType,
        string propertyName,
        Compilation compilation,
        out bool hasGetter,
        out bool hasSetter)
    {
        hasGetter = false;
        hasSetter = false;

        if (string.IsNullOrEmpty(propertyName) ||
            !TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return false;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        foreach (var propHandle in typeDef.GetProperties())
        {
            var propDef = reader.GetPropertyDefinition(propHandle);
            if (!reader.StringComparer.Equals(propDef.Name, propertyName))
                continue;

            var accessors = propDef.GetAccessors();
            hasGetter |= !accessors.Getter.IsNil;
            hasSetter |= !accessors.Setter.IsNil;
        }

        return hasGetter || hasSetter;
    }

    public static bool HasNormalMethod(
        INamedTypeSymbol declaringType,
        string methodName,
        Compilation compilation)
    {
        if (IsExcludedMethodName(methodName) ||
            !TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return false;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        foreach (var methodHandle in typeDef.GetMethods())
        {
            var methodDef = reader.GetMethodDefinition(methodHandle);
            if ((methodDef.Attributes & (MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)) != 0)
                continue;

            if (reader.StringComparer.Equals(methodDef.Name, methodName))
                return true;
        }

        return false;
    }

    public static bool TryGetCachedTargetMethods(
        Compilation compilation,
        string typeKey,
        out ImmutableArray<TargetMemberCandidate> methods)
    {
        var cache = Cache.GetValue(compilation, static _ => new CompilationMetadataCache());
        return cache.TryGetTargetMethods(typeKey, out methods);
    }

    public static void CacheTargetMethods(
        Compilation compilation,
        string typeKey,
        ImmutableArray<TargetMemberCandidate> methods)
    {
        var cache = Cache.GetValue(compilation, static _ => new CompilationMetadataCache());
        cache.CacheTargetMethods(typeKey, methods);
    }

    public static bool TryGetCachedTargetProperties(
        Compilation compilation,
        string typeKey,
        out ImmutableArray<TargetMemberCandidate> properties)
    {
        var cache = Cache.GetValue(compilation, static _ => new CompilationMetadataCache());
        return cache.TryGetTargetProperties(typeKey, out properties);
    }

    public static void CacheTargetProperties(
        Compilation compilation,
        string typeKey,
        ImmutableArray<TargetMemberCandidate> properties)
    {
        var cache = Cache.GetValue(compilation, static _ => new CompilationMetadataCache());
        cache.CacheTargetProperties(typeKey, properties);
    }

    internal static bool IsExcludedMethodName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return true;

        if (string.Equals(name, ".ctor", StringComparison.Ordinal) ||
            string.Equals(name, ".cctor", StringComparison.Ordinal))
            return true;

        if (name.StartsWith("get_", StringComparison.Ordinal) ||
            name.StartsWith("set_", StringComparison.Ordinal) ||
            name.StartsWith("add_", StringComparison.Ordinal) ||
            name.StartsWith("remove_", StringComparison.Ordinal))
            return true;

        return name.IndexOf('<') >= 0 || name.IndexOf('>') >= 0;
    }

    private static Accessibility MapMethodAccessibility(MethodAttributes attributes)
    {
        return (attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => Accessibility.Public,
            MethodAttributes.Family => Accessibility.Protected,
            MethodAttributes.Assembly => Accessibility.Internal,
            MethodAttributes.FamORAssem => Accessibility.ProtectedOrInternal,
            MethodAttributes.FamANDAssem => Accessibility.ProtectedAndInternal,
            _ => Accessibility.Private
        };
    }

    internal static Accessibility GetHigherAccessibility(Accessibility a, Accessibility b)
    {
        return GetAccessibilityRank(a) >= GetAccessibilityRank(b) ? a : b;
    }

    private static int GetAccessibilityRank(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => 6,
            Accessibility.ProtectedOrInternal => 5,
            Accessibility.Internal => 4,
            Accessibility.Protected => 3,
            Accessibility.ProtectedAndInternal => 2,
            Accessibility.Private => 1,
            _ => 0
        };
    }

    public static ResolvedTargetField? FindField(
        INamedTypeSymbol declaringType,
        string fieldName,
        Compilation compilation)
    {
        if (!TryLocateTypeDefinition(declaringType, compilation, out var reader, out var typeHandle))
            return null;

        var typeDef = reader.GetTypeDefinition(typeHandle);
        var provider = new RoslynSignatureTypeProvider(compilation, declaringType.ContainingAssembly);
        var genericContext = BuildGenericContext(declaringType);

        foreach (var fieldHandle in typeDef.GetFields())
        {
            var fieldDef = reader.GetFieldDefinition(fieldHandle);
            if (!reader.StringComparer.Equals(fieldDef.Name, fieldName))
                continue;

            DecodedType decoded;
            try
            {
                decoded = fieldDef.DecodeSignature(provider, genericContext);
            }
            catch (BadImageFormatException)
            {
                decoded = default;
            }
            catch (ArgumentException)
            {
                decoded = default;
            }
            catch (InvalidOperationException)
            {
                decoded = default;
            }

            var isStatic = (fieldDef.Attributes & FieldAttributes.Static) != 0;
            return new ResolvedTargetField(
                declaringType,
                fieldName,
                decoded.Symbol,
                isStatic,
                null);
        }

        return null;
    }

    private static bool TryLocateTypeDefinition(
        INamedTypeSymbol declaringType,
        Compilation compilation,
        out MetadataReader reader,
        out TypeDefinitionHandle typeHandle)
    {
        reader = default!;
        typeHandle = default;

        if (!IsExternalAssemblyType(declaringType, compilation))
            return false;

        if (compilation.GetMetadataReference(declaringType.ContainingAssembly) is not PortableExecutableReference peRef)
            return false;

        Metadata metadata;
        try
        {
            // Never dispose AssemblyMetadata/ModuleMetadata returned here; Roslyn owns it.
            metadata = peRef.GetMetadata();
        }
        catch (IOException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        var cache = Cache.GetValue(compilation, static _ => new CompilationMetadataCache());

        if (metadata is AssemblyMetadata assemblyMetadata)
        {
            foreach (var module in assemblyMetadata.GetModules())
                if (FindTypeDefinition(declaringType, module, cache, out reader, out typeHandle))
                    return true;
        }
        else if (metadata is ModuleMetadata moduleMetadata)
            return FindTypeDefinition(declaringType, moduleMetadata, cache, out reader, out typeHandle);

        return false;
    }

    private static bool FindTypeDefinition(
        INamedTypeSymbol curType,
        ModuleMetadata module,
        CompilationMetadataCache cache,
        out MetadataReader reader,
        out TypeDefinitionHandle handle)
    {
        reader = module.GetMetadataReader();
        handle = default;

        var orig = curType.OriginalDefinition;
        var chain = new List<INamedTypeSymbol>();
        var cursor = orig;
        while (cursor != null)
        {
            chain.Add(cursor);
            cursor = cursor.ContainingType;
        }

        chain.Reverse();

        var root = chain[0];
        var rootNs = BuildNamespaceMetadataName(root.ContainingNamespace);
        var rootFullName = rootNs.Length == 0
            ? root.MetadataName
            : rootNs + "." + root.MetadataName;

        var rootMap = cache.GetOrBuildRootTypeMap(module.Id, reader);
        if (!rootMap.TryGetValue(rootFullName, out var currentHandle))
            return false;

        for (var i = 1; i < chain.Count; i++)
        {
            var currentDef = reader.GetTypeDefinition(currentHandle);
            var targetNestedName = chain[i].MetadataName;
            var foundNested = false;

            foreach (var nestedHandle in currentDef.GetNestedTypes())
            {
                var nestedDef = reader.GetTypeDefinition(nestedHandle);
                if (reader.StringComparer.Equals(nestedDef.Name, targetNestedName))
                {
                    currentHandle = nestedHandle;
                    foundNested = true;
                    break;
                }
            }

            if (!foundNested)
                return false;
        }

        handle = currentHandle;
        return true;
    }

    private static string BuildNamespaceMetadataName(INamespaceSymbol? ns)
    {
        if (ns == null || ns.IsGlobalNamespace)
            return string.Empty;

        var parts = new List<string>();
        var current = ns;
        while (current != null && !current.IsGlobalNamespace)
        {
            parts.Add(current.Name);
            current = current.ContainingNamespace;
        }

        parts.Reverse();
        return string.Join(".", parts);
    }

    private static GenericContext BuildGenericContext(INamedTypeSymbol declaringType)
    {
        var chain = new List<INamedTypeSymbol>();
        var cursor = declaringType;
        while (cursor != null)
        {
            chain.Add(cursor);
            cursor = cursor.ContainingType;
        }

        chain.Reverse();

        var args = ImmutableArray.CreateBuilder<ITypeSymbol>();
        foreach (var type in chain)
        {
            if (type.Arity <= 0)
                continue;

            if (type.IsUnboundGenericType)
                foreach (var tp in type.OriginalDefinition.TypeParameters)
                    args.Add(tp);
            else
                foreach (var ta in type.TypeArguments)
                    args.Add(ta);
        }

        return new GenericContext(args.ToImmutable());
    }

    private static ResolvedTargetMethod? DecodeMethod(
        INamedTypeSymbol declaringType,
        MetadataReader reader,
        MethodDefinition methodDef,
        string methodName,
        RoslynSignatureTypeProvider provider,
        GenericContext genericContext,
        bool isPropertyIndexer,
        string? propertyName)
    {
        MethodSignature<DecodedType> signature;
        try
        {
            signature = methodDef.DecodeSignature(provider, genericContext);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var paramCount = signature.ParameterTypes.Length;
        var paramNames = new string[paramCount];
        var paramAttrs = new ParameterAttributes[paramCount];
        var paramIsReadOnly = new bool[paramCount];

        foreach (var paramHandle in methodDef.GetParameters())
        {
            var param = reader.GetParameter(paramHandle);
            if (param.SequenceNumber == 0)
                continue;

            var index = param.SequenceNumber - 1;
            if (index < 0 || index >= paramCount)
                continue;

            paramNames[index] = reader.GetString(param.Name);
            paramAttrs[index] = param.Attributes;

            if (signature.ParameterTypes[index].IsByRef)
                paramIsReadOnly[index] = HasIsReadOnlyAttribute(reader, param);
        }

        var paramsBuilder = ImmutableArray.CreateBuilder<ResolvedTargetParameter>(paramCount);
        for (var i = 0; i < paramCount; i++)
        {
            var decodedParam = signature.ParameterTypes[i];
            var attrs = paramAttrs[i];
            var refKind = DetermineRefKind(decodedParam, attrs, paramIsReadOnly[i]);
            paramsBuilder.Add(new ResolvedTargetParameter(
                paramNames[i] ?? string.Empty,
                decodedParam.Symbol,
                refKind));
        }

        var isStatic = (methodDef.Attributes & MethodAttributes.Static) != 0;
        var returnType = signature.ReturnType.Symbol;
        var returnsVoid = returnType is { SpecialType: SpecialType.System_Void };
        var isGenericMethod = methodDef.GetGenericParameters().Count > 0;

        return new ResolvedTargetMethod(
            declaringType,
            methodName,
            isStatic,
            returnType,
            returnsVoid,
            paramsBuilder.MoveToImmutable(),
            isGenericMethod,
            false,
            false,
            null,
            isPropertyIndexer,
            propertyName);
    }

    private static RefKind DetermineRefKind(DecodedType decodedParam, ParameterAttributes attrs, bool isReadOnlyAttr)
    {
        if (!decodedParam.IsByRef)
            return RefKind.None;

        var isOut = (attrs & ParameterAttributes.Out) != 0;
        var isIn = (attrs & ParameterAttributes.In) != 0;

        if (isOut && !isIn)
            return RefKind.Out;

        if ((isIn && !isOut) || decodedParam.IsInModifier || isReadOnlyAttr)
            return RefKind.In;

        return RefKind.Ref;
    }

    private static bool HasIsReadOnlyAttribute(MetadataReader reader, Parameter param)
    {
        foreach (var attrHandle in param.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(attrHandle);
            if (TryGetAttributeTypeName(reader, attr.Constructor, out var ns, out var name) &&
                string.Equals(ns, "System.Runtime.CompilerServices", StringComparison.Ordinal) &&
                string.Equals(name, "IsReadOnlyAttribute", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool TryGetAttributeTypeName(
        MetadataReader reader,
        EntityHandle ctorHandle,
        out string ns,
        out string name)
    {
        ns = string.Empty;
        name = string.Empty;

        EntityHandle typeHandle;
        if (ctorHandle.Kind == HandleKind.MemberReference)
            typeHandle = reader.GetMemberReference((MemberReferenceHandle)ctorHandle).Parent;
        else if (ctorHandle.Kind == HandleKind.MethodDefinition)
            typeHandle = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle).GetDeclaringType();
        else
            return false;

        if (typeHandle.Kind == HandleKind.TypeReference)
        {
            var typeRef = reader.GetTypeReference((TypeReferenceHandle)typeHandle);
            ns = reader.GetString(typeRef.Namespace);
            name = reader.GetString(typeRef.Name);
            return true;
        }

        if (typeHandle.Kind == HandleKind.TypeDefinition)
        {
            var typeDef = reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
            ns = reader.GetString(typeDef.Namespace);
            name = reader.GetString(typeDef.Name);
            return true;
        }

        return false;
    }

    public readonly struct RawMethodInfo(string name, Accessibility accessibility, bool isOverride, bool isVirtual)
    {
        public string Name { get; } = name;
        public Accessibility Accessibility { get; } = accessibility;
        public bool IsOverride { get; } = isOverride;
        public bool IsVirtual { get; } = isVirtual;
    }

    public readonly struct RawPropertyInfo(string name, Accessibility accessibility, bool hasGetter, bool hasSetter)
    {
        public string Name { get; } = name;
        public Accessibility Accessibility { get; } = accessibility;
        public bool HasGetter { get; } = hasGetter;
        public bool HasSetter { get; } = hasSetter;
    }

    private sealed class CompilationMetadataCache
    {
        private readonly ConcurrentDictionary<MetadataId, Dictionary<string, TypeDefinitionHandle>> _rootTypesByModule =
            new();

        private readonly ConcurrentDictionary<string, ImmutableArray<TargetMemberCandidate>> _targetMethods =
            new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, ImmutableArray<TargetMemberCandidate>> _targetProperties =
            new(StringComparer.Ordinal);

        public Dictionary<string, TypeDefinitionHandle> GetOrBuildRootTypeMap(MetadataId moduleId,
            MetadataReader reader)
        {
            return _rootTypesByModule.GetOrAdd(moduleId, _ => BuildRootTypeMap(reader));
        }

        public bool TryGetTargetMethods(string typeKey, out ImmutableArray<TargetMemberCandidate> methods)
        {
            return _targetMethods.TryGetValue(typeKey, out methods);
        }

        public void CacheTargetMethods(string typeKey, ImmutableArray<TargetMemberCandidate> methods)
        {
            _targetMethods.TryAdd(typeKey, methods);
        }

        public bool TryGetTargetProperties(string typeKey, out ImmutableArray<TargetMemberCandidate> properties)
        {
            return _targetProperties.TryGetValue(typeKey, out properties);
        }

        public void CacheTargetProperties(string typeKey, ImmutableArray<TargetMemberCandidate> properties)
        {
            _targetProperties.TryAdd(typeKey, properties);
        }

        private static Dictionary<string, TypeDefinitionHandle> BuildRootTypeMap(MetadataReader reader)
        {
            var map = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
            foreach (var handle in reader.TypeDefinitions)
            {
                var def = reader.GetTypeDefinition(handle);
                if (def.IsNested)
                    continue;

                var ns = reader.GetString(def.Namespace);
                var name = reader.GetString(def.Name);
                var fullName = ns.Length == 0 ? name : ns + "." + name;
                if (!map.ContainsKey(fullName))
                    map.Add(fullName, handle);
            }

            return map;
        }
    }

    private readonly struct DecodedType(ITypeSymbol? symbol, bool isByRef = false, bool isInModifier = false)
    {
        public ITypeSymbol? Symbol { get; } = symbol;
        public bool IsByRef { get; } = isByRef;
        public bool IsInModifier { get; } = isInModifier;
    }

    private readonly struct GenericContext(ImmutableArray<ITypeSymbol> typeArguments)
    {
        public ImmutableArray<ITypeSymbol> TypeArguments { get; } = typeArguments;
    }

    private sealed class RoslynSignatureTypeProvider(Compilation compilation, IAssemblySymbol declaringAssembly)
        : ISignatureTypeProvider<DecodedType, GenericContext>
    {
        public DecodedType GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            var specialType = typeCode switch
            {
                PrimitiveTypeCode.Void => SpecialType.System_Void,
                PrimitiveTypeCode.Boolean => SpecialType.System_Boolean,
                PrimitiveTypeCode.Char => SpecialType.System_Char,
                PrimitiveTypeCode.SByte => SpecialType.System_SByte,
                PrimitiveTypeCode.Byte => SpecialType.System_Byte,
                PrimitiveTypeCode.Int16 => SpecialType.System_Int16,
                PrimitiveTypeCode.UInt16 => SpecialType.System_UInt16,
                PrimitiveTypeCode.Int32 => SpecialType.System_Int32,
                PrimitiveTypeCode.UInt32 => SpecialType.System_UInt32,
                PrimitiveTypeCode.Int64 => SpecialType.System_Int64,
                PrimitiveTypeCode.UInt64 => SpecialType.System_UInt64,
                PrimitiveTypeCode.Single => SpecialType.System_Single,
                PrimitiveTypeCode.Double => SpecialType.System_Double,
                PrimitiveTypeCode.String => SpecialType.System_String,
                PrimitiveTypeCode.TypedReference => SpecialType.System_TypedReference,
                PrimitiveTypeCode.IntPtr => SpecialType.System_IntPtr,
                PrimitiveTypeCode.UIntPtr => SpecialType.System_UIntPtr,
                PrimitiveTypeCode.Object => SpecialType.System_Object,
                _ => SpecialType.None
            };

            return specialType == SpecialType.None
                ? default
                : new DecodedType(compilation.GetSpecialType(specialType));
        }

        public DecodedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var nestedNames = new List<string>();
            var currentHandle = handle;
            TypeDefinition currentDef;

            while (true)
            {
                currentDef = reader.GetTypeDefinition(currentHandle);
                nestedNames.Add(reader.GetString(currentDef.Name));
                if (!currentDef.IsNested)
                    break;

                currentHandle = currentDef.GetDeclaringType();
            }

            nestedNames.Reverse();
            var ns = reader.GetString(currentDef.Namespace);
            var fullName = BuildFullMetadataName(ns, nestedNames);
            var symbol = declaringAssembly.GetTypeByMetadataName(fullName)
                         ?? compilation.GetTypeByMetadataName(fullName);
            return new DecodedType(symbol);
        }

        public DecodedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var nestedNames = new List<string>();
            var currentHandle = handle;
            TypeReference currentRef;
            EntityHandle scope;

            while (true)
            {
                currentRef = reader.GetTypeReference(currentHandle);
                nestedNames.Add(reader.GetString(currentRef.Name));
                scope = currentRef.ResolutionScope;
                if (scope.Kind != HandleKind.TypeReference)
                    break;

                currentHandle = (TypeReferenceHandle)scope;
            }

            nestedNames.Reverse();
            var ns = reader.GetString(currentRef.Namespace);
            var fullName = BuildFullMetadataName(ns, nestedNames);

            if (scope.Kind == HandleKind.AssemblyReference)
            {
                var asmRef = reader.GetAssemblyReference((AssemblyReferenceHandle)scope);
                var asmName = reader.GetString(asmRef.Name);

                if (string.Equals(compilation.Assembly.Name, asmName, StringComparison.Ordinal))
                {
                    var localMatch = compilation.Assembly.GetTypeByMetadataName(fullName);
                    if (localMatch != null)
                        return new DecodedType(localMatch);
                }

                foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
                {
                    if (!string.Equals(refAsm.Name, asmName, StringComparison.Ordinal))
                        continue;

                    var matched = refAsm.GetTypeByMetadataName(fullName);
                    if (matched != null)
                        return new DecodedType(matched);
                }
            }

            var resolved = compilation.GetTypeByMetadataName(fullName);
            if (resolved != null)
                return new DecodedType(resolved);

            foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                resolved = refAsm.GetTypeByMetadataName(fullName);
                if (resolved != null)
                    return new DecodedType(resolved);
            }

            return default;
        }

        public DecodedType GetTypeFromSpecification(MetadataReader reader, GenericContext genericContext,
            TypeSpecificationHandle handle, byte rawTypeKind)
        {
            return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }

        public DecodedType GetSZArrayType(DecodedType elementType)
        {
            return elementType.Symbol == null
                ? default
                : new DecodedType(compilation.CreateArrayTypeSymbol(elementType.Symbol, 1));
        }

        public DecodedType GetArrayType(DecodedType elementType, ArrayShape shape)
        {
            return elementType.Symbol == null
                ? default
                : new DecodedType(compilation.CreateArrayTypeSymbol(elementType.Symbol, shape.Rank));
        }

        public DecodedType GetPointerType(DecodedType elementType)
        {
            return elementType.Symbol == null
                ? default
                : new DecodedType(compilation.CreatePointerTypeSymbol(elementType.Symbol));
        }

        public DecodedType GetByReferenceType(DecodedType elementType)
        {
            return new DecodedType(elementType.Symbol, true, elementType.IsInModifier);
        }

        public DecodedType GetGenericInstantiation(DecodedType genericType, ImmutableArray<DecodedType> typeArguments)
        {
            if (genericType.Symbol is not INamedTypeSymbol named)
                return default;

            var rawArgs = new ITypeSymbol[typeArguments.Length];
            for (var i = 0; i < typeArguments.Length; i++)
            {
                if (typeArguments[i].Symbol == null)
                    return default;

                rawArgs[i] = typeArguments[i].Symbol!;
            }

            if (named.ContainingType == null)
                return named.Arity == rawArgs.Length
                    ? new DecodedType(named.Construct(rawArgs))
                    : default;

            // Handle nested generic types by constructing outer -> inner consuming each level's arity.
            var chain = new List<INamedTypeSymbol>();
            var cursor = named.OriginalDefinition;
            while (cursor != null)
            {
                chain.Add(cursor);
                cursor = cursor.ContainingType;
            }

            chain.Reverse();

            var argOffset = 0;
            INamedTypeSymbol? current = null;
            for (var i = 0; i < chain.Count; i++)
            {
                var step = chain[i];
                if (i == 0)
                    current = step;
                else
                {
                    INamedTypeSymbol? next = null;
                    foreach (var candidate in current!.GetTypeMembers(step.Name, step.Arity))
                        if (string.Equals(candidate.MetadataName, step.MetadataName, StringComparison.Ordinal))
                        {
                            next = candidate;
                            break;
                        }

                    if (next == null)
                        return default;

                    current = next;
                }

                if (current.Arity > 0)
                {
                    if (argOffset + current.Arity > rawArgs.Length)
                        return default;

                    var levelArgs = new ITypeSymbol[current.Arity];
                    Array.Copy(rawArgs, argOffset, levelArgs, 0, current.Arity);
                    current = current.Construct(levelArgs);
                    argOffset += current.Arity;
                }
            }

            return new DecodedType(current);
        }

        public DecodedType GetGenericTypeParameter(GenericContext genericContext, int index)
        {
            return index >= 0 && index < genericContext.TypeArguments.Length
                ? new DecodedType(genericContext.TypeArguments[index])
                : default;
        }

        public DecodedType GetGenericMethodParameter(GenericContext genericContext, int index)
        {
            return default;
        }

        public DecodedType GetModifiedType(DecodedType modifier, DecodedType unmodifiedType, bool isRequired)
        {
            var isInModifier = unmodifiedType.IsInModifier ||
                               (modifier.Symbol is INamedTypeSymbol named &&
                                string.Equals(HarmonySymbols.GetFullMetadataName(named),
                                    "System.Runtime.InteropServices.InAttribute", StringComparison.Ordinal));
            return new DecodedType(unmodifiedType.Symbol, unmodifiedType.IsByRef, isInModifier);
        }

        public DecodedType GetPinnedType(DecodedType elementType)
        {
            return elementType;
        }

        public DecodedType GetFunctionPointerType(MethodSignature<DecodedType> signature)
        {
            return default;
        }

        private static string BuildFullMetadataName(string ns, List<string> nestedNames)
        {
            var combined = string.Join("+", nestedNames);
            return ns.Length == 0 ? combined : ns + "." + combined;
        }
    }
}