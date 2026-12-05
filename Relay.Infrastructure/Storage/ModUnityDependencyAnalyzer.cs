using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

internal sealed record UnityDependencyScan(
    IReadOnlyList<ModDependencyDeclaration> Declarations,
    IReadOnlyList<string> Diagnostics,
    bool HasRecognizedLoaderMetadata);

internal static class ModUnityDependencyAnalyzer
{
    private sealed class AttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public bool IsSystemType(string type) => type == "System.Type";

        public string GetTypeFromDefinition(
            MetadataReader reader,
            TypeDefinitionHandle handle,
            byte rawTypeKind) => GetTypeName(reader, reader.GetTypeDefinition(handle));

        public string GetTypeFromReference(
            MetadataReader reader,
            TypeReferenceHandle handle,
            byte rawTypeKind) => GetTypeName(reader, reader.GetTypeReference(handle));

        public string GetTypeFromSerializedName(string name) => name;

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
    }

    private sealed record DecodedAttribute(
        string TypeName,
        IReadOnlyList<CustomAttributeTypedArgument<string>> Arguments,
        string RawDeclaration);

    private sealed record AssemblyReferenceInfo(string Name, Version Version);

    private static readonly AttributeTypeProvider TypeProvider = new();
    private static readonly Regex ExactSemanticVersionRegex = new(
        @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static UnityDependencyScan Analyze(
        MetadataReader metadata,
        string assemblyName,
        string assemblySource,
        IReadOnlySet<string> packageAssemblyNames,
        IReadOnlyList<ModPluginIdentity> pluginIdentities)
    {
        var declarations = new List<ModDependencyDeclaration>();
        var diagnostics = new List<string>();
        var references = ReadAssemblyReferences(metadata);
        var loader = references.Select(reference => ResolveLoader(reference.Name))
            .FirstOrDefault(name => name is not null);
        var bepInExMajorVersion = ReadBepInExMajorVersion(references);
        var melonPlugin = pluginIdentities.FirstOrDefault(plugin =>
            plugin.MetadataSource.Contains("MelonInfo", StringComparison.OrdinalIgnoreCase)
            || plugin.MetadataSource.Contains("MelonID", StringComparison.OrdinalIgnoreCase));
        var recognized = false;

        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            if (!TryDecode(metadata, handle, assemblySource, diagnostics, out var attribute))
                continue;
            recognized |= ParseAttribute(
                attribute,
                assemblySource,
                assemblyName,
                melonPlugin?.OriginalId,
                null,
                packageAssemblyNames,
                bepInExMajorVersion,
                declarations,
                diagnostics);
        }

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);
            var typeName = GetTypeName(metadata, type);
            var attributes = type.GetCustomAttributes()
                .Select(handle => TryDecode(metadata, handle, assemblySource, diagnostics, out var decoded)
                    ? decoded
                    : null)
                .Where(attribute => attribute is not null)
                .ToArray();
            var declaringModId = attributes
                .Where(attribute => IsBepInAttribute(attribute!.TypeName, "BepInPlugin"))
                .Select(attribute => GetStringArgument(attribute!, 0))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            foreach (var attribute in attributes)
            {
                if (attribute is null)
                    continue;
                recognized |= ParseAttribute(
                    attribute,
                    assemblySource,
                    assemblyName,
                    melonPlugin?.OriginalId,
                    declaringModId,
                    packageAssemblyNames,
                    bepInExMajorVersion,
                    declarations,
                    diagnostics,
                    typeName);
            }
        }

        if (recognized
            || loader is not null
            || pluginIdentities.Any(plugin =>
                plugin.MetadataSource.Contains("BepInPlugin", StringComparison.OrdinalIgnoreCase)
                || plugin.MetadataSource.Contains("MelonInfo", StringComparison.OrdinalIgnoreCase)
                || plugin.MetadataSource.Contains("MelonID", StringComparison.OrdinalIgnoreCase)))
        {
            recognized = true;
            AddAssemblyReferences(
                references,
                assemblyName,
                assemblySource,
                packageAssemblyNames,
                pluginIdentities,
                declarations,
                diagnostics);
        }

        return new UnityDependencyScan(declarations, diagnostics, recognized);
    }

    private static bool ParseAttribute(
        DecodedAttribute attribute,
        string assemblySource,
        string assemblyName,
        string? melonModId,
        string? bepInExModId,
        IReadOnlySet<string> packageAssemblyNames,
        int? bepInExMajorVersion,
        ICollection<ModDependencyDeclaration> declarations,
        ICollection<string> diagnostics,
        string? typeName = null)
    {
        var attributeType = attribute.TypeName;
        var source = typeName is null
            ? $"{assemblySource}#/{attributeType}"
            : $"{assemblySource}#/{typeName}/{attributeType}";

        if (IsBepInAttribute(attributeType, "BepInPlugin"))
            return true;

        if (IsBepInAttribute(attributeType, "BepInDependency"))
        {
            var target = GetStringArgument(attribute, 0);
            var second = GetArgument(attribute, 1);
            var isVersion = second?.Type == "String";
            var version = isVersion ? second?.Value as string : null;
            var flags = isVersion ? null : GetInt32(second?.Value);
            var isHard = flags is not null && (flags.Value & 1) != 0;
            var isSoft = flags is not null && (flags.Value & 2) != 0;
            var validFlags = isVersion || isHard != isSoft;
            var kind = isVersion || isHard || !isSoft
                ? ModDependencyKind.Required
                : ModDependencyKind.Optional;
            if (!validFlags)
                diagnostics.Add($"BepInDependency w {source} ma nieznane lub sprzeczne flagi zależności.");
            var constraintKind = !isVersion || string.IsNullOrWhiteSpace(version)
                ? ModDependencyVersionConstraintKind.Unknown
                : ClassifyBepInExVersionRequirement(bepInExMajorVersion, version);
            if (isVersion && string.IsNullOrWhiteSpace(version))
                diagnostics.Add($"BepInDependency w {source} nie zawiera ograniczenia wersji.");

            AddDeclaration(
                declarations,
                attribute,
                kind,
                ModDependencyTargetKind.Mod,
                target,
                source,
                bepInExModId,
                target,
                versionRequirement: version,
                versionConstraintKind: constraintKind,
                targetMustLoadBefore: true,
                confidenceOverride: validFlags && !string.IsNullOrWhiteSpace(target)
                    ? null
                    : ModIdentityConfidence.Unknown);
            return true;
        }

        if (IsBepInAttribute(attributeType, "BepInIncompatibility"))
        {
            var target = GetStringArgument(attribute, 0);
            AddDeclaration(declarations, attribute, ModDependencyKind.Incompatible,
                ModDependencyTargetKind.Mod, target, source, bepInExModId, target);
            return true;
        }

        if (IsBepInAttribute(attributeType, "BepInProcess"))
        {
            var process = GetStringArgument(attribute, 0);
            AddDeclaration(declarations, attribute, ModDependencyKind.GameProcess,
                ModDependencyTargetKind.Process, process, source, bepInExModId, targetValue: process);
            return true;
        }

        if (!IsMelonLoaderAttribute(attributeType))
            return false;

        if (IsAttribute(attributeType, "MelonInfo"))
            return true;
        if (IsAttribute(attributeType, "MelonID"))
            return true;
        if (IsAttribute(attributeType, "MelonAdditionalDependencies"))
        {
            AddMelonAssemblyDeclarations(attribute, source, melonModId, packageAssemblyNames,
                ModDependencyKind.Required, declarations);
            return true;
        }
        if (IsAttribute(attributeType, "MelonOptionalDependencies"))
        {
            AddMelonAssemblyDeclarations(attribute, source, melonModId, packageAssemblyNames,
                ModDependencyKind.Optional, declarations);
            return true;
        }
        if (IsAttribute(attributeType, "MelonIncompatibleAssemblies"))
        {
            AddMelonAssemblyDeclarations(attribute, source, melonModId, packageAssemblyNames,
                ModDependencyKind.Incompatible, declarations);
            return true;
        }
        if (IsAttribute(attributeType, "MelonPriority"))
        {
            var priority = GetArgument(attribute, 0)?.Value;
            AddDeclaration(declarations, attribute, ModDependencyKind.LoadPriority,
                ModDependencyTargetKind.Loader, "MelonLoader", source, melonModId,
                targetName: "MelonLoader",
                targetValue: ConvertValue(priority));
            return true;
        }
        if (IsAttribute(attributeType, "MelonGame"))
        {
            var developer = GetStringArgument(attribute, 0);
            var game = GetStringArgument(attribute, 1);
            AddDeclaration(declarations, attribute, ModDependencyKind.Game,
                ModDependencyTargetKind.Game, game, source, melonModId,
                targetNamespace: developer, targetName: game);
            return true;
        }
        if (IsAttribute(attributeType, "MelonGameVersion"))
        {
            var version = GetStringArgument(attribute, 0);
            AddDeclaration(declarations, attribute, ModDependencyKind.GameVersion,
                ModDependencyTargetKind.Game, null, source, melonModId,
                versionRequirement: version,
                versionConstraintKind: ModDependencyVersionConstraintKind.Unknown);
            return true;
        }
        if (IsAttribute(attributeType, "MelonPlatformDomain"))
        {
            var domain = GetEnumValue(attribute, 0);
            AddDeclaration(declarations, attribute, ModDependencyKind.Runtime,
                ModDependencyTargetKind.Runtime, domain, source, melonModId, targetValue: domain);
            return true;
        }
        if (IsAttribute(attributeType, "MelonPlatform"))
        {
            foreach (var platform in GetArrayValues(attribute, 0))
            {
                var name = GetEnumName(platform);
                AddDeclaration(declarations, attribute, ModDependencyKind.Platform,
                    ModDependencyTargetKind.Platform, name, source, melonModId, targetValue: name);
            }
            return true;
        }
        if (IsAttribute(attributeType, "VerifyLoaderVersion"))
        {
            var (version, isMinimum) = ReadMelonLoaderVersion(attribute);
            AddDeclaration(declarations, attribute, ModDependencyKind.LoaderVersion,
                ModDependencyTargetKind.Loader, "MelonLoader", source, melonModId,
                versionRequirement: version,
                versionConstraintKind: isMinimum
                    ? ModDependencyVersionConstraintKind.Minimum
                    : ModDependencyVersionConstraintKind.Exact,
                confidenceOverride: string.IsNullOrWhiteSpace(version)
                    ? ModIdentityConfidence.Unknown
                    : null);
            return true;
        }
        if (IsAttribute(attributeType, "VerifyLoaderBuild"))
        {
            var build = GetStringArgument(attribute, 0);
            if (string.IsNullOrWhiteSpace(build))
                diagnostics.Add($"VerifyLoaderBuild w {source} nie zawiera identyfikatora kompilacji.");
            AddDeclaration(declarations, attribute, ModDependencyKind.LoaderBuild,
                ModDependencyTargetKind.Loader, "MelonLoader", source, melonModId,
                targetName: "MelonLoader",
                targetValue: build,
                confidenceOverride: string.IsNullOrWhiteSpace(build)
                    ? ModIdentityConfidence.Unknown
                    : null);
            return true;
        }

        return false;
    }

    private static void AddMelonAssemblyDeclarations(
        DecodedAttribute attribute,
        string source,
        string? declaringModId,
        IReadOnlySet<string> packageAssemblyNames,
        ModDependencyKind kind,
        ICollection<ModDependencyDeclaration> declarations)
    {
        foreach (var argument in GetArrayValues(attribute, 0))
        {
            var assemblyName = ConvertValue(argument.Value);
            if (string.IsNullOrWhiteSpace(assemblyName))
                continue;

            AddDeclaration(
                declarations,
                attribute,
                kind,
                ModDependencyTargetKind.Assembly,
                assemblyName,
                source,
                declaringModId,
                targetName: assemblyName,
                isBundledInPackage: packageAssemblyNames.Contains(assemblyName));
        }
    }

    private static void AddAssemblyReferences(
        IReadOnlyList<AssemblyReferenceInfo> references,
        string assemblyName,
        string source,
        IReadOnlySet<string> packageAssemblyNames,
        IReadOnlyList<ModPluginIdentity> plugins,
        ICollection<ModDependencyDeclaration> declarations,
        ICollection<string> diagnostics)
    {
        var declaringModId = plugins.FirstOrDefault(plugin =>
            plugin.MetadataSource.Contains("BepInPlugin", StringComparison.OrdinalIgnoreCase)
            || plugin.MetadataSource.Contains("MelonInfo", StringComparison.OrdinalIgnoreCase)
            || plugin.MetadataSource.Contains("MelonID", StringComparison.OrdinalIgnoreCase))
            ?.OriginalId;
        var requiredLoaders = references
            .Select(reference => ResolveLoader(reference.Name))
            .Where(name => name is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var requiredLoader in requiredLoaders)
        {
            AddReferenceDeclaration(
                ModDependencyTargetKind.Loader,
                requiredLoader!,
                source,
                assemblyName,
                declaringModId,
                declarations);
        }

        var runtimes = references
            .Select(reference => ResolveRuntime(reference.Name))
            .Where(runtime => runtime is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var runtime in runtimes)
        {
            declarations.Add(new ModDependencyDeclaration
            {
                Kind = ModDependencyKind.Runtime,
                RawDeclaration = $"AssemblyReference({JsonSerializer.Serialize(runtime)})",
                DeclaringModId = declaringModId,
                TargetKind = ModDependencyTargetKind.Runtime,
                TargetValue = runtime,
                Source = $"{source}#/AssemblyReferences/{assemblyName}/{runtime}",
                Confidence = declaringModId is null
                    ? ModIdentityConfidence.Unknown
                    : ModIdentityConfidence.Inferred
            });
        }
        if (runtimes.Length > 1)
            diagnostics.Add($"Assembly {assemblyName} zawiera sprzeczne referencje runtime Mono/IL2CPP.");

        foreach (var reference in references)
        {
            if (packageAssemblyNames.Contains(reference.Name)
                || IsKnownPlatformAssembly(reference.Name)
                || ResolveLoader(reference.Name) is not null
                || IsRuntimeAssembly(reference.Name))
                continue;

            AddReferenceDeclaration(
                ModDependencyTargetKind.Library,
                reference.Name,
                source,
                assemblyName,
                declaringModId,
                declarations);
        }
    }

    private static void AddReferenceDeclaration(
        ModDependencyTargetKind targetKind,
        string target,
        string source,
        string assemblyName,
        string? declaringModId,
        ICollection<ModDependencyDeclaration> declarations)
    {
        var raw = $"AssemblyReference({JsonSerializer.Serialize(target)})";
        declarations.Add(new ModDependencyDeclaration
        {
            Kind = ModDependencyKind.Required,
            RawDeclaration = raw,
            DeclaringModId = declaringModId,
            TargetKind = targetKind,
            TargetModId = targetKind == ModDependencyTargetKind.Mod ? target : null,
            TargetName = targetKind == ModDependencyTargetKind.Library ? target : null,
            TargetValue = targetKind == ModDependencyTargetKind.Loader ? target : null,
            Source = $"{source}#/AssemblyReferences/{assemblyName}/{target}",
            Confidence = ModIdentityConfidence.Inferred
        });
    }

    private static void AddDeclaration(
        ICollection<ModDependencyDeclaration> declarations,
        DecodedAttribute attribute,
        ModDependencyKind kind,
        ModDependencyTargetKind targetKind,
        string? target,
        string source,
        string? declaringModId,
        string? selfReferenceId = null,
        string? targetNamespace = null,
        string? targetName = null,
        string? versionRequirement = null,
        ModDependencyVersionConstraintKind versionConstraintKind =
            ModDependencyVersionConstraintKind.Unknown,
        string? targetValue = null,
        bool isBundledInPackage = false,
        bool targetMustLoadBefore = false,
        ModIdentityConfidence? confidenceOverride = null)
    {
        var knownTarget = !string.IsNullOrWhiteSpace(target)
            || !string.IsNullOrWhiteSpace(targetValue)
        || !string.IsNullOrWhiteSpace(versionRequirement)
        || !string.IsNullOrWhiteSpace(targetName)
        || !string.IsNullOrWhiteSpace(targetNamespace);
        declarations.Add(new ModDependencyDeclaration
        {
            Kind = kind,
            RawDeclaration = attribute.RawDeclaration,
            DeclaringModId = declaringModId,
            TargetKind = targetKind,
            TargetModId = targetKind == ModDependencyTargetKind.Mod ? target : null,
            TargetName = targetName ?? (targetKind is ModDependencyTargetKind.Assembly
                or ModDependencyTargetKind.Library
                ? target
                : null),
            TargetNamespace = targetNamespace,
            TargetValue = targetValue ?? (targetKind == ModDependencyTargetKind.Loader ? target : null),
            VersionRequirement = versionRequirement,
            VersionConstraintKind = versionConstraintKind,
            Source = source,
            Confidence = confidenceOverride
                ?? (knownTarget && declaringModId is not null
                    ? ModIdentityConfidence.Confirmed
                    : ModIdentityConfidence.Unknown),
            TargetMustLoadBefore = targetMustLoadBefore,
            IsSelfReference = declaringModId is not null
                && selfReferenceId is not null
                && declaringModId.Equals(selfReferenceId, StringComparison.OrdinalIgnoreCase),
            IsBundledInPackage = isBundledInPackage
        });
    }

    private static bool TryDecode(
        MetadataReader metadata,
        CustomAttributeHandle handle,
        string source,
        ICollection<string> diagnostics,
        out DecodedAttribute decoded)
    {
        var attribute = metadata.GetCustomAttribute(handle);
        var typeName = GetAttributeTypeName(metadata, attribute.Constructor);
        if (typeName is null)
        {
            decoded = null!;
            return false;
        }

        try
        {
            var value = attribute.DecodeValue(TypeProvider);
            var arguments = value.FixedArguments;
            decoded = new DecodedAttribute(
                typeName,
                arguments,
                $"{typeName}({string.Join(", ", arguments.Select(FormatArgument))})");
            return true;
        }
        catch (Exception exception) when (
            exception is BadImageFormatException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            if (IsUnityDependencyAttribute(typeName))
                diagnostics.Add($"Nie można odczytać deklaracji {typeName} w {source}: {exception.Message}");
            decoded = null!;
            return false;
        }
    }

    private static IReadOnlyList<AssemblyReferenceInfo> ReadAssemblyReferences(MetadataReader metadata) =>
        metadata.AssemblyReferences
            .Select(handle => metadata.GetAssemblyReference(handle))
            .Select(reference => new AssemblyReferenceInfo(
                metadata.GetString(reference.Name),
                reference.Version))
            .ToArray();

    private static int? ReadBepInExMajorVersion(IReadOnlyList<AssemblyReferenceInfo> references)
    {
        var versions = references
            .Where(reference => reference.Name.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase))
            .Select(reference => reference.Version.Major)
            .Where(major => major is 5 or 6)
            .Distinct()
            .ToArray();
        return versions.Length == 1 ? versions[0] : null;
    }

    private static string? ResolveLoader(string assemblyName)
    {
        if (assemblyName.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase))
            return "BepInEx";
        if (assemblyName.StartsWith("MelonLoader", StringComparison.OrdinalIgnoreCase))
            return "MelonLoader";
        return null;
    }

    private static string? ResolveRuntime(string assemblyName)
    {
        if (assemblyName.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Contains("IL2CPP", StringComparison.OrdinalIgnoreCase))
            return "IL2CPP";
        if (assemblyName.Equals("BepInEx.Unity.Mono", StringComparison.OrdinalIgnoreCase))
            return "Mono";
        return null;
    }

    private static bool IsKnownPlatformAssembly(string name) =>
        name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
        || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
        || name.Equals("UnityScript", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Unity", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Il2CppSystem", StringComparison.OrdinalIgnoreCase);

    private static bool IsRuntimeAssembly(string name) =>
        name.StartsWith("Il2CppInterop.", StringComparison.OrdinalIgnoreCase)
        || name.Equals("UnhollowerBaseLib", StringComparison.OrdinalIgnoreCase);

    internal static ModDependencyVersionConstraintKind ClassifyBepInExVersionRequirement(
        int? majorVersion,
        string value)
    {
        if (majorVersion == 5)
            return ModDependencyVersionConstraintKind.Minimum;
        if (majorVersion != 6)
            return ModDependencyVersionConstraintKind.Unknown;
        var trimmed = value.Trim();
        return Version.TryParse(trimmed, out _) || ExactSemanticVersionRegex.IsMatch(trimmed)
            ? ModDependencyVersionConstraintKind.Exact
            : ModDependencyVersionConstraintKind.Range;
    }

    private static (string? Version, bool IsMinimum) ReadMelonLoaderVersion(DecodedAttribute attribute)
    {
        var arguments = attribute.Arguments;
        if (arguments.Count == 0)
            return (null, false);

        if (arguments[0].Value is string version)
            return (version, arguments.Count > 1 && arguments[^1].Value is true);

        if (GetInt32(arguments[0].Value) is not { } major
            || arguments.Count < 3
            || GetInt32(arguments[1].Value) is not { } minor
            || GetInt32(arguments[2].Value) is not { } patch)
            return (null, false);

        var revision = arguments.Count > 3
            && arguments[3].Type == "Int32"
            && GetInt32(arguments[3].Value) is { } value
            ? value
            : (int?)null;
        var minimum = arguments[^1].Value is true;
        var versionText = revision is null
            ? $"{major}.{minor}.{patch}"
            : $"{major}.{minor}.{patch}.{revision}";
        return (versionText, minimum);
    }

    private static string? GetEnumValue(
        DecodedAttribute attribute,
        int index)
    {
        var argument = GetArgument(attribute, index);
        if (argument is null)
            return null;
        return GetEnumName(argument.Value);
    }

    private static string? GetEnumName(CustomAttributeTypedArgument<string> argument)
    {
        var rawValue = GetInt32(argument.Value);
        if (rawValue is null)
            return ConvertValue(argument.Value);
        var type = argument.Type;
        if (type.Contains("CompatibleDomains", StringComparison.Ordinal))
        {
            return rawValue.Value switch
            {
                0 => "UNIVERSAL",
                1 => "MONO",
                2 => "IL2CPP",
                _ => rawValue.Value.ToString(CultureInfo.InvariantCulture)
            };
        }
        if (type.Contains("CompatiblePlatforms", StringComparison.Ordinal))
        {
            return rawValue.Value switch
            {
                0 => "UNIVERSAL",
                1 => "WINDOWS_X86",
                2 => "WINDOWS_X64",
                3 => "ANDROID",
                4 => "LINUX",
                5 => "MAC",
                _ => rawValue.Value.ToString(CultureInfo.InvariantCulture)
            };
        }
        return rawValue.Value.ToString(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<CustomAttributeTypedArgument<string>> GetArrayValues(
        DecodedAttribute attribute,
        int index)
    {
        var value = GetArgument(attribute, index)?.Value;
        return value is ImmutableArray<CustomAttributeTypedArgument<string>> values
            ? values
            : [];
    }

    private static CustomAttributeTypedArgument<string>? GetArgument(
        DecodedAttribute attribute,
        int index) =>
        index >= 0 && index < attribute.Arguments.Count
            ? attribute.Arguments[index]
            : null;

    private static string? GetStringArgument(DecodedAttribute attribute, int index) =>
        GetArgument(attribute, index)?.Value as string;

    private static int? GetInt32(object? value)
    {
        try
        {
            return value is null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    private static string FormatArgument(CustomAttributeTypedArgument<string> argument)
    {
        if (argument.Value is ImmutableArray<CustomAttributeTypedArgument<string>> values)
            return "[" + string.Join(", ", values.Select(FormatArgument)) + "]";
        var formattedValue = argument.Value switch
        {
            string value => JsonSerializer.Serialize(value),
            null => "null",
            _ => Convert.ToString(argument.Value, CultureInfo.InvariantCulture) ?? string.Empty
        };
        return argument.Type.Contains('.')
            ? $"{argument.Type}:{formattedValue}"
            : formattedValue;
    }

    private static string? ConvertValue(object? value) =>
        value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);

    private static bool IsUnityDependencyAttribute(string fullName) =>
        IsBepInAttribute(fullName, "BepInPlugin")
        || IsBepInAttribute(fullName, "BepInDependency")
        || IsBepInAttribute(fullName, "BepInIncompatibility")
        || IsBepInAttribute(fullName, "BepInProcess")
        || IsMelonLoaderAttribute(fullName);

    private static bool IsBepInAttribute(string fullName, string shortName) =>
        fullName.StartsWith("BepInEx.", StringComparison.Ordinal)
        && IsAttribute(fullName, shortName);

    private static bool IsMelonLoaderAttribute(string fullName) =>
        fullName.StartsWith("MelonLoader.", StringComparison.Ordinal);

    private static bool IsAttribute(string fullName, string shortName) =>
        fullName.Equals($"MelonLoader.{shortName}", StringComparison.Ordinal)
        || fullName.Equals($"MelonLoader.{shortName}Attribute", StringComparison.Ordinal)
        || fullName.Equals($"BepInEx.{shortName}", StringComparison.Ordinal)
        || fullName.Equals($"BepInEx.{shortName}Attribute", StringComparison.Ordinal);

    private static string? GetAttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        var typeHandle = constructor.Kind switch
        {
            HandleKind.MethodDefinition =>
                metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            HandleKind.MemberReference =>
                metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            _ => default
        };
        if (typeHandle.IsNil)
            return null;

        return typeHandle.Kind switch
        {
            HandleKind.TypeReference =>
                GetTypeName(metadata, metadata.GetTypeReference((TypeReferenceHandle)typeHandle)),
            HandleKind.TypeDefinition =>
                GetTypeName(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)typeHandle)),
            _ => null
        };
    }

    private static string GetTypeName(MetadataReader metadata, TypeDefinition type) =>
        JoinTypeName(metadata.GetString(type.Namespace), metadata.GetString(type.Name));

    private static string GetTypeName(MetadataReader metadata, TypeReference type) =>
        JoinTypeName(metadata.GetString(type.Namespace), metadata.GetString(type.Name));

    private static string JoinTypeName(string ns, string name) =>
        string.IsNullOrEmpty(ns) ? name : ns + "." + name;
}
