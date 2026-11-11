using System.Text.Json;
using System.Text.Json.Serialization;
using PostFree.Core.Brokers;
using PostFree.Core.Model;
using PostFree.Core.Sql;

namespace PostFree.Core.Storage;

/// <summary>Compile-time JSON metadata for the on-disk model (no reflection warm-up on first load).
/// Chained in front of the reflection resolver in <see cref="WorkspaceStore.Json"/>, so other types still work.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, NewLine = "\n",
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorkspaceInfo))]
[JsonSerializable(typeof(Folder))]
[JsonSerializable(typeof(RequestItem))]
[JsonSerializable(typeof(EnvironmentModel))]
[JsonSerializable(typeof(EnvironmentFolderVariables))]
[JsonSerializable(typeof(MonitorModel))]
[JsonSerializable(typeof(DbGroup))]
[JsonSerializable(typeof(DbConnectionModel))]
[JsonSerializable(typeof(DbConnectionSettings))]
[JsonSerializable(typeof(SavedQuery))]
[JsonSerializable(typeof(PostFree.Core.Erd.ErdDiagram))]
[JsonSerializable(typeof(BrokerModel))]
[JsonSerializable(typeof(BrokerGroup))]
[JsonSerializable(typeof(PostFree.Core.Proxmox.PveConnection))]
[JsonSerializable(typeof(PostFree.Core.Proxmox.PveGroup))]
[JsonSerializable(typeof(PostFree.Core.Proxmox.PveCloudProfile))]
[JsonSerializable(typeof(PostFree.Core.Ssh.HostGroup))]
[JsonSerializable(typeof(PostFree.Core.Ssh.HostModel))]
[JsonSerializable(typeof(PostFree.Core.Ssh.HostLabels))]
[JsonSerializable(typeof(PostFree.Core.Ssh.HostSnippet))]
internal sealed partial class ModelJsonContext : JsonSerializerContext;
