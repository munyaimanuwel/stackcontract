using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace StackContract.Options;

public sealed record OptionsExtractionResult(
    IReadOnlyList<string> Keys,
    IReadOnlyList<string> MissingTypes,
    IReadOnlyList<string> Warnings);

public static class OptionsKeyExtractor
{
    private const int MaxDepth = 8;

    private static readonly HashSet<string> KnownScalarTypes = new(StringComparer.Ordinal)
    {
        "System.Boolean",
        "System.Byte",
        "System.SByte",
        "System.Int16",
        "System.UInt16",
        "System.Int32",
        "System.UInt32",
        "System.Int64",
        "System.UInt64",
        "System.Single",
        "System.Double",
        "System.Char",
        "System.String",
        "System.Decimal",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Guid",
        "System.TimeSpan",
        "System.Uri",
        "System.Version",
        "System.Half",
        "System.Int128",
        "System.UInt128",
        "System.Net.IPAddress"
    };

    private static readonly HashSet<string> KnownCollectionTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.IEnumerable",
        "System.Collections.ICollection",
        "System.Collections.IList",
        "System.Collections.IDictionary",
        "System.Collections.ArrayList",
        "System.Collections.Hashtable",
        "System.Collections.Queue",
        "System.Collections.Stack",
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.ICollection`1",
        "System.Collections.Generic.IList`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.ISet`1",
        "System.Collections.Generic.IReadOnlySet`1",
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.SortedSet`1",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedList`2",
        "System.Collections.Generic.LinkedList`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Concurrent.ConcurrentDictionary`2",
        "System.Collections.Concurrent.ConcurrentBag`1",
        "System.Collections.Concurrent.ConcurrentQueue`1",
        "System.Collections.Concurrent.ConcurrentStack`1",
        "System.Collections.ObjectModel.Collection`1",
        "System.Collections.ObjectModel.ReadOnlyCollection`1",
        "System.Collections.ObjectModel.ObservableCollection`1",
        "System.Collections.ObjectModel.ReadOnlyDictionary`2",
        "System.Collections.Immutable.ImmutableArray`1",
        "System.Collections.Immutable.ImmutableList`1",
        "System.Collections.Immutable.ImmutableHashSet`1",
        "System.Collections.Immutable.ImmutableSortedSet`1",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableSortedDictionary`2",
        "System.Collections.Immutable.IImmutableList`1",
        "System.Collections.Immutable.IImmutableSet`1",
        "System.Collections.Immutable.IImmutableDictionary`2",
        "System.Collections.Frozen.FrozenSet`1",
        "System.Collections.Frozen.FrozenDictionary`2",
        "System.Collections.Specialized.NameValueCollection",
        "System.Collections.Specialized.StringCollection",
        "System.Collections.Specialized.StringDictionary"
    };

    /// <summary>
    /// Derives configuration keys from Options-style POCOs using pure metadata inspection
    /// (<see cref="PEReader"/> + <see cref="MetadataReader"/>), using the same
    /// <c>Section__Property</c> convention as Microsoft.Extensions.Configuration.
    /// </summary>
    public static IReadOnlyList<string> ExtractFromAssembly(string assemblyPath, IEnumerable<string>? typeNames = null) =>
        ExtractFromAssemblyDetailed(assemblyPath, typeNames).Keys;

    /// <summary>
    /// Derives configuration keys from Options-style POCOs and also reports any explicitly
    /// requested type names that could not be found in the target assembly.
    /// </summary>
    public static OptionsExtractionResult ExtractFromAssemblyDetailed(string assemblyPath, IEnumerable<string>? typeNames = null)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath))
            throw new FileNotFoundException("Assembly path cannot be empty.", assemblyPath);

        var fullPath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Assembly not found: {assemblyPath}", fullPath);

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
            throw new BadImageFormatException($"File does not contain .NET metadata: {assemblyPath}");

        var reader = peReader.GetMetadataReader();

        var named = typeNames?
            .Select(n => n?.Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .ToList() ?? new List<string>();

        var targetTypes = new List<TypeDefinitionHandle>();
        var missingTypes = new List<string>();

        if (named.Count > 0)
        {
            var byFullName = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
            foreach (var handle in reader.TypeDefinitions)
            {
                var td = reader.GetTypeDefinition(handle);
                if (reader.GetString(td.Name) == "<Module>") continue;
                byFullName[GetFullName(reader, td)] = handle;
            }

            var missingSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var requested in named)
            {
                if (byFullName.TryGetValue(requested, out var handle))
                {
                    targetTypes.Add(handle);
                }
                else if (missingSeen.Add(requested))
                {
                    missingTypes.Add(requested);
                }
            }
        }
        else
        {
            foreach (var handle in reader.TypeDefinitions)
            {
                var td = reader.GetTypeDefinition(handle);
                if (IsExported(reader, td) && IsConcreteClass(reader, td) && LooksLikeOptions(reader, td))
                    targetTypes.Add(handle);
            }
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<TypeDefinitionHandle>();
        var warnings = new List<string>();
        var warningSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typeHandle in targetTypes)
            Collect(reader, typeHandle, prefix: null, keys, seen, warnings, warningSeen, depth: 0);

        return new OptionsExtractionResult(
            keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            missingTypes,
            warnings);
    }

    private static void Collect(
        MetadataReader reader,
        TypeDefinitionHandle typeHandle,
        string? prefix,
        HashSet<string> keys,
        HashSet<TypeDefinitionHandle> seen,
        List<string> warnings,
        HashSet<string> warningSeen,
        int depth)
    {
        if (depth > MaxDepth || !seen.Add(typeHandle)) return;

        try
        {
            var typeDef = reader.GetTypeDefinition(typeHandle);
            var section = prefix is null
                ? StripOptionsSuffix(reader.GetString(typeDef.Name))
                : prefix;

            var visitedProps = new HashSet<string>(StringComparer.Ordinal);
            var inheritanceGuard = new HashSet<TypeDefinitionHandle>();

            var currentHandle = typeHandle;
            while (!currentHandle.IsNil && inheritanceGuard.Add(currentHandle))
            {
                var currentDef = reader.GetTypeDefinition(currentHandle);
                foreach (var propHandle in currentDef.GetProperties())
                {
                    var propDef = reader.GetPropertyDefinition(propHandle);
                    var accessors = propDef.GetAccessors();
                    if (accessors.Getter.IsNil) continue;

                    var getter = reader.GetMethodDefinition(accessors.Getter);
                    if ((getter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public)
                        continue;
                    if ((getter.Attributes & MethodAttributes.Static) != 0)
                        continue;

                    var getterSig = getter.DecodeSignature(TypeSignatureProvider.Instance, genericContext: 0);
                    if (getterSig.ParameterTypes.Length > 0)
                        continue;

                    var propName = reader.GetString(propDef.Name);
                    if (!visitedProps.Add(propName)) continue;

                    var propType = getterSig.ReturnType;
                    switch (propType.Kind)
                    {
                        case TypeKind.Scalar:
                            if (HasEffectivePublicSetter(reader, currentDef, propName, getter, accessors))
                                keys.Add(Section(section, propName));
                            break;

                        case TypeKind.Collection:
                            keys.Add(Section(section, propName));
                            break;

                        case TypeKind.SameAssemblyType:
                            if (!propType.DefinitionHandle.IsNil && IsBindableComplexType(reader, propType.DefinitionHandle))
                                Collect(reader, propType.DefinitionHandle, Section(section, propName), keys, seen, warnings, warningSeen, depth + 1);
                            break;

                        case TypeKind.Other:
                            if (!string.IsNullOrEmpty(propType.FullName) &&
                                !IsFrameworkDelegate(propType.FullName) &&
                                HasEffectivePublicSetter(reader, currentDef, propName, getter, accessors))
                            {
                                var msg = $"Property '{Section(section, propName)}' uses external type '{propType.FullName}' and could not be reflected from this assembly.";
                                if (warningSeen.Add(msg))
                                    warnings.Add(msg);
                            }
                            break;
                    }
                }

                currentHandle = GetSameAssemblyBaseType(reader, currentDef);
            }
        }
        finally
        {
            seen.Remove(typeHandle);
        }
    }

    /// <summary>Delegates are set in code, never bound from configuration.</summary>
    private static bool IsFrameworkDelegate(string fullName) =>
        fullName.Split('`')[0] is "System.Func" or "System.Action" or "System.Predicate" or "System.EventHandler";

    private static bool HasEffectivePublicSetter(
        MetadataReader reader,
        TypeDefinition declaringType,
        string propName,
        MethodDefinition getter,
        PropertyAccessors accessors)
    {
        if (HasPublicSetter(reader, accessors))
            return true;

        var isOverride = (getter.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) == MethodAttributes.Virtual;
        if (!isOverride) return false;

        var guard = new HashSet<TypeDefinitionHandle>();
        var baseHandle = GetSameAssemblyBaseType(reader, declaringType);
        while (!baseHandle.IsNil && guard.Add(baseHandle))
        {
            var baseDef = reader.GetTypeDefinition(baseHandle);
            foreach (var propHandle in baseDef.GetProperties())
            {
                var propDef = reader.GetPropertyDefinition(propHandle);
                if (!string.Equals(reader.GetString(propDef.Name), propName, StringComparison.Ordinal))
                    continue;
                if (HasPublicSetter(reader, propDef.GetAccessors()))
                    return true;
            }
            baseHandle = GetSameAssemblyBaseType(reader, baseDef);
        }

        return false;
    }

    private static bool HasPublicSetter(MetadataReader reader, PropertyAccessors accessors)
    {
        if (accessors.Setter.IsNil) return false;
        var setter = reader.GetMethodDefinition(accessors.Setter);
        return (setter.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
    }

    private static bool IsExported(MetadataReader reader, TypeDefinition typeDef)
    {
        var visibility = typeDef.Attributes & TypeAttributes.VisibilityMask;
        if (visibility == TypeAttributes.Public)
            return true;

        if (visibility == TypeAttributes.NestedPublic)
        {
            var declaring = typeDef.GetDeclaringType();
            return !declaring.IsNil && IsExported(reader, reader.GetTypeDefinition(declaring));
        }

        return false;
    }

    private static bool IsConcreteClass(MetadataReader reader, TypeDefinition typeDef)
    {
        if ((typeDef.Attributes & TypeAttributes.ClassSemanticsMask) != TypeAttributes.Class)
            return false;
        if ((typeDef.Attributes & TypeAttributes.Abstract) != 0)
            return false;
        if (reader.GetString(typeDef.Name) == "<Module>")
            return false;

        var baseName = GetBaseTypeFullName(reader, typeDef);
        return baseName is not ("System.ValueType" or "System.Enum" or "System.Delegate" or "System.MulticastDelegate");
    }

    private static bool IsBindableComplexType(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var td = reader.GetTypeDefinition(handle);
        if ((td.Attributes & TypeAttributes.ClassSemanticsMask) != TypeAttributes.Class)
            return false;
        if ((td.Attributes & TypeAttributes.Abstract) != 0)
            return false;

        var baseName = GetBaseTypeFullName(reader, td);
        return baseName is not ("System.Enum" or "System.Delegate" or "System.MulticastDelegate");
    }

    private static bool IsEnum(MetadataReader reader, TypeDefinition typeDef) =>
        string.Equals(GetBaseTypeFullName(reader, typeDef), "System.Enum", StringComparison.Ordinal);

    private static bool LooksLikeOptions(MetadataReader reader, TypeDefinition typeDef)
    {
        var name = reader.GetString(typeDef.Name);
        if (name.EndsWith("Options", StringComparison.Ordinal))
            return true;

        foreach (var attrHandle in typeDef.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(attrHandle);
            var attrName = GetAttributeTypeName(reader, attr);
            if (attrName is not null && attrName.Contains("Options", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string? GetAttributeTypeName(MetadataReader reader, CustomAttribute attr)
    {
        var ctor = attr.Constructor;
        if (ctor.Kind == HandleKind.MethodDefinition)
        {
            var methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)ctor);
            var declaringType = methodDef.GetDeclaringType();
            return declaringType.IsNil ? null : reader.GetString(reader.GetTypeDefinition(declaringType).Name);
        }

        if (ctor.Kind == HandleKind.MemberReference)
        {
            var memberRef = reader.GetMemberReference((MemberReferenceHandle)ctor);
            var parent = memberRef.Parent;
            if (parent.Kind == HandleKind.TypeReference)
                return reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name);
            if (parent.Kind == HandleKind.TypeDefinition)
                return reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)parent).Name);
            if (parent.Kind == HandleKind.TypeSpecification)
            {
                var decoded = reader.GetTypeSpecification((TypeSpecificationHandle)parent)
                    .DecodeSignature(TypeSignatureProvider.Instance, genericContext: 0);
                return decoded.ShortName;
            }
        }

        return null;
    }

    private static TypeDefinitionHandle GetSameAssemblyBaseType(MetadataReader reader, TypeDefinition typeDef)
    {
        var baseHandle = typeDef.BaseType;
        if (baseHandle.IsNil) return default;
        if (baseHandle.Kind == HandleKind.TypeDefinition)
            return (TypeDefinitionHandle)baseHandle;
        if (baseHandle.Kind == HandleKind.TypeSpecification)
        {
            var decoded = reader.GetTypeSpecification((TypeSpecificationHandle)baseHandle)
                .DecodeSignature(TypeSignatureProvider.Instance, genericContext: 0);
            if (decoded.Kind == TypeKind.SameAssemblyType)
                return decoded.DefinitionHandle;
        }

        return default;
    }

    private static string? GetBaseTypeFullName(MetadataReader reader, TypeDefinition typeDef)
    {
        var baseHandle = typeDef.BaseType;
        if (baseHandle.IsNil) return null;
        return baseHandle.Kind switch
        {
            HandleKind.TypeReference => GetFullName(reader, reader.GetTypeReference((TypeReferenceHandle)baseHandle)),
            HandleKind.TypeDefinition => GetFullName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)baseHandle)),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)baseHandle)
                .DecodeSignature(TypeSignatureProvider.Instance, genericContext: 0).FullName,
            _ => null
        };
    }

    private static string GetFullName(MetadataReader reader, TypeDefinition typeDef)
    {
        var name = reader.GetString(typeDef.Name);
        var declaring = typeDef.GetDeclaringType();
        if (!declaring.IsNil)
            return GetFullName(reader, reader.GetTypeDefinition(declaring)) + "+" + name;

        var ns = reader.GetString(typeDef.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static string GetFullName(MetadataReader reader, TypeReference typeRef)
    {
        var name = reader.GetString(typeRef.Name);
        if (typeRef.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var parent = reader.GetTypeReference((TypeReferenceHandle)typeRef.ResolutionScope);
            return GetFullName(reader, parent) + "+" + name;
        }

        var ns = reader.GetString(typeRef.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static bool IsSameAssemblyCollection(MetadataReader reader, TypeDefinitionHandle handle, int depth = 0)
    {
        if (depth > MaxDepth) return false;

        var td = reader.GetTypeDefinition(handle);
        foreach (var implHandle in td.GetInterfaceImplementations())
        {
            var impl = reader.GetInterfaceImplementation(implHandle);
            if (IsCollectionEntityHandle(reader, impl.Interface, depth + 1))
                return true;
        }

        if (!td.BaseType.IsNil && IsCollectionEntityHandle(reader, td.BaseType, depth + 1))
            return true;

        return false;
    }

    private static bool IsCollectionEntityHandle(MetadataReader reader, EntityHandle entity, int depth)
    {
        if (entity.IsNil || depth > MaxDepth) return false;

        if (entity.Kind == HandleKind.TypeReference)
        {
            var fullName = GetFullName(reader, reader.GetTypeReference((TypeReferenceHandle)entity));
            return KnownCollectionTypes.Contains(fullName);
        }

        if (entity.Kind == HandleKind.TypeSpecification)
        {
            var decoded = reader.GetTypeSpecification((TypeSpecificationHandle)entity)
                .DecodeSignature(TypeSignatureProvider.Instance, genericContext: 0);
            return decoded.Kind == TypeKind.Collection;
        }

        if (entity.Kind == HandleKind.TypeDefinition)
            return IsSameAssemblyCollection(reader, (TypeDefinitionHandle)entity, depth);

        return false;
    }

    private static string Section(string section, string property) =>
        string.IsNullOrEmpty(section) ? property : section + "__" + property;

    private static string StripOptionsSuffix(string typeName) =>
        typeName.Length > "Options".Length && typeName.EndsWith("Options", StringComparison.Ordinal)
            ? typeName[..^"Options".Length]
            : typeName;

    private enum TypeKind
    {
        Scalar,
        Collection,
        SameAssemblyType,
        Other
    }

    private sealed record TypeInfo(
        TypeKind Kind,
        string? FullName = null,
        string? ShortName = null,
        TypeDefinitionHandle DefinitionHandle = default,
        bool IsNullableWrapper = false);

    private sealed class TypeSignatureProvider : ISignatureTypeProvider<TypeInfo, int>
    {
        public static readonly TypeSignatureProvider Instance = new();

        public TypeInfo GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Boolean or
            PrimitiveTypeCode.Byte or
            PrimitiveTypeCode.SByte or
            PrimitiveTypeCode.Int16 or
            PrimitiveTypeCode.UInt16 or
            PrimitiveTypeCode.Int32 or
            PrimitiveTypeCode.UInt32 or
            PrimitiveTypeCode.Int64 or
            PrimitiveTypeCode.UInt64 or
            PrimitiveTypeCode.Single or
            PrimitiveTypeCode.Double or
            PrimitiveTypeCode.Char or
            PrimitiveTypeCode.String => new TypeInfo(TypeKind.Scalar),
            _ => new TypeInfo(TypeKind.Other)
        };

        public TypeInfo GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var td = reader.GetTypeDefinition(handle);
            var shortName = reader.GetString(td.Name);
            var fullName = GetFullName(reader, td);

            if (IsEnum(reader, td) || KnownScalarTypes.Contains(fullName))
                return new TypeInfo(TypeKind.Scalar, fullName, shortName, handle);

            if (KnownCollectionTypes.Contains(fullName) || IsSameAssemblyCollection(reader, handle))
                return new TypeInfo(TypeKind.Collection, fullName, shortName, handle);

            return new TypeInfo(TypeKind.SameAssemblyType, fullName, shortName, handle);
        }

        public TypeInfo GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            var shortName = reader.GetString(tr.Name);
            var fullName = GetFullName(reader, tr);

            if (string.Equals(fullName, "System.Nullable`1", StringComparison.Ordinal))
                return new TypeInfo(TypeKind.Other, fullName, shortName, IsNullableWrapper: true);

            if (KnownScalarTypes.Contains(fullName))
                return new TypeInfo(TypeKind.Scalar, fullName, shortName);

            if (KnownCollectionTypes.Contains(fullName))
                return new TypeInfo(TypeKind.Collection, fullName, shortName);

            // Metadata does not say whether an external value type is an enum, but in options it almost always is.
            if (rawTypeKind == (byte)SignatureTypeKind.ValueType)
                return new TypeInfo(TypeKind.Scalar, fullName, shortName);

            return new TypeInfo(TypeKind.Other, fullName, shortName);
        }

        public TypeInfo GetSZArrayType(TypeInfo elementType) => new(TypeKind.Collection);

        public TypeInfo GetArrayType(TypeInfo elementType, ArrayShape shape) => new(TypeKind.Collection);

        public TypeInfo GetGenericInstantiation(TypeInfo genericType, ImmutableArray<TypeInfo> typeArguments)
        {
            if (genericType.IsNullableWrapper && typeArguments.Length == 1)
                return typeArguments[0];

            return genericType;
        }

        public TypeInfo GetByReferenceType(TypeInfo elementType) => new(TypeKind.Other);

        public TypeInfo GetPointerType(TypeInfo elementType) => new(TypeKind.Other);

        public TypeInfo GetFunctionPointerType(MethodSignature<TypeInfo> signature) => new(TypeKind.Other);

        public TypeInfo GetGenericMethodParameter(int genericContext, int index) => new(TypeKind.Other);

        public TypeInfo GetGenericTypeParameter(int genericContext, int index) => new(TypeKind.Other);

        public TypeInfo GetModifiedType(TypeInfo modifier, TypeInfo unmodifiedType, bool isRequired) => unmodifiedType;

        public TypeInfo GetPinnedType(TypeInfo elementType) => elementType;

        public TypeInfo GetTypeFromSpecification(MetadataReader reader, int genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
