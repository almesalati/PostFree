using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace PostFree.Desktop.Views;

public partial class PullRequestDetailView : UserControl
{
    public static readonly IValueConverter ShortSha = new FuncValueConverter<string?, string>(sha => sha is { Length: > 7 } ? sha[..7] : sha ?? "");

    public PullRequestDetailView() => InitializeComponent();
}
