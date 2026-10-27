namespace PostFree.Desktop.Tests;

/// <summary>The --perf log's background writer: callers only queue; lines reach the file in order, on flush and on dispose.</summary>
public sealed class PerfLogWriterTests
{
    static List<string> Read(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        List<string> lines = [];
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    [Fact]
    public void Lines_arrive_in_order_and_are_flushed_on_flush_and_dispose()
    {
        var path = Path.Combine(Path.GetTempPath(), "pf-perflog-" + Guid.NewGuid().ToString("N"), "perf.log");
        try
        {
            var writer = new PerfLogWriter(path);
            // From several threads at once, as the UI thread and the watchdog do: each thread's own lines stay in order.
            Parallel.For(0, 4, t => { for (var i = 0; i < 500; i++) writer.Write($"t{t} {i}"); });
            writer.Flush();
            var lines = Read(path); // the writer still holds the file open
            Assert.Equal(2000, lines.Count);
            for (var t = 0; t < 4; t++)
                Assert.Equal(Enumerable.Range(0, 500).Select(i => $"t{t} {i}"), lines.Where(l => l.StartsWith($"t{t} ", StringComparison.Ordinal)));

            for (var i = 0; i < 1000; i++) writer.Write("last " + i);
            writer.Dispose();
            Assert.Equal(Enumerable.Range(0, 1000).Select(i => "last " + i), Read(path).Skip(2000));
            writer.Write("after dispose"); // dropped, no throw
            writer.Flush();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
