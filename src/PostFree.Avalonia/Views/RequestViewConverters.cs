using System.Globalization;
using Avalonia.Data.Converters;
using PostFree.Core.Model;
using PostFree.Desktop.Converters;

namespace PostFree.Desktop.Views;

/// <summary>Converters of the request editor.</summary>
public static class RequestViewConverters
{
    static readonly MethodBrushConverter Method = new();

    /// <summary>(Method, Kind) → method brush key: GraphQL requests use the GQL color whatever their method.</summary>
    public static IMultiValueConverter MethodTint { get; } = new FuncMultiValueConverter<object?, object>(values =>
    {
        var list = values.ToList();
        return list is [_, RequestKind.GraphQL] ? "MethodGqlBrush" : Method.Convert(list.FirstOrDefault(), typeof(string), null, CultureInfo.InvariantCulture);
    });
}
