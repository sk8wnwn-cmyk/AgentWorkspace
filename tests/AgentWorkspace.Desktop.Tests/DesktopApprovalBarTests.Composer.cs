using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputMode = AgentWorkspace.Domain.InputMode;
using AgentWorkspace.Contracts;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Views;
using AgentWorkspace.Domain;
using Xunit;
using static AgentWorkspace.Desktop.Tests.WpfTestHost;

namespace AgentWorkspace.Desktop.Tests;

public sealed partial class DesktopApprovalBarTests
{
    [Theory]
    [InlineData(InputMode.NewTask, true, false)]
    [InlineData(InputMode.Discussion, false, false)]
    [InlineData(InputMode.Supplement, false, true)]
    [InlineData(InputMode.Discussion, true, true)]
    [InlineData(InputMode.NewTask, false, false)]
    [InlineData(InputMode.Supplement, true, false)]
    public void ComposerClearsBeforeReceiptAndProtectsNewDraft(InputMode mode, bool accepted, bool switchGroups)
    {
        RunOnWpfSta(_ =>
        {
            var first = new ChatGroup { Name = "发送群" };
            var other = new ChatGroup { Name = "其他群" };
            var state = new WorkspaceState { Groups = [first, other] };
            if (mode == InputMode.Supplement)
            {
                var run = new CollaborationRun { GroupId = first.Id, Status = RunStatus.Running };
                first.ActiveRunId = run.Id;
                state.Runs.Add(run);
            }
            var receipt = new TaskCompletionSource<bool>();
            SendMessageRequest? sent = null;
            var client = new ApprovalClient(new(state, [], [], false))
            {
                SendHandler = request => { sent = request; return receipt.Task; }
            };
            using var shell = new ShellViewModel(client, Path.Combine(Path.GetTempPath(), "AgentWorkspace-tests", Guid.NewGuid().ToString("N")));
            shell.InitializeAsync().GetAwaiter().GetResult();
            shell.OpenGroupCommand.Execute(first);
            shell.RefreshAsync().GetAwaiter().GetResult();
            var view = new ChatView { DataContext = shell.ChatPage };
            var window = new Window { Content = view, Width = 790, Height = 600, ShowInTaskbar = false };
            window.Show();
            try
            {
                Layout(view);
                var composer = (TextBox)view.FindName("Composer");
                var submit = (Button)view.FindName("Submit");
                shell.SendMode = mode;
                shell.QuotedMessage = new MessageItemViewModel(new ChatMessage { Id = "quoted", GroupId = first.Id, Content = "原话", Kind = MessageKind.User }, state);
                composer.Text = "测试发送";
                Layout(view);
                Assert.True(submit.Command.CanExecute(null));
                if (mode == InputMode.NewTask)
                {
                    var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer),
                        Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    composer.RaiseEvent(enter);
                    Assert.True(enter.Handled);
                }
                else submit.Command.Execute(null);
                Layout(view);
                Assert.False(receipt.Task.IsCompleted);
                Assert.Equal("测试发送", sent?.Content);
                Assert.Equal("quoted", sent?.ReplyToId);
                Assert.Equal(mode, sent?.Mode);
                Assert.Empty(composer.Text);
                Assert.Null(shell.QuotedMessage);
                Assert.False(submit.Command.CanExecute(null));
                if (switchGroups)
                {
                    shell.OpenGroupCommand.Execute(other);
                    shell.Draft = "另一群的草稿";
                    shell.OpenGroupCommand.Execute(first);
                    Assert.Empty(shell.Draft);
                    shell.OpenGroupCommand.Execute(other);
                }
                else if (mode == InputMode.NewTask)
                {
                    // The next draft may be identical to the message in flight.
                    composer.Text = accepted ? "测试发送" : "下一条草稿";
                }
                if (accepted) receipt.SetResult(true);
                else receipt.SetException(new DomainException("Rejected", "消息被拒绝"));
                Layout(view);
                Assert.True(shell.SendCommand.ExecutionTask!.IsCompletedSuccessfully);
                if (switchGroups)
                {
                    Assert.Equal("另一群的草稿", shell.Draft);
                    shell.OpenGroupCommand.Execute(first);
                    Assert.Equal(accepted ? "" : "测试发送", shell.Draft);
                }
                else if (mode == InputMode.NewTask)
                {
                    Assert.Equal(accepted ? "测试发送" : "下一条草稿", composer.Text);
                    Assert.Null(shell.QuotedMessage);
                }
                else
                {
                    Assert.Equal(accepted ? "" : "测试发送", composer.Text);
                    Assert.Equal(accepted ? null : "quoted", shell.QuotedMessage?.Id);
                }
            }
            finally
            {
                receipt.TrySetResult(false);
                window.Close();
            }
        });
    }
}
