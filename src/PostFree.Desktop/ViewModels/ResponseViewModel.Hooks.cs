using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

public sealed partial class ResponseViewModel
{
    /// <summary>Called by the request tab once a send completed (this is the new response). Placeholder for response history.</summary>
    public void OnSent(RequestItem request, string resolvedUrl, RunResult result) { }
}
