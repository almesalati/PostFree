using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bogus;
using Bogus.DataSets;

namespace PostFree.Core.Http;

/// <summary>
/// A dynamic variable: <c>{{$name}}</c> or <c>{{$name arg1 "arg two"}}</c>. <see cref="Args"/> is the argument spec shown to users
/// (<c>[min] [max]</c>), <see cref="Placeholder"/> the arguments a picker inserts for editing (empty when there are none).
/// </summary>
public sealed record FakeGenerator(string Name, string Category, string Args, string Description, string Placeholder, Func<string[], string> Run)
{
    /// <summary>Example usage, e.g. <c>{{$randomInt 1 100}}</c>.</summary>
    public string Example => Placeholder.Length == 0 ? "{{" + Name + "}}" : "{{" + Name + " " + Placeholder + "}}";

    /// <summary>A fresh value with the default arguments.</summary>
    public string Sample() => FakeData.Run(this, []) ?? "";
}

/// <summary>
/// The dynamic-variable registry: Postman's whole <c>$random*</c> list plus ids, time, numbers, hashes and enums. Every
/// occurrence generates a new value; unknown names and arguments that don't apply leave the token as-is.
/// </summary>
public static partial class FakeData
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // One Faker per thread: Bogus data sets aren't documented as thread-safe, and monitors, mocks and the UI resolve concurrently.
    [ThreadStatic] static Faker? t_faker;
    [ThreadStatic] static CompanyWords? t_company;
    static Faker F => t_faker ??= new();
    static CompanyWords Co => t_company ??= new();

    /// <summary>Count and length arguments above these, or a longer result, leave the token as-is.</summary>
    const int MaxCount = 1_000, MaxLength = 64 * 1024;

    public static IReadOnlyList<FakeGenerator> All { get; } = Build();
    static readonly Dictionary<string, FakeGenerator> ByName = All.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every generator name, <c>$</c> included.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. All.Select(g => g.Name)];

    /// <summary>Categories in display order.</summary>
    public static IReadOnlyList<string> Categories { get; } = [.. All.Select(g => g.Category).Distinct()];

    /// <summary>The generator for a token's inner text (<c>$randomInt 1 5</c>, braces optional), or null.</summary>
    public static FakeGenerator? Find(string expression)
    {
        var name = Inner(expression);
        var space = name.AsSpan().IndexOfAny(" \t\r\n");
        if (space >= 0) name = name[..space];
        return ByName.GetValueOrDefault(name);
    }

    /// <summary>A fresh value for <c>$name args…</c>, or null when the name is unknown or its arguments don't apply.</summary>
    public static string? Generate(string expression)
    {
        if (ByName.TryGetValue(expression, out var fast)) return Run(fast, []); // no arguments: no split
        var inner = Inner(expression);
        if (NameOf(inner) is not null) inner = inner[..NamePattern().Match(inner).Index];
        var parts = Split(inner);
        if (parts.Count == 0 || !ByName.TryGetValue(parts[0], out var g)) return null;
        // Text functions take their text verbatim (whitespace and inner quotes kept), so they get the raw remainder as one argument.
        return Run(g, TakesText(g) ? [inner[parts[0].Length..].Trim()] : [.. parts.Skip(1)]);
    }

    static bool TakesText(FakeGenerator g) => g.Name is "$hash" or "$hmac" or "$base64" or "$urlEncode" or "$jsonEscape";

    /// <summary>The name in <c>$guid as orderId</c> (braces optional), or null. Text functions and prompts have none: "as x" is part of their text.</summary>
    public static string? NameOf(string expression) =>
        expression.Contains(" as ", StringComparison.Ordinal) && NamePattern().Match(Inner(expression)) is { Success: true } m
        && Find(expression) is { } g && !TakesText(g) && g.Name != Prompts.Name ? m.Groups[1].Value : null;

    [GeneratedRegex(@"\s+as\s+([\w.-]+)$")]
    private static partial Regex NamePattern();

    /// <summary>
    /// Hover text for a <c>{{$…}}</c> token (braces optional): usage, category, description and a fresh sample generated with the
    /// token's own arguments. Null when the token isn't a known generator.
    /// </summary>
    public static string? Describe(string tokenText)
    {
        if (Find(tokenText) is not { } g) return null;
        if (Prompts.Parse(Inner(tokenText)) is { } prompt)
            return $"{g.Name} {g.Args} · {g.Category}\nAsks for a value when sent: {prompt.Label}" + (prompt.Secret ? " (secret)" : "");
        var sample = Generate(Inner(tokenText));
        return $"{g.Name}{(g.Args.Length > 0 ? " " + g.Args : "")} · {g.Category}\n{g.Description}\n"
            + (sample is null ? "These arguments don't apply; the token is sent as-is." : "Sample: " + Clip(sample));
    }

    internal static string? Run(FakeGenerator g, string[] args)
    {
        try
        {
            var value = g.Run(args);
            return value.Length <= MaxLength ? value : null;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException)
        {
            return null; // e.g. a bad custom date format: leave the token alone
        }
    }

    /// <summary>
    /// Splits on whitespace; double or single quotes keep spaces (<c>$now "yyyy-MM-dd HH:mm" -1d</c> → 3 parts).
    /// NOTE: no escapes inside quotes, and an argument can't contain <c>{</c> or <c>}</c> (the token pattern stops there).
    /// </summary>
    public static List<string> Split(string text)
    {
        var parts = new List<string>();
        for (var i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text[i] is '"' or '\'')
            {
                var end = text.IndexOf(text[i], i + 1);
                if (end < 0) end = text.Length;
                parts.Add(text[(i + 1)..end]);
                i = end + 1;
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            parts.Add(text[start..i]);
        }
        return parts;
    }

    static string Inner(string s)
    {
        s = s.Trim();
        if (s.StartsWith("{{", StringComparison.Ordinal) && s.EndsWith("}}", StringComparison.Ordinal) && s.Length >= 4) s = s[2..^2].Trim();
        return s;
    }

    static string Clip(string s) => s.Length <= 200 ? s : s[..200] + "…";

    // ---- Argument helpers ----

    static string Arg(string[] a, int i, string fallback) => a.Length > i ? a[i] : fallback;
    static int Int(string[] a, int i, int fallback) => a.Length > i && int.TryParse(a[i], NumberStyles.Integer, Inv, out var v) ? v : fallback;
    static double Num(string[] a, int i, double fallback) => a.Length > i && double.TryParse(a[i], NumberStyles.Float, Inv, out var v) ? v : fallback;
    static int Len(string[] a, int i, int fallback) => Capped(Int(a, i, fallback), MaxLength);
    static int Count(string[] a, int i, int fallback) => Capped(Int(a, i, fallback), MaxCount);
    static int Capped(int v, int max) => v <= max ? Math.Max(0, v) : throw new ArgumentOutOfRangeException(nameof(v), "over the cap");
    static string S(double v) => v.ToString(Inv);

    // ---- Time ----

    [GeneratedRegex(@"^([+-]?)(\d+)(ms|s|m|h|d|w|M|y)$")]
    private static partial Regex OffsetPattern();

    /// <summary>
    /// <c>[format] [offset…] [local|utc]</c> in any order. Formats: iso (default), rfc1123, unix, unixms, date, time, or a .NET
    /// custom format. Offsets: <c>-1d</c>, <c>+2h</c>, <c>30m</c>, <c>45s</c>, <c>500ms</c>, <c>1w</c>, <c>-1M</c> (months), <c>1y</c>.
    /// </summary>
    internal static string FormatDate(DateTimeOffset t, string[] args)
    {
        string? format = null;
        var local = false;
        foreach (var arg in args)
        {
            if (arg.Equals("local", StringComparison.OrdinalIgnoreCase)) local = true;
            else if (arg.Equals("utc", StringComparison.OrdinalIgnoreCase)) local = false;
            else if (OffsetPattern().Match(arg) is { Success: true } m)
            {
                var n = int.Parse(m.Groups[2].ValueSpan, Inv) * (m.Groups[1].Value == "-" ? -1 : 1);
                t = m.Groups[3].Value switch
                {
                    "ms" => t.AddMilliseconds(n),
                    "s" => t.AddSeconds(n),
                    "m" => t.AddMinutes(n),
                    "h" => t.AddHours(n),
                    "d" => t.AddDays(n),
                    "w" => t.AddDays(7.0 * n),
                    "M" => t.AddMonths(n),
                    _ => t.AddYears(n),
                };
            }
            else format ??= arg;
        }
        t = local ? t.ToLocalTime() : t.ToUniversalTime();
        return format?.ToLowerInvariant() switch
        {
            null or "iso" => local ? t.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", Inv) : t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", Inv),
            "rfc1123" => t.ToString("r", Inv),
            "unix" => t.ToUnixTimeSeconds().ToString(Inv),
            "unixms" => t.ToUnixTimeMilliseconds().ToString(Inv),
            "date" => t.ToString("yyyy-MM-dd", Inv),
            "time" => t.ToString("HH:mm:ss", Inv),
            _ => t.ToString(format, Inv),
        };
    }

    static string RandomDate(double maxSeconds, string[] args) =>
        FormatDate(DateTimeOffset.UtcNow.AddSeconds(Random.Shared.NextDouble() * maxSeconds), args);

    // ---- Ids ----

    const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    const string UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";
    const string AlphaNum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    const string Printable = AlphaNum + "!#$%&()*+,-./:;<=>?@[]^_~";

    /// <summary>48-bit millisecond time + 80 random bits in Crockford base32 (26 chars, sortable by time).</summary>
    static string Ulid()
    {
        Span<byte> b = stackalloc byte[16];
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--, ms >>= 8) b[i] = (byte)ms;
        RandomNumberGenerator.Fill(b[6..]);
        var v = new UInt128(BinaryPrimitives.ReadUInt64BigEndian(b), BinaryPrimitives.ReadUInt64BigEndian(b[8..]));
        Span<char> c = stackalloc char[26];
        for (var i = 25; i >= 0; i--, v >>= 5) c[i] = Crockford[(int)(v & 31)];
        return new string(c);
    }

    /// <summary><c>[algorithm] text</c>, from the raw remainder: the first word is the algorithm only when it names one and text follows.
    /// Text wholly wrapped in matching quotes is unquoted.</summary>
    static string Hash(string[] a)
    {
        var text = a.Length > 0 ? a[0] : "";
        var algo = "sha256";
        var space = text.AsSpan().IndexOfAny(" \t\r\n");
        if (space > 0 && text[..space].ToLowerInvariant() is ("md5" or "sha1" or "sha256" or "sha384" or "sha512") and var named)
            (algo, text) = (named, text[space..].TrimStart());
        var bytes = Encoding.UTF8.GetBytes(Unquote(text));
        return Convert.ToHexStringLower(algo switch
        {
#pragma warning disable CA5350, CA5351 // checksums users ask for by name, not security
            "md5" => MD5.HashData(bytes),
            "sha1" => SHA1.HashData(bytes),
#pragma warning restore CA5350, CA5351
            "sha256" => SHA256.HashData(bytes),
            "sha384" => SHA384.HashData(bytes),
            _ => SHA512.HashData(bytes),
        });
    }

    static string Unquote(string text) => text.Length >= 2 && text[0] is '"' or '\'' && text[^1] == text[0] ? text[1..^1] : text;

    /// <summary>The text of a one-text function: the raw remainder, unquoted when wholly in quotes.</summary>
    static string Text(string[] a) => a.Length > 0 ? Unquote(a[0]) : "";

    /// <summary><c>[algorithm] key text</c>: a key with spaces goes in quotes; the rest is the text, verbatim.</summary>
    static string Hmac(string[] a)
    {
        var m = HmacPattern().Match(a.Length > 0 ? a[0] : "");
        if (!m.Success) throw new ArgumentException("key and text expected", nameof(a));
        var (key, text) = (Encoding.UTF8.GetBytes(Unquote(m.Groups[2].Value)), Encoding.UTF8.GetBytes(Unquote(m.Groups[3].Value)));
        return Convert.ToHexStringLower(m.Groups[1].Value.ToLowerInvariant() switch
        {
#pragma warning disable CA5350 // asked for by name: older webhook signatures
            "sha1" => HMACSHA1.HashData(key, text),
#pragma warning restore CA5350
            "sha384" => HMACSHA384.HashData(key, text),
            "sha512" => HMACSHA512.HashData(key, text),
            _ => HMACSHA256.HashData(key, text),
        });
    }

    [GeneratedRegex("""^(?:(sha1|sha256|sha384|sha512)\s+)?("[^"]*"|'[^']*'|\S+)\s+(.+)$""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HmacPattern();

    static string Pick(string[] a) => a.Length == 0 ? throw new ArgumentException("no values", nameof(a)) : a[Random.Shared.Next(a.Length)];

    // NOTE: the bs/catch-phrase parts come from Bogus' protected word lists; a Bogus upgrade that renames them breaks the build, not runtime.
    sealed class CompanyWords : Company
    {
        public CompanyWords() => Category = "company"; // the data set category defaults to the class name
        public string Part(string list) => GetRandomArrayItem(list);
    }

    static string Image(string topic) => F.Image.LoremFlickrUrl(640, 480, topic);

    static List<FakeGenerator> Build()
    {
        var list = new List<FakeGenerator>();
        var category = "";
        void Cat(string name) => category = name;
        void Add(string name, string description, Func<string> run) => list.Add(new(name, category, "", description, "", _ => run()));
        void AddArgs(string name, string args, string placeholder, string description, Func<string[], string> run) =>
            list.Add(new(name, category, args, description, placeholder, run));

        Cat("IDs");
        Add("$guid", "Random UUID v4.", () => Guid.NewGuid().ToString());
        Add("$randomUUID", "Random UUID v4 (Postman name).", () => Guid.NewGuid().ToString());
        AddArgs("$uuid", "[v4|v7]", "v7", "UUID: v4 random (default) or v7 time-ordered.",
            a => (Arg(a, 0, "v4").ToLowerInvariant() switch { "v4" or "4" => Guid.NewGuid(), "v7" or "7" => Guid.CreateVersion7(), _ => throw new ArgumentException("version") }).ToString());
        Add("$ulid", "ULID: 26-char, time-sortable id.", Ulid);
        AddArgs("$nanoid", "[length]", "21", "URL-safe random id (default 21 chars).", a => RandomNumberGenerator.GetString(UrlAlphabet, Len(a, 0, 21)));

        Cat("Time");
        Add("$timestamp", "Unix time in seconds.", () => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(Inv));
        Add("$timestampMs", "Unix time in milliseconds.", () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(Inv));
        Add("$isoTimestamp", "Current UTC time, ISO 8601 with milliseconds.", () => FormatDate(DateTimeOffset.UtcNow, []));
        AddArgs("$now", "[format] [offset] [local]", "\"yyyy-MM-dd HH:mm\" -1d",
            "Current time, UTC unless local. Format: iso, rfc1123, unix, unixms, date, time or a .NET format; offset: -1d, +2h, 30m, 1w, -1M, 1y.",
            a => FormatDate(DateTimeOffset.UtcNow, a));
        AddArgs("$randomDatePast", "[format]", "iso", "Random time in the past year.", a => RandomDate(-365 * 86400.0, a));
        AddArgs("$randomDateFuture", "[format]", "iso", "Random time in the next year.", a => RandomDate(365 * 86400.0, a));
        AddArgs("$randomDateRecent", "[format]", "iso", "Random time in the past day.", a => RandomDate(-86400.0, a));
        Add("$randomWeekday", "Random weekday name.", () => F.Date.Weekday());
        Add("$randomMonth", "Random month name.", () => F.Date.Month());

        Cat("Numbers");
        AddArgs("$randomInt", "[min] [max]", "1 100", "Random integer, inclusive (default 0 to 1000).", a =>
        {
            var (min, max) = (Int(a, 0, 0), Int(a, 1, a.Length > 0 ? int.MaxValue : 1000));
            if (min > max) (min, max) = (max, min);
            return Random.Shared.NextInt64(min, (long)max + 1).ToString(Inv);
        });
        AddArgs("$randomFloat", "[min] [max] [decimals]", "0 100 2", "Random decimal number (default 0 to 1000, 2 decimals).", a =>
        {
            var (min, max, dec) = (Num(a, 0, 0), Num(a, 1, 1000), Math.Clamp(Int(a, 2, 2), 0, 15));
            return (min + Random.Shared.NextDouble() * (max - min)).ToString("F" + dec.ToString(Inv), Inv);
        });
        Add("$randomBoolean", "true or false.", () => Random.Shared.Next(2) == 0 ? "true" : "false");

        Cat("Text");
        AddArgs("$randomAlphaNumeric", "[length]", "8", "Random letters and digits (default 1 char).", a => F.Random.AlphaNumeric(Len(a, 0, 1)));
        AddArgs("$randomString", "[length]", "16", "Random printable characters (default 10).", a => RandomNumberGenerator.GetString(Printable, Len(a, 0, 10)));
        Add("$randomWord", "Random word.", () => F.Random.Word());
        AddArgs("$randomWords", "[count]", "3", "Random words.", a => a.Length > 0 ? F.Random.Words(Count(a, 0, 3)) : F.Random.Words());
        Add("$randomNoun", "Random noun.", () => F.Hacker.Noun());
        Add("$randomVerb", "Random verb.", () => F.Hacker.Verb());
        Add("$randomIngverb", "Random verb ending in -ing.", () => F.Hacker.IngVerb());
        Add("$randomAdjective", "Random adjective.", () => F.Hacker.Adjective());
        Add("$randomPhrase", "Random phrase.", () => F.Hacker.Phrase());
        Add("$randomAbbreviation", "Random abbreviation (e.g. SQL).", () => F.Hacker.Abbreviation());
        Add("$randomLoremWord", "Lorem ipsum word.", () => F.Lorem.Word());
        AddArgs("$randomLoremWords", "[count]", "3", "Lorem ipsum words (default 3).", a => string.Join(' ', F.Lorem.Words(Count(a, 0, 3))));
        Add("$randomLoremSentence", "Lorem ipsum sentence.", () => F.Lorem.Sentence());
        AddArgs("$randomLoremSentences", "[count]", "3", "Lorem ipsum sentences.", a => F.Lorem.Sentences(a.Length > 0 ? Count(a, 0, 3) : null));
        Add("$randomLoremParagraph", "Lorem ipsum paragraph.", () => F.Lorem.Paragraph());
        AddArgs("$randomLoremParagraphs", "[count]", "3", "Lorem ipsum paragraphs (default 3).", a => F.Lorem.Paragraphs(Count(a, 0, 3)));
        Add("$randomLoremText", "Lorem ipsum text.", () => F.Lorem.Text());
        Add("$randomLoremSlug", "Lorem ipsum slug (words-joined-by-dashes).", () => F.Lorem.Slug());
        AddArgs("$randomLoremLines", "[count]", "3", "Lorem ipsum lines.", a => F.Lorem.Lines(a.Length > 0 ? Count(a, 0, 3) : null));

        Cat("People");
        Add("$randomFirstName", "First name.", () => F.Name.FirstName());
        Add("$randomLastName", "Last name.", () => F.Name.LastName());
        Add("$randomFullName", "First and last name.", () => F.Name.FullName());
        Add("$randomNamePrefix", "Name prefix (Mr., Dr.).", () => F.Name.Prefix());
        Add("$randomNameSuffix", "Name suffix (Jr., PhD).", () => F.Name.Suffix());
        Add("$randomJobTitle", "Job title.", () => F.Name.JobTitle());
        Add("$randomJobArea", "Job area.", () => F.Name.JobArea());
        Add("$randomJobDescriptor", "Job descriptor.", () => F.Name.JobDescriptor());
        Add("$randomJobType", "Job type.", () => F.Name.JobType());
        Add("$randomPhoneNumber", "Phone number.", () => F.Phone.PhoneNumber());
        Add("$randomPhoneNumberExt", "Phone number with a country prefix.", () => F.Phone.PhoneNumber("##-###-###-####"));
        Add("$randomEmail", "Email address.", () => F.Internet.Email());
        Add("$randomExampleEmail", "Email address at an example domain.", () => F.Internet.ExampleEmail());
        Add("$randomUserName", "Username.", () => F.Internet.UserName());
        AddArgs("$randomPassword", "[length]", "16", "Password (default 15 chars).", a => F.Internet.Password(Math.Max(1, Len(a, 0, 15))));
        Add("$randomAvatarImage", "Avatar image URL.", () => F.Internet.Avatar());

        Cat("Internet");
        Add("$randomIP", "IPv4 address.", () => F.Internet.Ip());
        Add("$randomIPV6", "IPv6 address.", () => F.Internet.Ipv6());
        Add("$randomMACAddress", "MAC address.", () => F.Internet.Mac());
        Add("$randomUrl", "URL.", () => F.Internet.Url());
        Add("$randomDomainName", "Domain name.", () => F.Internet.DomainName());
        Add("$randomDomainSuffix", "Domain suffix (com, net).", () => F.Internet.DomainSuffix());
        Add("$randomDomainWord", "Domain word.", () => F.Internet.DomainWord());
        Add("$randomProtocol", "http or https.", () => F.Internet.Protocol());
        Add("$randomUserAgent", "Browser user agent.", () => F.Internet.UserAgent());
        Add("$randomLocale", "Locale code.", () => F.Random.RandomLocale());
        Add("$randomSemver", "Semantic version (1.2.3).", () => F.System.Semver());
        Add("$randomHexColor", "Hex colour (#a1b2c3).", () => F.Internet.Color());
        Add("$randomColor", "Colour name.", () => F.Commerce.Color());

        Cat("Places");
        Add("$randomAddress", "Full street address.", () => F.Address.FullAddress());
        Add("$randomStreetAddress", "Street address.", () => F.Address.StreetAddress());
        Add("$randomStreetName", "Street name.", () => F.Address.StreetName());
        Add("$randomCity", "City.", () => F.Address.City());
        Add("$randomState", "State.", () => F.Address.State());
        Add("$randomZipCode", "Zip / postal code.", () => F.Address.ZipCode());
        Add("$randomCountry", "Country.", () => F.Address.Country());
        Add("$randomCountryCode", "Two-letter country code.", () => F.Address.CountryCode());
        Add("$randomLatitude", "Latitude.", () => S(F.Address.Latitude()));
        Add("$randomLongitude", "Longitude.", () => S(F.Address.Longitude()));

        Cat("Commerce");
        Add("$randomProduct", "Product.", () => F.Commerce.Product());
        Add("$randomProductName", "Product name.", () => F.Commerce.ProductName());
        Add("$randomProductAdjective", "Product adjective.", () => F.Commerce.ProductAdjective());
        Add("$randomProductMaterial", "Product material.", () => F.Commerce.ProductMaterial());
        Add("$randomDepartment", "Store department.", () => F.Commerce.Department());
        Add("$randomPrice", "Price (e.g. 42.99).", () => F.Commerce.Price());
        Add("$randomCompanyName", "Company name.", () => F.Company.CompanyName());
        Add("$randomCompanySuffix", "Company suffix (LLC, Inc).", () => F.Company.CompanySuffix());
        Add("$randomBs", "Business buzz phrase.", () => F.Company.Bs());
        Add("$randomBsAdjective", "Business adjective.", () => Co.Part("bs_adjective"));
        Add("$randomBsBuzz", "Business buzz verb.", () => Co.Part("bs_verb"));
        Add("$randomBsNoun", "Business noun.", () => Co.Part("bs_noun"));
        Add("$randomCatchPhrase", "Catchphrase.", () => F.Company.CatchPhrase());
        Add("$randomCatchPhraseAdjective", "Catchphrase adjective.", () => Co.Part("adjective"));
        Add("$randomCatchPhraseDescriptor", "Catchphrase descriptor.", () => Co.Part("descriptor"));
        Add("$randomCatchPhraseNoun", "Catchphrase noun.", () => Co.Part("noun"));

        Cat("Finance");
        Add("$randomCurrencyCode", "ISO currency code.", () => F.Finance.Currency().Code);
        Add("$randomCurrencyName", "Currency name.", () => F.Finance.Currency().Description);
        Add("$randomCurrencySymbol", "Currency symbol.", () => F.Finance.Currency(includeFundCodes: false).Symbol is { Length: > 0 } s ? s : "$");
        Add("$randomBankAccount", "8-digit bank account number.", () => F.Finance.Account());
        Add("$randomBankAccountName", "Bank account name.", () => F.Finance.AccountName());
        Add("$randomBankAccountIban", "IBAN.", () => F.Finance.Iban());
        Add("$randomBankAccountBic", "BIC / SWIFT code.", () => F.Finance.Bic());
        Add("$randomCreditCardNumber", "Luhn-valid test card number (test data only).", () => F.Finance.CreditCardNumber());
        Add("$randomCreditCardMask", "Last four card digits.", () => F.Random.ReplaceNumbers("####"));
        Add("$randomTransactionType", "Transaction type.", () => F.Finance.TransactionType());
        Add("$randomBitcoin", "Bitcoin address.", () => F.Finance.BitcoinAddress());

        Cat("Database");
        Add("$randomDatabaseColumn", "Database column name.", () => F.Database.Column());
        Add("$randomDatabaseType", "Database column type.", () => F.Database.Type());
        Add("$randomDatabaseCollation", "Database collation.", () => F.Database.Collation());
        Add("$randomDatabaseEngine", "Database engine.", () => F.Database.Engine());

        Cat("Files");
        Add("$randomFileName", "File name.", () => F.System.FileName());
        Add("$randomFileType", "File type.", () => F.System.FileType());
        Add("$randomFileExt", "File extension.", () => F.System.FileExt());
        Add("$randomCommonFileName", "Common file name.", () => F.System.CommonFileName());
        Add("$randomCommonFileType", "Common file type.", () => F.System.CommonFileType());
        Add("$randomCommonFileExt", "Common file extension.", () => F.System.CommonFileExt());
        Add("$randomFilePath", "File path.", () => F.System.FilePath());
        Add("$randomDirectoryPath", "Directory path.", () => F.System.DirectoryPath());
        Add("$randomMimeType", "MIME type.", () => F.System.MimeType());

        Cat("Images");
        Add("$randomImageUrl", "Image URL.", () => F.Image.PicsumUrl());
        Add("$randomImageDataUri", "Small SVG image as a data URI.", () => F.Image.DataUri(64, 64));
        foreach (var (name, topic) in new[]
        {
            ("Abstract", "abstract"), ("Animals", "animals"), ("Business", "business"), ("Cats", "cats"), ("City", "city"),
            ("Food", "food"), ("Nightlife", "nightlife"), ("Fashion", "fashion"), ("People", "people"), ("Nature", "nature"),
            ("Sports", "sports"), ("Transport", "transport"),
        })
            Add($"$random{name}Image", $"Image URL ({topic}).", () => Image(topic));

        Cat("Input");
        // Never generated: VariableContext resolves it to the user's answer (Prompts), so Run throws and Generate returns null.
        AddArgs(Prompts.Name, "\"Label\" [default=value] [secret] [remember]", "\"Label\"",
            "Asks for a value when the request is sent (one-time code, password).", _ => throw new ArgumentException("asked at send time"));

        Cat("Other");
        AddArgs("$randomBase64", "[bytes]", "16", "Base64 of random bytes (default 16).", a => Convert.ToBase64String(RandomNumberGenerator.GetBytes(Len(a, 0, 16))));
        AddArgs("$hash", "[md5|sha1|sha256|sha384|sha512] text", "sha256 \"text\"", "Hex hash of the text (default sha256).", Hash);
        AddArgs("$hmac", "[sha1|sha256|sha384|sha512] key text", "sha256 \"key\" \"text\"", "Hex HMAC of the text with the key (default sha256).", Hmac);
        AddArgs("$base64", "text", "\"user:password\"", "The text as Base64 (UTF-8).", a => Convert.ToBase64String(Encoding.UTF8.GetBytes(Text(a))));
        AddArgs("$urlEncode", "text", "\"a b&c\"", "The text percent-encoded for a URL or form value.", a => Uri.EscapeDataString(Text(a)));
        AddArgs("$jsonEscape", "text", "\"text\"", "The text escaped for use inside a JSON string.", a => System.Text.Json.JsonEncodedText.Encode(Text(a), System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
        AddArgs("$totp", "secret|otpauth-uri", "JBSWY3DPEHPK3PXP", "Current TOTP code for a base32 secret or an otpauth:// URI.", a => Tools.Otp.Current(Arg(a, 0, "")));
        AddArgs("$randomEnum", "value…", "\"a\" \"b\" \"c\"", "One of the given values.", Pick);
        return list;
    }
}
