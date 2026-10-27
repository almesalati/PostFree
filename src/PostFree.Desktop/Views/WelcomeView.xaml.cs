using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Data;

namespace PostFree.Desktop.Views;

public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();

    /// <summary>Workspace path → its folder name (card title).</summary>
    public static IValueConverter FolderName { get; } = new FolderNameConverter();

    sealed class FolderNameConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is string path ? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) : "";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
