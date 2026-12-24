# Dynamic variables

Dynamic variables generate a value when a request is sent: ids, timestamps, random numbers, fake names and addresses, hashes. They start with `$`: `{{$guid}}`, `{{$randomInt 1 10}}`. They work everywhere normal variables do (see [Variables and environments](variables.md)).

## Rules

- **Fresh per occurrence.** Every occurrence generates a new value: `{{$guid}}` twice in one body gives two different ids.
- **Arguments** follow the name, separated by spaces: `{{$randomInt 1 100}}`. Wrap an argument in double or single quotes to keep spaces in it: `{{$now "yyyy-MM-dd HH:mm" -1d}}`. There are no escapes inside quotes, and an argument can't contain `{` or `}`.
- **Variables in arguments** are resolved first: `{{$randomInt 1 {{max}}}}` uses the value of `max`.
- **Names are case-insensitive**: `{{$GUID}}` works too.
- **Invalid use is left alone.** An unknown name, or arguments that don't apply (a bad date format, a count that isn't a number), leaves the token in the text as written. A `$name` that isn't a dynamic variable is looked up as an ordinary variable with that name.
- **Limits.** Counts above 1,000, lengths above 65,536, and results longer than 65,536 characters leave the token as written.

## Finding them in the app

- Right-click in a key-value cell or a code editor and choose **Insert variable > Fake data…** for a searchable list of every dynamic variable, grouped by category, each with its arguments, description and a sample value. Picking one inserts it with its example arguments selected for editing.
- Hover a dynamic variable in an editor to see its description and a sample generated with its own arguments, or "These arguments don't apply; the token is sent as-is."

## Reference

Arguments in `[brackets]` are optional.

### IDs

| Variable | Arguments | Produces |
|---|---|---|
| `$guid` | | Random UUID v4. |
| `$randomUUID` | | Random UUID v4 (Postman's name). |
| `$uuid` | `[v4\|v7]` | UUID: v4 random (default) or v7 time-ordered. `4` and `7` work too. |
| `$ulid` | | ULID: 26 characters, sortable by time. |
| `$nanoid` | `[length]` | URL-safe random id, 21 characters by default. |

### Time

| Variable | Arguments | Produces |
|---|---|---|
| `$timestamp` | | Unix time in seconds. |
| `$timestampMs` | | Unix time in milliseconds. |
| `$isoTimestamp` | | Current UTC time in ISO 8601 with milliseconds, e.g. `2026-10-27T14:03:12.345Z`. |
| `$now` | `[format] [offset…] [local\|utc]` | Current time, formatted. See [Time formats and offsets](#time-formats-and-offsets). |
| `$randomDatePast` | `[format]` | Random time in the past year. |
| `$randomDateFuture` | `[format]` | Random time in the next year. |
| `$randomDateRecent` | `[format]` | Random time in the past day. |
| `$randomWeekday` | | Random weekday name. |
| `$randomMonth` | | Random month name. |

### Numbers

| Variable | Arguments | Produces |
|---|---|---|
| `$randomInt` | `[min] [max]` | Random integer, inclusive. Without arguments 0 to 1000; with only `min`, up to the largest 32-bit integer. If `min` is greater than `max` they are swapped. |
| `$randomFloat` | `[min] [max] [decimals]` | Random decimal number, 0 to 1000 with 2 decimals by default (0 to 15 decimals). |
| `$randomBoolean` | | `true` or `false`. |

### Text

| Variable | Arguments | Produces |
|---|---|---|
| `$randomAlphaNumeric` | `[length]` | Random letters and digits, 1 character by default. |
| `$randomString` | `[length]` | Random printable characters (letters, digits and punctuation), 10 by default. |
| `$randomWord` | | Random word. |
| `$randomWords` | `[count]` | Random words. |
| `$randomNoun` | | Random noun. |
| `$randomVerb` | | Random verb. |
| `$randomIngverb` | | Random verb ending in -ing. |
| `$randomAdjective` | | Random adjective. |
| `$randomPhrase` | | Random phrase. |
| `$randomAbbreviation` | | Random abbreviation (e.g. SQL). |
| `$randomLoremWord` | | Lorem ipsum word. |
| `$randomLoremWords` | `[count]` | Lorem ipsum words, 3 by default. |
| `$randomLoremSentence` | | Lorem ipsum sentence. |
| `$randomLoremSentences` | `[count]` | Lorem ipsum sentences. |
| `$randomLoremParagraph` | | Lorem ipsum paragraph. |
| `$randomLoremParagraphs` | `[count]` | Lorem ipsum paragraphs, 3 by default. |
| `$randomLoremText` | | Lorem ipsum text. |
| `$randomLoremSlug` | | Lorem ipsum slug (words-joined-by-dashes). |
| `$randomLoremLines` | `[count]` | Lorem ipsum lines. |

### People

| Variable | Arguments | Produces |
|---|---|---|
| `$randomFirstName` | | First name. |
| `$randomLastName` | | Last name. |
| `$randomFullName` | | First and last name. |
| `$randomNamePrefix` | | Name prefix (Mr., Dr.). |
| `$randomNameSuffix` | | Name suffix (Jr., PhD). |
| `$randomJobTitle` | | Job title. |
| `$randomJobArea` | | Job area. |
| `$randomJobDescriptor` | | Job descriptor. |
| `$randomJobType` | | Job type. |
| `$randomPhoneNumber` | | Phone number. |
| `$randomPhoneNumberExt` | | Phone number with a country prefix. |
| `$randomEmail` | | Email address. |
| `$randomExampleEmail` | | Email address at an example domain. |
| `$randomUserName` | | Username. |
| `$randomPassword` | `[length]` | Password, 15 characters by default. |
| `$randomAvatarImage` | | Avatar image URL. |

### Internet

| Variable | Arguments | Produces |
|---|---|---|
| `$randomIP` | | IPv4 address. |
| `$randomIPV6` | | IPv6 address. |
| `$randomMACAddress` | | MAC address. |
| `$randomUrl` | | URL. |
| `$randomDomainName` | | Domain name. |
| `$randomDomainSuffix` | | Domain suffix (com, net). |
| `$randomDomainWord` | | Domain word. |
| `$randomProtocol` | | `http` or `https`. |
| `$randomUserAgent` | | Browser user agent. |
| `$randomLocale` | | Locale code. |
| `$randomSemver` | | Semantic version (1.2.3). |
| `$randomHexColor` | | Hex colour (#a1b2c3). |
| `$randomColor` | | Colour name. |

### Places

| Variable | Arguments | Produces |
|---|---|---|
| `$randomAddress` | | Full street address. |
| `$randomStreetAddress` | | Street address. |
| `$randomStreetName` | | Street name. |
| `$randomCity` | | City. |
| `$randomState` | | State. |
| `$randomZipCode` | | Zip / postal code. |
| `$randomCountry` | | Country. |
| `$randomCountryCode` | | Two-letter country code. |
| `$randomLatitude` | | Latitude. |
| `$randomLongitude` | | Longitude. |

### Commerce

| Variable | Arguments | Produces |
|---|---|---|
| `$randomProduct` | | Product. |
| `$randomProductName` | | Product name. |
| `$randomProductAdjective` | | Product adjective. |
| `$randomProductMaterial` | | Product material. |
| `$randomDepartment` | | Store department. |
| `$randomPrice` | | Price (e.g. 42.99). |
| `$randomCompanyName` | | Company name. |
| `$randomCompanySuffix` | | Company suffix (LLC, Inc). |
| `$randomBs` | | Business buzz phrase. |
| `$randomBsAdjective` | | Business adjective. |
| `$randomBsBuzz` | | Business buzz verb. |
| `$randomBsNoun` | | Business noun. |
| `$randomCatchPhrase` | | Catchphrase. |
| `$randomCatchPhraseAdjective` | | Catchphrase adjective. |
| `$randomCatchPhraseDescriptor` | | Catchphrase descriptor. |
| `$randomCatchPhraseNoun` | | Catchphrase noun. |

### Finance

| Variable | Arguments | Produces |
|---|---|---|
| `$randomCurrencyCode` | | ISO currency code. |
| `$randomCurrencyName` | | Currency name. |
| `$randomCurrencySymbol` | | Currency symbol. |
| `$randomBankAccount` | | 8-digit bank account number. |
| `$randomBankAccountName` | | Bank account name. |
| `$randomBankAccountIban` | | IBAN. |
| `$randomBankAccountBic` | | BIC / SWIFT code. |
| `$randomCreditCardNumber` | | Luhn-valid test card number (test data only). |
| `$randomCreditCardMask` | | Four random digits, as the last four digits of a card. |
| `$randomTransactionType` | | Transaction type. |
| `$randomBitcoin` | | Bitcoin address. |

### Database

| Variable | Arguments | Produces |
|---|---|---|
| `$randomDatabaseColumn` | | Database column name. |
| `$randomDatabaseType` | | Database column type. |
| `$randomDatabaseCollation` | | Database collation. |
| `$randomDatabaseEngine` | | Database engine. |

### Files

| Variable | Arguments | Produces |
|---|---|---|
| `$randomFileName` | | File name. |
| `$randomFileType` | | File type. |
| `$randomFileExt` | | File extension. |
| `$randomCommonFileName` | | Common file name. |
| `$randomCommonFileType` | | Common file type. |
| `$randomCommonFileExt` | | Common file extension. |
| `$randomFilePath` | | File path. |
| `$randomDirectoryPath` | | Directory path. |
| `$randomMimeType` | | MIME type. |

### Images

| Variable | Arguments | Produces |
|---|---|---|
| `$randomImageUrl` | | Image URL. |
| `$randomImageDataUri` | | Small (64×64) SVG image as a data URI. |
| `$randomAbstractImage` | | Image URL (abstract), 640×480. |
| `$randomAnimalsImage` | | Image URL (animals), 640×480. |
| `$randomBusinessImage` | | Image URL (business), 640×480. |
| `$randomCatsImage` | | Image URL (cats), 640×480. |
| `$randomCityImage` | | Image URL (city), 640×480. |
| `$randomFoodImage` | | Image URL (food), 640×480. |
| `$randomNightlifeImage` | | Image URL (nightlife), 640×480. |
| `$randomFashionImage` | | Image URL (fashion), 640×480. |
| `$randomPeopleImage` | | Image URL (people), 640×480. |
| `$randomNatureImage` | | Image URL (nature), 640×480. |
| `$randomSportsImage` | | Image URL (sports), 640×480. |
| `$randomTransportImage` | | Image URL (transport), 640×480. |

### Input

| Variable | Arguments | Produces |
|---|---|---|
| `$prompt` | `"Label" [type] [default=value] [options="a,b"] [secret] [remember]` | A value you type when the request is sent. See [Prompt](#prompt). |

### Other

| Variable | Arguments | Produces |
|---|---|---|
| `$randomBase64` | `[bytes]` | Base64 of random bytes, 16 bytes by default. |
| `$hmac` | `[sha1\|sha256\|sha384\|sha512] key text` | Lower-case hex HMAC of the text, SHA-256 by default. A key with spaces goes in quotes. |
| `$base64` | `text` | The text as Base64 (UTF-8). |
| `$urlEncode` | `text` | The text percent-encoded, for a URL or form value. |
| `$jsonEscape` | `text` | The text escaped for use inside a JSON string (quotes, line breaks). |
| `$hash` | `[md5\|sha1\|sha256\|sha384\|sha512] text` | Lower-case hex hash of the text, SHA-256 by default. See below. |
| `$randomEnum` | `value…` | One of the given values, picked at random: `{{$randomEnum "red" "green" "blue"}}`. Without values the token is left as written. |

`$hash` takes the rest of the token as its text, exactly as written (spaces kept). The first word is taken as the algorithm only when it names one and text follows it. Text wholly wrapped in matching quotes is unquoted: `{{$hash md5 "hello world"}}` hashes `hello world`. Text is hashed as UTF-8.

`$hmac`, `$base64`, `$urlEncode` and `$jsonEscape` read their text the same way. The text can hold variables: `{{$base64 {{user}}:{{password}}}}`, `{"note": "{{$jsonEscape {{note}}}}"}`. A value that itself contains `{` or `}` can't be passed this way; use a script for it.

## Using one value in several places

Each token generates its own value. To use the same one more than once, give it a name with `as`:

```json
{ "id": "{{$guid as orderId}}", "callback": "https://example.com/orders/{{$guid as orderId}}" }
```

Every `{{$guid as orderId}}` in the request is the same value, and the next send makes a new one. The value is also the local variable `orderId`: tests read it with `pf.variables.get("orderId")`, and in a collection run later requests can use `{{orderId}}`. Within the request itself, repeat the whole token, since `{{orderId}}` is only known once the token has been filled in. Names take letters, digits, `_`, `-` and `.`. The text functions above and `$prompt` can't be named.

## Time formats and offsets

`$now`, `$randomDatePast`, `$randomDateFuture` and `$randomDateRecent` take any of these arguments, in any order:

| Argument | Meaning |
|---|---|
| `iso` (default) | ISO 8601 with milliseconds: `2026-10-27T14:03:12.345Z` in UTC, or with the local UTC offset (`+02:00`) when `local`. |
| `rfc1123` | `Tue, 27 Oct 2026 14:03:12 GMT` |
| `unix` | Unix seconds. |
| `unixms` | Unix milliseconds. |
| `date` | `2026-10-27` |
| `time` | `14:03:12` |
| any other text | A .NET custom date format, such as `"yyyy-MM-dd HH:mm"` or `dd/MM/yyyy`. Quote it if it contains spaces. |
| offset | `[+\|-]<number><unit>` with unit `ms`, `s`, `m` (minutes), `h`, `d`, `w`, `M` (months) or `y`, for example `-1d`, `+2h`, `30m`, `-1M`. Several offsets add up. |
| `local` / `utc` | Use local time or UTC (the default). |

Examples:

```text
{{$now}}                          2026-10-27T14:03:12.345Z
{{$now date -1d}}                 2026-10-26
{{$now unix +1h}}                 Unix seconds one hour from now
{{$now "yyyy-MM-dd HH:mm" local}} 2026-10-27 16:03
{{$randomDatePast date}}          a date within the last year
```

## Prompt

`{{$prompt}}` asks you for a value when the request is sent: a one-time code, a password you don't want to store, an order number.

```text
{{$prompt "One-time code"}}
{{$prompt "Password" secret}}
{{$prompt "Order id" default=1001 remember}}
```

| Part | Meaning |
|---|---|
| `"Label"` | The field's label in the dialog (double or single quotes). The first argument that isn't an option is the label; without one the label is `Value`. |
| `default=value` | The field's starting value. Quote the value if it has spaces: `default="two words"`. |
| `secret` | The field is a password box, the answer is never remembered, and it is masked wherever it would be shown. |
| `remember` | Offer a **Remember** checkbox (checked by default) that keeps the answer for next time. Ignored for secret prompts. In a SQL query every non-secret prompt is remembered. |
| type | The field's editor and check: `text` (default), `number`, `int`, `date` (a date picker), `datetime` (`yyyy-MM-dd HH:mm`), `bool` (a checkbox, `true`/`false`), `list` with `options=`, `raw`. Written after the label (`"Since" date`) or as `type=date`. In a request the answer is sent as text; in a [SQL query](databases.md#values-asked-when-a-query-runs) it becomes a literal of the type. |
| `options="a,b,c"` | A drop-down of these choices (makes the prompt a `list`). |

Other arguments are ignored.

### When the dialog appears

Before a request is sent, PostFree collects every distinct `$prompt` the request would resolve: in the URL, headers, body, auth (including auth inherited from folders and the collection), and for WebSocket and gRPC requests their own fields. Prompts inside variable values (`{{otp}}` where `otp` is `{{$prompt "OTP"}}`) are found too. The same label used in several places is one field.

If there are any, a **Values for <request name>** dialog shows one field per prompt, pre-filled with the remembered answer or the default. **Send** (Enter) sends with those values; **Cancel** (Esc) aborts the send, which shows "Request cancelled."

- HTTP and GraphQL: asked on every send, including **Send and download** and each request of a collection run.
- WebSocket: asked when connecting, and when sending a message that contains a prompt.
- gRPC: asked when invoking, and when sending a stream message that contains a prompt.

Answers apply to that send only.

### Remembered answers

For a `remember` prompt, a checked **Remember** box saves the answer in the workspace's `.postfree/state.json` (local, never committed) and pre-fills it next time. Unchecking it forgets the saved answer.

### Secret answers

Secret answers are replaced with `••••••••` in the request URL recorded with the response, in console output, in error messages, in the WebSocket log and in the gRPC timeline. PostFree keeps the secret answers of the session in memory to do this, so after a restart a value is masked again from the time it is typed again.

### Where prompts can't be answered

Runs that have no one to ask, such as monitors run by the server, fail a request that needs a prompt with "This request needs user input ({{$prompt}}): <labels>". A prompt that is never answered, for example in a code snippet, stays in the text as written.
