using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>GUIDs in results: uuid / guid / uniqueidentifier columns, 16-byte BLOB GUIDs shown, copied and exported as their text.</summary>
public sealed class SqlGuidTests
{
    static readonly Guid Id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    [Theory]
    [InlineData("uuid")]
    [InlineData("UUID")]
    [InlineData("guid")]
    [InlineData("UniqueIdentifier")]
    public void Guid_type_names_are_uuid_columns(string type) => Assert.Equal(SqlKind.Uuid, SqlTypes.KindOf(type));

    [Theory]
    [InlineData("", "id", SqlKind.Uuid)]
    [InlineData("BLOB", "customer_id", SqlKind.Uuid)]
    [InlineData("blob · key", "orderId", SqlKind.Uuid)]
    [InlineData("", "ID", SqlKind.Uuid)]
    [InlineData("integer", "id", SqlKind.Number)]
    [InlineData("text", "id", SqlKind.Text)]
    [InlineData("BLOB", "photo", SqlKind.Binary)]
    [InlineData("", "valid", SqlKind.Text)]
    public void Id_named_columns_without_a_type_hold_guids(string type, string name, SqlKind kind) => Assert.Equal(kind, SqlTypes.KindOf(type, name));

    [Fact]
    public void A_16_byte_blob_in_a_guid_column_shows_copies_and_exports_as_its_guid()
    {
        var blob = Id.ToByteArray(); // .NET layout, as Microsoft.Data.Sqlite writes a Guid
        Assert.Equal(SqlKind.Uuid, SqlTypes.KindOf(blob, SqlKind.Uuid));
        Assert.Equal(SqlKind.Binary, SqlTypes.KindOf(new byte[8], SqlKind.Uuid)); // other sizes stay binary
        Assert.Equal(SqlKind.Binary, SqlTypes.KindOf(blob, SqlKind.Binary));
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", SqlTypes.Display(blob, SqlKind.Uuid));
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", SqlTypes.Text(blob, SqlKind.Uuid));
        Assert.Equal("0F8FAD5B-D9CB-469F-A165-70867728950E", SqlTypes.Display("0F8FAD5B-D9CB-469F-A165-70867728950E", SqlKind.Uuid)); // text as it is

        object?[][] rows = [[blob, "a"]];
        Assert.Equal("id,name\r\n0f8fad5b-d9cb-469f-a165-70867728950e,a\r\n", SqlValues.ToCsv(["id", "name"], [SqlKind.Uuid, SqlKind.Text], rows));
        Assert.Contains("\"id\": \"0f8fad5b-d9cb-469f-a165-70867728950e\"", SqlValues.ToJson(["id", "name"], [SqlKind.Uuid, SqlKind.Text], rows));
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e\ta\n", SqlValues.ToTsv(["id", "name"], rows, header: false, kinds: [SqlKind.Uuid, SqlKind.Text]));

        // Sorted as text: by the GUID string, not by bytes.
        var low = Guid.Parse("00000000-0000-0000-0000-0000000000ff").ToByteArray();
        Assert.True(SqlTypes.Compare(low, blob, SqlKind.Uuid) < 0);
        Assert.True(SqlTypes.Compare("b", blob, SqlKind.Uuid) > 0);
    }
}
