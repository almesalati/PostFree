using System.IO.Compression;
using PostFree.Core.Plugins;
using PostFree.Plugins;

const int Ok = 0, Refused = 1, Usage = 2;

var strict = args.Contains("--strict");
var operands = args.Where(a => a != "--strict").ToList();
string? output = null;
if (operands.IndexOf("-o") is var o and >= 0)
{
    if (o + 1 >= operands.Count) return ShowUsage();
    output = operands[o + 1];
    operands.RemoveRange(o, 2);
}
if (operands is not [var command, var target] || target.StartsWith('-')) return ShowUsage();

return command switch
{
    "validate" when output is null => await ValidateAsync(target),
    "pack" => await PackAsync(target),
    _ => ShowUsage(),
};

int ShowUsage()
{
    Console.Error.WriteLine("""
        Checks a PostFree plugin with the rules the app uses at install, and packs one.

          postfree-plugin validate <folder or .pfplugin> [--strict]
          postfree-plugin pack <folder> [-o <file.pfplugin or folder>] [--strict]

        --strict  warnings fail too, and pack writes nothing.
        Exit code: 0 passed, 1 refused or failed, 2 wrong arguments.
        """);
    return Usage;
}

async Task<int> ValidateAsync(string path)
{
    if (File.Exists(path)) return Report(await PluginAudit.RunAsync(path));
    if (!Directory.Exists(path)) return Report(new(PluginPackage.Failed($"'{path}' is neither a folder nor a file."), []));

    var scratch = Path.Combine(Path.GetTempPath(), $"postfree-plugin-{Guid.NewGuid():N}{PluginPackage.Extension}");
    try { return Report(await PluginAudit.RunOnFolderAsync(path, scratch, CompressionLevel.Fastest)); }
    finally { File.Delete(scratch); }
}

async Task<int> PackAsync(string folder)
{
    var source = Path.GetFullPath(folder);
    var named = Path.GetFullPath(output ?? ".");
    var isFile = named.EndsWith(PluginPackage.Extension, StringComparison.OrdinalIgnoreCase);
    var into = isFile ? Path.GetDirectoryName(named)! : named;
    // The next pack, or a build's zip target, would pack it into itself.
    if ((into + Path.DirectorySeparatorChar).StartsWith(source + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
    {
        Console.WriteLine("Refused: the package would land inside the folder being packed. Run this from another folder, or use -o.");
        return Refused;
    }

    var scratch = Path.Combine(Path.GetTempPath(), $"postfree-plugin-{Guid.NewGuid():N}{PluginPackage.Extension}");
    try
    {
        var audit = await PluginAudit.RunOnFolderAsync(source, scratch, CompressionLevel.Optimal);
        var code = Report(audit);
        if (code != Ok || audit.Inspection.Manifest is not { } manifest) return code;
        var final = isFile ? named : Path.Combine(into, $"{manifest.Id}-{manifest.Version}{PluginPackage.Extension}");
        Directory.CreateDirectory(into);
        File.Move(scratch, final, overwrite: true);
        Console.WriteLine($"Wrote {final}");
        return Ok;
    }
    finally { File.Delete(scratch); }
}

int Report(PluginAuditResult audit)
{
    var inspection = audit.Inspection;
    if (inspection.Manifest is { } m)
        Console.WriteLine($"{m.Name} {m.Version} ({m.Id}), contract {m.ApiVersion}: {inspection.FileCount} files, {inspection.TotalBytes / 1024.0:0.#} KB. This tool checks against contract {PluginApi.Version}.");
    foreach (var error in inspection.Errors) Console.WriteLine($"error: {error}");
    foreach (var warning in audit.Warnings) Console.WriteLine($"warning: {warning}");
    foreach (var note in inspection.Warnings) Console.WriteLine($"note: {note}");
    if (inspection.Manifest is not null) Console.WriteLine($"note: {PluginAudit.RegistrationLimit}");

    if (!inspection.IsValid)
    {
        Console.WriteLine($"Refused: the app would not install this ({inspection.Errors.Count} {(inspection.Errors.Count == 1 ? "error" : "errors")}).");
        return Refused;
    }
    if (audit.Warnings.Count == 0)
    {
        Console.WriteLine("Passed: the app would install this.");
        return Ok;
    }
    Console.WriteLine($"The app would install this, but {audit.Warnings.Count} {(audit.Warnings.Count == 1 ? "thing" : "things")} may fail later.");
    return strict ? Refused : Ok;
}
