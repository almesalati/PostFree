using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class LicenseTests
{
    // Help > About > Licenses writes these out; the portable single-file exe has no other copy of them.
    [Theory]
    [InlineData("LICENSE", "MIT License")]
    [InlineData("THIRD-PARTY-NOTICES.txt", "Avalonia")]
    [InlineData("THIRD-PARTY-NOTICES.txt", "The PDFium Authors")]
    [InlineData("THIRD-PARTY-NOTICES.txt", "Arthur Teplitzki")]
    [InlineData("THIRD-PARTY-NOTICES.txt", "Jeff Mott")]
    public void License_texts_are_embedded(string name, string expected)
    {
        using var stream = typeof(MainViewModel).Assembly.GetManifestResourceStream(name);
        Assert.NotNull(stream);
        Assert.Contains(expected, new StreamReader(stream).ReadToEnd(), StringComparison.Ordinal);
    }
}
