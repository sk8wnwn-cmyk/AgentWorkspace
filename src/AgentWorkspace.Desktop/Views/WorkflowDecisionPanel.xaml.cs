using System.Windows;
using System.Windows.Controls;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Views;

public partial class WorkflowDecisionPanel : UserControl
{
    private readonly Func<string, int, string, Task> _submit;
    private readonly WorkflowReview _review;

    public WorkflowDecisionPanel(WorkflowReview review, Func<string, int, string, Task> submit)
    {
        _review = review;
        _submit = submit;
        InitializeComponent();
        Options.Visibility = review.IsPlan && review.Choices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Options.ItemsSource = review.Choices;
        if (review.IsPlan)
        {
            var selected = review.Choices.FindIndex(c => c.VersionId == review.SelectedVersionId && c.Option == review.SelectedOption);
            Options.SelectedIndex = Math.Max(0, selected);
        }
        else Preview.Body = review.Options.FirstOrDefault() ?? "";
        if (!review.IsPlan && review.ReviewFiles.Length > 0)
        {
            ReviewAccess.Visibility = Visibility.Visible;
            AccessHint.Text = review.NeedsReadGrant
                ? $"允许 {review.Reviewer} 按路径读取一次所选文件"
                : $"将所选路径交给 {review.Reviewer} 复审";
            ReadReview.Content = review.NeedsReadGrant ? "授权只读并复审" : "按路径复审";
            ReadReview.ToolTip = review.NeedsReadGrant
                ? "先发路径。仅当审查席请求读取时，才将已核验的文本交给模型。最多 24,000 字。"
                : "仅发送交付路径和校验信息，沿用原客户端的工作区权限。";
            ReviewFiles.ItemsSource = review.ReviewFiles;
            ReviewFiles.SelectedIndex = Math.Max(0, Array.IndexOf(review.ReviewFiles, review.ReviewFile));
        }
        Feedback.Text = review.Feedback;
        Confirm.Content = review.IsPlan ? "提交方案" : "保留并结束";
        Revise.Content = review.IsPlan ? "更新方案" : "重新规划";
        Revise.Visibility = review.HasPlanner ? Visibility.Visible : Visibility.Collapsed;
        if (!review.HasPlanner) FeedbackLabel.Text = "结束备注";
        UpdateApproval();
    }

    private void SelectOption(object sender, SelectionChangedEventArgs e)
    {
        if (Options.SelectedItem is not PlanChoice choice) return;
        _review.SelectedVersionId = choice.VersionId;
        _review.SelectedOption = choice.Option;
        Preview.Body = choice.Body;
        UpdateApproval();
    }

    private async void ReviewFile(object sender, RoutedEventArgs e)
    {
        if (ReviewFiles.SelectedItem is not string path) return;
        _review.ReviewFile = path;
        await FinishAsync("review_file");
    }

    private async void Accept(object sender, RoutedEventArgs e) => await FinishAsync(_review.IsPlan ? "accept" : "finish");
    private void FeedbackChanged(object sender, TextChangedEventArgs e)
    {
        _review.Feedback = Feedback.Text;
        if (FeedbackError is not null && !string.IsNullOrWhiteSpace(Feedback.Text)) FeedbackError.Visibility = Visibility.Collapsed;
        UpdateApproval();
    }

    private void UpdateApproval()
    {
        if (!_review.IsPlan || Confirm is null) return;
        bool editing = !string.IsNullOrWhiteSpace(Feedback.Text);
        Confirm.IsEnabled = Options.SelectedItem is PlanChoice && !editing;
        Confirm.ToolTip = editing ? "请先更新方案，或清空修改意见。" : null;
    }

    private async void RequestRevision(object sender, RoutedEventArgs e)
    {
        if (_review.IsPlan && string.IsNullOrWhiteSpace(Feedback.Text))
        {
            FeedbackError.Visibility = Visibility.Visible;
            Feedback.Focus();
            return;
        }
        await FinishAsync("revise");
    }

    private async Task FinishAsync(string action)
    {
        if (!IsEnabled) return;
        IsEnabled = false;
        try { await _submit(action, _review.SelectedOption, Feedback.Text.Trim()); }
        finally { IsEnabled = true; }
    }
}
