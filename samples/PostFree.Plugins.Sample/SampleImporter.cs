using System.IO;
using PostFree.Plugins;

namespace PostFree.Plugins.Sample;

/// <summary>Imports a made-up format, one request per line: <c>GET https://example.com/items</c>. The app writes the result to the workspace; an importer never does.</summary>
public sealed class SampleImporter : IImporter
{
    public async Task<PluginImportResult> ImportAsync(PluginImportSource source, CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(source.FilePath, cancellationToken).ConfigureAwait(false);
        List<PluginImportRequest> requests = [];
        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            // A thrown exception's message is shown to the user, and nothing is written.
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [var method, var url])
                throw new FormatException($"Expected \"METHOD URL\" but found \"{line}\".");
            requests.Add(new() { Name = $"Request {requests.Count + 1}", Method = method, Url = url });
        }
        return new() { Collections = [new() { Name = Path.GetFileNameWithoutExtension(source.FilePath), Requests = requests }] };
    }
}
