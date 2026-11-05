using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using PostFree.Plugins;

namespace PostFree.Core.Plugins;

/// <summary>The install verdict, and what would fail later anyway. <see cref="PluginInspection.Errors"/> is what stops an install, the same as
/// <see cref="PluginCatalog.InstallAsync"/> for a fresh install. A plugin in place of the same version is a question about one machine, so it isn't here.</summary>
public sealed record PluginAuditResult(PluginInspection Inspection, IReadOnlyList<string> Warnings);

/// <summary>Reads a package the way the installer does, then looks into its assemblies as metadata. No plugin code is loaded or run,
/// so this suits a CI job and an untrusted package alike. Warnings come from what the load context and the activation would do.</summary>
public static class PluginAudit
{
    /// <summary>What <see cref="Warnings"/> cannot promise, so that a clean report isn't read as more than it is.</summary>
    public const string RegistrationLimit = "Registration can't be proved without running plugin code. This looks for each declared id in the code's text; the Extensions window reports what an activation really left unregistered.";

    const string AvaloniaResources = "!AvaloniaResources";

    static readonly AssemblyName Contract = typeof(IPlugin).Assembly.GetName();
    static readonly Lazy<HashSet<string>> HostAssemblies = new(ReadHostAssemblies);

    public static Task<PluginAuditResult> RunAsync(string packagePath, PluginPackageLimits? limits = null, CancellationToken ct = default) => Task.Run(() =>
    {
        var caps = limits ?? new();
        try
        {
            using var zip = PluginPackage.Open(packagePath, caps, out var problem);
            if (zip is null) return new PluginAuditResult(PluginPackage.Failed(problem!), []);
            var inspection = PluginPackage.Inspect(zip, caps);
            if (inspection is not { IsValid: true, Manifest: { } manifest }) return new(inspection, []);
            if (PluginApiCompatibility.Problem(manifest.ApiVersion) is { } refused) inspection = inspection with { Errors = [refused] };
            return new(inspection, Warnings(zip, manifest, caps));
        }
        catch (Exception ex) when (PluginPackage.IsBadPackage(ex))
        {
            return new(PluginPackage.Failed("Cannot read the package: " + ex.Message), []);
        }
    }, ct);

    /// <summary>Packs a build output to <paramref name="packagePath"/> and audits what was written, so a folder gets the verdict its package would.</summary>
    public static async Task<PluginAuditResult> RunOnFolderAsync(string folder, string packagePath, CompressionLevel compression, PluginPackageLimits? limits = null, CancellationToken ct = default)
    {
        var packed = await PluginPackage.PackFolderAsync(folder, packagePath, limits, compression, ct).ConfigureAwait(false);
        return packed.Manifest is null || packed.Errors.Count > 0 ? new(packed, []) : await RunAsync(packagePath, limits, ct).ConfigureAwait(false);
    }

    static List<string> Warnings(ZipArchive zip, PluginManifest manifest, PluginPackageLimits limits)
    {
        List<string> warnings = [];
        HashSet<string> codeText = new(StringComparer.Ordinal);
        var sawEntry = false;
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName.Replace('\\', '/');
            if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.Contains("/native/", StringComparison.OrdinalIgnoreCase)) continue;
            var isEntry = path == manifest.EntryAssembly;
            using var buffer = new MemoryStream();
            using (var source = entry.Open()) PluginPackage.CopyCounted(source, buffer, Math.Min(entry.Length, limits.MaxTotalBytes));
            buffer.Position = 0;
            try
            {
                using var pe = new PEReader(buffer);
                if (!pe.HasMetadata || pe.GetMetadataReader() is not { IsAssembly: true } metadata)
                {
                    if (isEntry) warnings.Add($"entryAssembly: '{path}' is not a .NET assembly, so activation will fail.");
                    continue;
                }
                sawEntry |= isEntry;
                CollectText(metadata, codeText);
                var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
                if (isEntry)
                {
                    CheckEntryType(metadata, manifest.EntryType, warnings);
                    CheckContract(metadata, manifest, warnings);
                }
                CheckName(metadata, name, path, isEntry, warnings);
            }
            // Malformed metadata surfaces as any of these. The installer doesn't read assemblies, so this stays a warning and the verdict stays the installer's.
            catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidOperationException)
            {
                if (isEntry) warnings.Add($"entryAssembly: '{path}' is not a .NET assembly, so activation will fail.");
            }
        }

        // The app's load context reads this file to find a plugin's private dependencies.
        var deps = Path.ChangeExtension(manifest.EntryAssembly, ".deps.json");
        if (!zip.Entries.Any(e => e.FullName == deps))
            warnings.Add($"'{deps}' is not in the package, so the plugin's private dependencies will not load. Set <EnableDynamicLoading>true</EnableDynamicLoading> in the project.");

        if (sawEntry)
            foreach (var (kind, id) in manifest.Contributions.Declared())
                if (!codeText.Contains(id))
                    warnings.Add($"{PluginRuntime.KindLabel(kind)} '{id}' is declared in {PluginManifest.FileName}, but that text appears nowhere in the plugin's code, so it is probably never registered. Ignore this if the id is built at run time.");
        return warnings;
    }

    /// <summary>Every string literal: a registration call has its id here, whichever helper or assembly of the plugin makes the call.</summary>
    // NOTE: a text match, so an id built at run time warns falsely and an id present but never registered doesn't warn. Following the IL to the Register* calls would narrow it, not close it; only an activation can prove it.
    static void CollectText(MetadataReader metadata, HashSet<string> text)
    {
        for (var handle = metadata.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = metadata.GetNextHandle(handle))
            text.Add(metadata.GetUserString(handle));
    }

    /// <summary>What <see cref="PluginRuntime"/> does at activation, as metadata: finds the type, creates it with its public parameterless constructor, casts it to <see cref="IPlugin"/>.</summary>
    static void CheckEntryType(MetadataReader metadata, string fullName, List<string> warnings)
    {
        if (FindType(metadata, fullName) is not { } handle)
        {
            warnings.Add($"entryType: '{fullName}' is not in the entry assembly, so activation will fail.");
            return;
        }
        var type = metadata.GetTypeDefinition(handle);
        if ((type.Attributes & TypeAttributes.Abstract) != 0)
            warnings.Add($"entryType: '{fullName}' is abstract or static, so it can't be created and activation will fail.");
        else if (!HasPublicParameterlessConstructor(metadata, type))
            warnings.Add($"entryType: '{fullName}' has no public parameterless constructor, so activation will fail.");

        switch (Implements(metadata, type, depth: 0))
        {
            case false:
                warnings.Add($"entryType: '{fullName}' does not implement {nameof(IPlugin)} from {Contract.Name}, so activation will fail.");
                break;
            case null:
                warnings.Add($"entryType: '{fullName}' inherits from a type in another assembly, so whether it implements {nameof(IPlugin)} could not be checked.");
                break;
        }
    }

    static TypeDefinitionHandle? FindType(MetadataReader metadata, string fullName)
    {
        var parts = fullName.Split('+');
        var dot = parts[0].LastIndexOf('.');
        var (ns, name) = dot < 0 ? ("", parts[0]) : (parts[0][..dot], parts[0][(dot + 1)..]);
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (!type.GetDeclaringType().IsNil || !metadata.StringComparer.Equals(type.Name, name) || !metadata.StringComparer.Equals(type.Namespace, ns)) continue;
            var found = handle;
            foreach (var nested in parts.Skip(1))
            {
                var next = metadata.GetTypeDefinition(found).GetNestedTypes().FirstOrDefault(n => metadata.StringComparer.Equals(metadata.GetTypeDefinition(n).Name, nested));
                if (next.IsNil) return null;
                found = next;
            }
            return found;
        }
        return null;
    }

    static bool HasPublicParameterlessConstructor(MetadataReader metadata, TypeDefinition type)
    {
        foreach (var handle in type.GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle);
            if (!metadata.StringComparer.Equals(method.Name, ".ctor") || (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public) continue;
            var signature = metadata.GetBlobReader(method.Signature);
            signature.ReadSignatureHeader();
            if (signature.ReadCompressedInteger() == 0) return true;
        }
        return false;
    }

    /// <summary>Null when the answer depends on an assembly this doesn't read.</summary>
    static bool? Implements(MetadataReader metadata, TypeDefinition type, int depth)
    {
        if (depth > 64) return null;
        foreach (var handle in type.GetInterfaceImplementations())
        {
            var implemented = metadata.GetInterfaceImplementation(handle).Interface;
            if (IsContractPlugin(metadata, implemented)) return true;
            if (implemented.Kind == HandleKind.TypeDefinition && Implements(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)implemented), depth + 1) == true) return true;
        }
        var parent = type.BaseType;
        if (parent.IsNil) return false;
        if (parent.Kind == HandleKind.TypeDefinition) return Implements(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)parent), depth + 1);
        if (parent.Kind == HandleKind.TypeReference)
        {
            var reference = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (metadata.StringComparer.Equals(reference.Namespace, "System") && metadata.StringComparer.Equals(reference.Name, "Object")) return false;
        }
        return null;
    }

    static bool IsContractPlugin(MetadataReader metadata, EntityHandle handle)
    {
        if (handle.Kind != HandleKind.TypeReference) return false;
        var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
        return metadata.StringComparer.Equals(reference.Name, nameof(IPlugin))
            && metadata.StringComparer.Equals(reference.Namespace, typeof(IPlugin).Namespace!)
            && reference.ResolutionScope.Kind == HandleKind.AssemblyReference
            && metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name, Contract.Name!);
    }

    /// <summary>The load context takes the contract from the app, and fails if the app's is older than what the plugin was compiled against.</summary>
    static void CheckContract(MetadataReader metadata, PluginManifest manifest, List<string> warnings)
    {
        Version? referenced = null;
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            if (metadata.StringComparer.Equals(reference.Name, Contract.Name!)) referenced = reference.Version;
        }
        if (referenced is null)
        {
            warnings.Add($"The entry assembly does not reference {Contract.Name}, so it can't implement {nameof(IPlugin)}.");
            return;
        }
        if (referenced > Contract.Version)
            warnings.Add($"The entry assembly was compiled against contract {referenced.ToString(2)}, newer than this app's {Contract.Version!.ToString(2)}, so it will fail to load here. Update the app, or build against the older contract.");
        if (PluginApiCompatibility.TryParse(manifest.ApiVersion, out var declared) && (referenced.Major, referenced.Minor).CompareTo(declared) > 0)
            warnings.Add($"apiVersion: says {manifest.ApiVersion}, but the entry assembly was compiled against contract {referenced.ToString(2)}. An app with the older contract would accept it and then fail to load it. Raise apiVersion.");
    }

    /// <summary>avares:// finds an assembly by its simple name, process-wide, and the first one loaded wins. Only an assembly with XAML or assets can be hurt by that.</summary>
    static void CheckName(MetadataReader metadata, string name, string path, bool isEntry, List<string> warnings)
    {
        var known = HostAssemblies.Value.Contains(name);
        if (!isEntry && known && PluginLoadContext.IsHostShared(name))
        {
            warnings.Add($"'{path}' is {name}, which the app supplies, so this copy is never loaded. Reference it with ExcludeAssets=\"runtime\".");
            return;
        }
        if (!known && !(isEntry && PluginLoadContext.IsHostShared(name))) return;
        if (isEntry || metadata.ManifestResources.Any(r => metadata.StringComparer.Equals(metadata.GetManifestResource(r).Name, AvaloniaResources)))
            warnings.Add($"The assembly name '{name}' ({path}) is also an assembly of the app. avares:// finds assemblies by simple name, so its XAML and assets can resolve to the app's. Give it a name of its own.");
    }

    // NOTE: a list because a tool can't ask the app what it ships without depending on it. A test compares it with the app's deps file and fails when a package adds an assembly; add the name it reports.
    static HashSet<string> ReadHostAssemblies()
    {
        using var stream = typeof(PluginAudit).Assembly.GetManifestResourceStream("PostFree.Core.Plugins.host-assemblies.txt")!;
        using var reader = new StreamReader(stream);
        return new(reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
    }
}
