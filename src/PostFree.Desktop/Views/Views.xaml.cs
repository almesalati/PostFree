using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

// Views with no logic of their own: XAML + bindings only.

public partial class RequestView : UserControl { public RequestView() => InitializeComponent(); }
public partial class ResponseView : UserControl { public ResponseView() => InitializeComponent(); }
public partial class WebSocketView : UserControl { public WebSocketView() => InitializeComponent(); }
public partial class GrpcView : UserControl { public GrpcView() => InitializeComponent(); }
public partial class FolderView : UserControl { public FolderView() => InitializeComponent(); }
public partial class EnvironmentsView : UserControl { public EnvironmentsView() => InitializeComponent(); }
public partial class AuthEditor : UserControl { public AuthEditor() => InitializeComponent(); }
public partial class ScriptsView : UserControl { public ScriptsView() => InitializeComponent(); }
public partial class CookieManagerWindow : FluentWindow { public CookieManagerWindow() => InitializeComponent(); }
