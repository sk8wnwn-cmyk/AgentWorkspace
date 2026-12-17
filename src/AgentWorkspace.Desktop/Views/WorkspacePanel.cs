using System.Windows.Controls;

namespace AgentWorkspace.Desktop.Views;

// A transient view occupies the page column. It never owns an HWND.
public class WorkspacePanel : UserControl
{
    public event EventHandler? Closed;

    public void Close() => Closed?.Invoke(this, EventArgs.Empty);
}
