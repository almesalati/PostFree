using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Document content of a tab: remote-change bar and presence banner around the tab's view. DataContext: the TabViewModel.</summary>
public partial class DocumentChrome : UserControl
{
    /// <summary>For the XAML previewer only.</summary>
    public DocumentChrome() => InitializeComponent();

    /// <summary>
    /// The tab's view is created here once, as a control: content shown through a data template is rebuilt each time its
    /// presenter is re-attached, and Dock re-attaches a document on every activation (DockShell keeps one chrome per tab).
    /// </summary>
    public DocumentChrome(TabViewModel tab) : this()
    {
        DataContext = tab;
        Body.Content = ViewMap.Create(tab);
    }
}
