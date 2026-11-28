using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class SampleRequestsTests
{
    // Help > Add sample requests imports this resource through the Postman importer.
    [Fact]
    public void Samples_import_without_warnings()
    {
        using var stream = typeof(MainViewModel).Assembly.GetManifestResourceStream("samples.postman_collection.json");
        Assert.NotNull(stream);
        var root = Path.Combine(Path.GetTempPath(), "pf-samples-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ws = WorkspaceStore.Create(root, "Samples");
            var result = ImportDetector.Import(new WorkspaceStore(root), ws, new StreamReader(stream).ReadToEnd(), "samples.postman_collection.json");
            Assert.Empty(result.Warnings);
            var collection = Assert.Single(result.Collections);
            Assert.Equal("Sample requests", collection.Name);
            Assert.True(result.RequestCount >= 25, $"{result.RequestCount} requests");
            Assert.Contains(collection.Folders, f => f.Requests.Any(r => r.Kind == RequestKind.GraphQL));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Sends every sample against the live public services: no script errors, every pf.test passes. Needs network.</summary>
    [Fact(Explicit = true)]
    public async Task Samples_run_live()
    {
        using var stream = typeof(MainViewModel).Assembly.GetManifestResourceStream("samples.postman_collection.json")!;
        var root = Path.Combine(Path.GetTempPath(), "pf-samples-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ws = WorkspaceStore.Create(root, "Samples");
            var collection = ImportDetector.Import(new WorkspaceStore(root), ws, new StreamReader(stream).ReadToEnd()).Collections[0];
            ws.Collections.Add(collection);
            var requests = collection.Folders.SelectMany(f => f.Requests).ToList();
            var runner = new RequestRunner(new HttpEngine(new System.Net.CookieContainer()));
            var vars = VariableContext.For(ws, requests[0], null); // shared, so chained variables carry over as in a collection run
            List<string> failures = [];
            foreach (var request in requests)
            {
                var result = await runner.RunAsync(request, vars, TestContext.Current.CancellationToken);
                if (result.Error is { } e) failures.Add($"{request.Name}: {e}");
                failures.AddRange(result.Tests.Where(t => !t.Passed).Select(t => $"{request.Name} / {t.Name}: {t.Error}"));
                if (request.Name.StartsWith("Visualizer", StringComparison.Ordinal) && result.Visualizer?.Contains("<td>", StringComparison.Ordinal) != true)
                    failures.Add($"{request.Name}: no table");
                if (request.Name.StartsWith("Response transform", StringComparison.Ordinal) && result.OriginalResponse is null)
                    failures.Add($"{request.Name}: not transformed");
            }
            Assert.Empty(failures);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
