using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;

namespace PostFree.Core.Proxmox;

/// <summary>
/// A <see cref="PveCloudProfile"/> as a cloud-config document (<c>#cloud-config</c> YAML): the user with sudo and keys (or keys
/// for the image's default user), packages, the guest agent, SSH settings, files, commands and a final reboot, then the profile's
/// extra YAML merged over it. Multi-line text is written as literal blocks, so files and scripts read as typed.
/// </summary>
public static class PveCloudConfig
{
    static readonly ISerializer Serializer = new SerializerBuilder()
        .WithQuotingNecessaryStrings()
        .WithEventEmitter(next => new LiteralMultiline(next))
        .Build();

    // Unquoted scalars as YAML types (true, 3), so they are written back unquoted.
    static readonly IDeserializer Deserializer = new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build();

    /// <summary>The document, or the reason the extra YAML can't be merged (then <c>Yaml</c> is without it).</summary>
    public static (string Yaml, string? Error) Yaml(PveCloudProfile p)
    {
        var root = Build(p);
        string? error = null;
        if (!string.IsNullOrWhiteSpace(p.Extra))
        {
            try
            {
                var extra = Deserializer.Deserialize<object?>(p.Extra);
                if (extra is Dictionary<object, object> map) Merge(root, map);
                else if (extra is not null) error = "The extra cloud-config must be a map of keys (key: value).";
            }
            catch (YamlException ex) { error = $"Extra cloud-config, line {ex.Start.Line}: {ex.InnerException?.Message ?? ex.Message}"; }
        }
        return ("#cloud-config\n" + (root.Count == 0 ? "" : Serializer.Serialize(root).ReplaceLineEndings("\n")), error);
    }

    static Dictionary<object, object> Build(PveCloudProfile p)
    {
        Dictionary<object, object> root = [];
        static List<string> Clean(IEnumerable<string> items) => [.. items.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];
        if (p.Timezone is { Length: > 0 } tz) root["timezone"] = tz.Trim();
        if (p.Locale is { Length: > 0 } locale) root["locale"] = locale.Trim();
        var keys = Clean(p.SshKeys);
        if (p.User?.Trim() is { Length: > 0 } user)
        {
            Dictionary<object, object> u = new() { ["name"] = user };
            if (p.Sudo) u["sudo"] = "ALL=(ALL) NOPASSWD:ALL";
            if (p.Shell is { Length: > 0 } shell) u["shell"] = shell.Trim();
            if (p.Groups is { Length: > 0 } groups) u["groups"] = string.Join(", ", groups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            u["lock_passwd"] = true;
            if (keys.Count > 0) u["ssh_authorized_keys"] = keys;
            root["users"] = new List<object> { "default", u };
        }
        else if (keys.Count > 0) root["ssh_authorized_keys"] = keys;
        if (p.PackageUpdate) root["package_update"] = true;
        if (p.PackageUpgrade) root["package_upgrade"] = true;
        var packages = Clean(p.GuestAgent ? p.Packages.Prepend("qemu-guest-agent") : p.Packages);
        if (packages.Count > 0) root["packages"] = packages;
        root["ssh_pwauth"] = p.SshPasswordAuth;
        root["disable_root"] = p.DisableRoot;
        var files = p.Files.Where(f => f.Path.Trim().Length > 0).Select(f =>
        {
            Dictionary<object, object> file = new() { ["path"] = f.Path.Trim(), ["content"] = f.Content.ReplaceLineEndings("\n") };
            if (f.Permissions is { Length: > 0 } perms) file["permissions"] = perms.Trim();
            if (f.Owner is { Length: > 0 } owner) file["owner"] = owner.Trim();
            return (object)file;
        }).ToList();
        if (files.Count > 0) root["write_files"] = files;
        var commands = Clean(p.GuestAgent ? p.RunCmd.Prepend("systemctl enable --now qemu-guest-agent") : p.RunCmd);
        if (commands.Count > 0) root["runcmd"] = commands.Cast<object>().ToList();
        if (p.Reboot) root["power_state"] = new Dictionary<object, object> { ["mode"] = "reboot", ["condition"] = true, ["message"] = "Rebooting after cloud-init" };
        return root;
    }

    /// <summary>Lists add up, maps merge, anything else replaces.</summary>
    static void Merge(Dictionary<object, object> into, Dictionary<object, object> from)
    {
        foreach (var (key, value) in from)
        {
            into[key] = (into.GetValueOrDefault(key), value) switch
            {
                (Dictionary<object, object> a, Dictionary<object, object> b) => (object)Merged(a, b),
                (System.Collections.IList a, List<object> b) => (object)a.Cast<object>().Concat(b).ToList(),
                _ => value,
            };
        }
    }

    static Dictionary<object, object> Merged(Dictionary<object, object> a, Dictionary<object, object> b)
    {
        Dictionary<object, object> copy = new(a);
        Merge(copy, b);
        return copy;
    }

    /// <summary>"Web server (Debian)" → "web-server-debian".</summary>
    public static string Slug(string name)
    {
        var slug = string.Join('-', new string([.. name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "profile" : slug;
    }

    /// <summary>A VM's <c>cicustom</c> with its user-data set to <paramref name="volume"/> ("local:snippets/x.yaml"), or removed (null); its other parts stay.</summary>
    public static string? WithUser(string? cicustom, string? volume)
    {
        var parts = (cicustom ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !x.StartsWith("user=", StringComparison.Ordinal)).ToList();
        if (volume is not null) parts.Insert(0, $"user={volume}");
        return parts.Count == 0 ? null : string.Join(',', parts);
    }

    /// <summary>The user-data volume of a <c>cicustom</c> ("local:snippets/x.yaml"), or null.</summary>
    public static string? UserOf(string? cicustom) =>
        (cicustom ?? "").Split(',', StringSplitOptions.TrimEntries).FirstOrDefault(x => x.StartsWith("user=", StringComparison.Ordinal))?[5..];

    sealed class LiteralMultiline(IEventEmitter next) : ChainedEventEmitter(next)
    {
        public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
        {
            if (eventInfo.Source.Value is string s && s.Contains('\n', StringComparison.Ordinal)) eventInfo.Style = ScalarStyle.Literal;
            base.Emit(eventInfo, emitter);
        }
    }
}
