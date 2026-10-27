namespace PostFree.Desktop.Views;

/// <summary>Manual merge of one conflicted file. DataContext: a <see cref="ViewModels.MergeViewModel"/>; Save closes it.</summary>
public partial class MergeWindow : ToolWindow
{
    public MergeWindow()
    {
        InitializeComponent();
        CloseOnEscape = false; // Esc in the result editor shouldn't drop a hand-made merge
    }
}
