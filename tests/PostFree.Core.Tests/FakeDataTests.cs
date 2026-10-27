using System.Globalization;
using PostFree.Core.Http;
using PostFree.Core.Import;

namespace PostFree.Core.Tests;

public class FakeDataTests
{
    static readonly VariableContext Vars = new();

    [Fact]
    public void Split_keeps_quoted_spaces()
    {
        Assert.Equal(["$now", "yyyy-MM-dd HH:mm", "-1d"], FakeData.Split("$now \"yyyy-MM-dd HH:mm\" -1d"));
        Assert.Equal(["$randomEnum", "a b", "c", ""], FakeData.Split("  $randomEnum 'a b'   c \"\""));
        Assert.Equal(["$x", "open ended"], FakeData.Split("$x \"open ended"));
    }

    [Fact]
    public void Now_formats_and_offsets()
    {
        var t = new DateTimeOffset(2024, 1, 31, 10, 20, 30, 456, TimeSpan.Zero);
        Assert.Equal("2024-01-31T10:20:30.456Z", FakeData.FormatDate(t, []));
        Assert.Equal("2024-01-31T10:20:30.456Z", FakeData.FormatDate(t, ["iso"]));
        Assert.Equal("Wed, 31 Jan 2024 10:20:30 GMT", FakeData.FormatDate(t, ["rfc1123"]));
        Assert.Equal(t.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), FakeData.FormatDate(t, ["unix"]));
        Assert.Equal(t.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), FakeData.FormatDate(t, ["unixms"]));
        Assert.Equal("2024-01-31", FakeData.FormatDate(t, ["date"]));
        Assert.Equal("10:20:30", FakeData.FormatDate(t, ["time"]));
        Assert.Equal("2024-01-30 10:20", FakeData.FormatDate(t, ["yyyy-MM-dd HH:mm", "-1d"]));
        Assert.Equal("12:20", FakeData.FormatDate(t, ["+2h", "HH:mm"]));
        Assert.Equal("10:50", FakeData.FormatDate(t, ["HH:mm", "30m"]));
        Assert.Equal("2024-02-07", FakeData.FormatDate(t, ["date", "1w"]));
        Assert.Equal("2023-12-31", FakeData.FormatDate(t, ["date", "-1M"]));
        Assert.Equal("2025-01-31", FakeData.FormatDate(t, ["date", "1y"]));
        Assert.Equal("2024-01-31 09:20", FakeData.FormatDate(t, ["yyyy-MM-dd HH:mm", "-1h", "+0d"]));
        Assert.Equal(t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), FakeData.FormatDate(t, ["HH:mm", "local"]));

        var resolved = Vars.Resolve("{{$now \"yyyy-MM-dd\" -1d}}");
        Assert.Equal(DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), resolved);
    }

    [Fact]
    public void Uuid_v7_has_version_bits_and_orders_by_time()
    {
        var first = Guid.Parse(Vars.Resolve("{{$uuid v7}}"));
        Thread.Sleep(5);
        var second = Guid.Parse(Vars.Resolve("{{$uuid v7}}"));
        Assert.Equal(7, first.Version);
        Assert.Equal(7, second.Version);
        Assert.True(string.CompareOrdinal(first.ToString(), second.ToString()) < 0);
        Assert.Equal(4, Guid.Parse(Vars.Resolve("{{$uuid}}")).Version);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", Vars.Resolve("{{$ulid}}"));
        Assert.Matches("^[A-Za-z0-9_-]{8}$", Vars.Resolve("{{$nanoid 8}}"));
    }

    [Fact]
    public void RandomInt_stays_in_bounds_and_each_occurrence_is_fresh()
    {
        for (var i = 0; i < 200; i++)
        {
            var v = int.Parse(Vars.Resolve("{{$randomInt 5 7}}"), CultureInfo.InvariantCulture);
            Assert.InRange(v, 5, 7);
            Assert.InRange(int.Parse(Vars.Resolve("{{$randomInt}}"), CultureInfo.InvariantCulture), 0, 1000);
            Assert.InRange(int.Parse(Vars.Resolve("{{ $randomInt 9 3 }}"), CultureInfo.InvariantCulture), 3, 9);
        }
        var pair = Vars.Resolve("{{$guid}} {{$guid}}").Split(' ');
        Assert.NotEqual(pair[0], pair[1]);
        Assert.Contains(Vars.Resolve("{{$randomEnum \"a b\" c}}"), (string[])["a b", "c"]);
        Assert.Matches(@"^\d+\.\d{3}$", Vars.Resolve("{{$randomFloat 1 2 3}}"));
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", Vars.Resolve("{{$hash sha256 hello}}"));
        Assert.Equal("5d41402abc4b2a76b9719d911017c592", Vars.Resolve("{{$hash md5 'hello'}}"));
    }

    [Fact]
    public void Hash_keeps_raw_text_caps_apply_and_empty_enum_stays_as_is()
    {
        // sha256("hello world"): the first word is the algorithm only when it names one; the rest is hashed verbatim.
        Assert.Equal("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9", Vars.Resolve("{{$hash hello world}}"));
        Assert.Equal("5eb63bbbe01eeed093cb22bb8f5acdc3", Vars.Resolve("{{$hash md5 hello world}}"));
        Assert.Equal("{{$randomLoremParagraphs 100000}}", Vars.Resolve("{{$randomLoremParagraphs 100000}}"));
        Assert.Equal("{{$randomString 100000}}", Vars.Resolve("{{$randomString 100000}}"));
        Assert.Equal(1000, Vars.Resolve("{{$randomString 1000}}").Length);
        Assert.Equal("{{$randomEnum}}", Vars.Resolve("{{$randomEnum}}"));
        Parallel.For(0, 200, _ => Assert.NotEmpty(FakeData.Generate("$randomFullName")!)); // per-thread Faker
    }

    [Fact]
    public void Unknown_names_and_bad_args_are_left_alone()
    {
        Assert.Equal("{{$nope}} {{$nope 1 2}} {{name}} {{a b}}", Vars.Resolve("{{$nope}} {{$nope 1 2}} {{name}} {{a b}}"));
        Assert.Equal("{{$uuid v9}}", Vars.Resolve("{{$uuid v9}}"));
        Assert.Null(FakeData.Describe("{{$nope}}"));
        Assert.Contains("Sample: 3", FakeData.Describe("{{$randomInt 3 3}}"));
        var ctx = new VariableContext();
        ctx.Environment["lo"] = "4";
        Assert.Equal("4", ctx.Resolve("{{$randomInt {{lo}} 4}}")); // nested variables resolve first
    }

    static readonly string[] PostmanNames =
    [
        "$guid", "$timestamp", "$isoTimestamp", "$randomUUID", "$randomAlphaNumeric", "$randomBoolean", "$randomInt", "$randomColor",
        "$randomHexColor", "$randomAbbreviation", "$randomIP", "$randomIPV6", "$randomMACAddress", "$randomPassword", "$randomLocale",
        "$randomUserAgent", "$randomProtocol", "$randomSemver", "$randomFirstName", "$randomLastName", "$randomFullName",
        "$randomNamePrefix", "$randomNameSuffix", "$randomJobArea", "$randomJobDescriptor", "$randomJobTitle", "$randomJobType",
        "$randomPhoneNumber", "$randomPhoneNumberExt", "$randomCity", "$randomStreetName", "$randomStreetAddress", "$randomCountry",
        "$randomCountryCode", "$randomLatitude", "$randomLongitude", "$randomAvatarImage", "$randomImageUrl", "$randomAbstractImage",
        "$randomAnimalsImage", "$randomBusinessImage", "$randomCatsImage", "$randomCityImage", "$randomFoodImage", "$randomNightlifeImage",
        "$randomFashionImage", "$randomPeopleImage", "$randomNatureImage", "$randomSportsImage", "$randomTransportImage",
        "$randomImageDataUri", "$randomBankAccount", "$randomBankAccountName", "$randomCreditCardMask", "$randomBankAccountBic",
        "$randomBankAccountIban", "$randomTransactionType", "$randomCurrencyCode", "$randomCurrencyName", "$randomCurrencySymbol",
        "$randomBitcoin", "$randomCompanyName", "$randomCompanySuffix", "$randomBs", "$randomBsAdjective", "$randomBsBuzz", "$randomBsNoun",
        "$randomCatchPhrase", "$randomCatchPhraseAdjective", "$randomCatchPhraseDescriptor", "$randomCatchPhraseNoun",
        "$randomDatabaseColumn", "$randomDatabaseType", "$randomDatabaseCollation", "$randomDatabaseEngine", "$randomDateFuture",
        "$randomDatePast", "$randomDateRecent", "$randomWeekday", "$randomMonth", "$randomDomainName", "$randomDomainSuffix",
        "$randomDomainWord", "$randomEmail", "$randomExampleEmail", "$randomUserName", "$randomUrl", "$randomFileName", "$randomFileType",
        "$randomFileExt", "$randomCommonFileName", "$randomCommonFileType", "$randomCommonFileExt", "$randomFilePath",
        "$randomDirectoryPath", "$randomMimeType", "$randomPrice", "$randomProduct", "$randomProductAdjective", "$randomProductMaterial",
        "$randomProductName", "$randomDepartment", "$randomNoun", "$randomVerb", "$randomIngverb", "$randomAdjective", "$randomWord",
        "$randomWords", "$randomPhrase", "$randomLoremWord", "$randomLoremWords", "$randomLoremSentence", "$randomLoremSentences",
        "$randomLoremParagraph", "$randomLoremParagraphs", "$randomLoremText", "$randomLoremSlug", "$randomLoremLines",
    ];

    [Fact]
    public void Every_postman_dynamic_variable_resolves()
    {
        foreach (var name in PostmanNames)
        {
            var value = Vars.Resolve("{{" + name + "}}");
            Assert.False(value.Length == 0 || value.Contains("{{", StringComparison.Ordinal), name);
        }
        Assert.All(FakeData.All.Where(g => g.Name != Prompts.Name), g => Assert.NotNull(FakeData.Generate(g.Name + " " + g.Placeholder)));
        Assert.Equal(FakeData.All.Count, FakeData.Names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("{% faker 'randomEmail' %}", "{{$randomEmail}}")]
    [InlineData("id={% uuid 'v4' %}&t={% now 'millis', '' %}", "id={{$uuid}}&t={{$now unixms}}")]
    [InlineData("{% uuid 'v1' %}", "{{$uuid}}")]
    [InlineData("{% now 'iso-8601', '' %}", "{{$now iso}}")]
    [InlineData("{% now 'unix' %}", "{{$now unix}}")]
    [InlineData("{% now 'custom', 'YYYY-MM-DD HH:mm:ss.SSS' %}", "{{$now \"yyyy-MM-dd HH:mm:ss.fff\"}}")]
    [InlineData("{% response 'body', 'req_1', '$.id' %}", "{% response 'body', 'req_1', '$.id' %}")]
    public void Insomnia_tags_map_to_dynamic_variables(string tag, string expected) =>
        Assert.Equal(expected, InsomniaTemplateTags.Map(tag));
}
