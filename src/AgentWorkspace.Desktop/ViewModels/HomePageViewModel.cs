using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class HomePageViewModel(ShellViewModel shell) : PageViewModel(shell)
{
    [ObservableProperty] private bool _isReady;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SearchMessagesCommand))]
    private string _searchTerm = "";
    [ObservableProperty] private string _searchStatus = "";
    [ObservableProperty] private IReadOnlyList<HomeMessageHit> _searchResults = [];

    public sealed record HomeMessageHit(ChatMessage Message, string Group, string Snippet)
    {
        public string Metadata => $"{Group} · {Message.SenderName} · {Message.CreatedUtc.ToLocalTime():MM-dd HH:mm}";
    }

    partial void OnSearchTermChanged(string value) { SearchResults = []; SearchStatus = ""; }
    internal void RemoveHiddenResults()
    {
        if (SearchResults.Any(hit => Shell.Groups.All(group => group.Id != hit.Message.GroupId))) SearchTerm = "";
    }
    private bool CanSearchMessages() => !string.IsNullOrWhiteSpace(SearchTerm);

    [RelayCommand(CanExecute = nameof(CanSearchMessages))]
    private async Task SearchMessagesAsync()
    {
        var requested = SearchTerm;
        var term = requested.Trim();
        SearchResults = [];
        SearchStatus = "正在搜索群消息…";
        try
        {
            var rows = await Shell.SearchWorkspaceAsync(term);
            if (SearchTerm != requested) return;
            var names = Shell.Groups.ToDictionary(g => g.Id, g => g.Name);
            SearchResults = rows.Where(row => names.ContainsKey(row.GroupId)).Select(row =>
                new HomeMessageHit(row, names[row.GroupId], MessageItemViewModel.SearchSnippet(row, term))).ToArray();
            SearchStatus = SearchResults.Count switch
            {
                0 => "没有匹配的群消息。",
                50 => "显示最近 50 条匹配消息。",
                _ => $"找到 {SearchResults.Count} 条消息。"
            };
        }
        catch (Exception ex) { if (SearchTerm == requested) SearchStatus = ShellViewModel.UserError(ex); }
    }

    [RelayCommand]
    private Task OpenMessageAsync(HomeMessageHit? hit) =>
        hit is null ? Task.CompletedTask : Shell.OpenWorkspaceMessageAsync(hit.Message);

    internal event Action? SearchRequested;
    internal void RequestSearch() => SearchRequested?.Invoke();

    private string _salutation = SalutationAt(DateTime.Now.Hour);
    public string Greeting => _salutation + "\n今天想做些什么？";

    private static string SalutationAt(int hour) => hour switch
    {
        >= 5 and < 11 => "早上好。",
        >= 11 and < 14 => "中午好。",
        >= 14 and < 18 => "下午好。",
        >= 18 and < 23 => "晚上好。",
        _ => "夜深了。"
    };

    internal void UpdateGreeting()
    {
        string next = SalutationAt(DateTime.Now.Hour);
        if (next == _salutation) return;
        _salutation = next;
        OnPropertyChanged(nameof(Greeting));
    }
}
