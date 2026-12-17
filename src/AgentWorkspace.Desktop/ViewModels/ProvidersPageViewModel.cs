using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ProvidersPageViewModel(ShellViewModel shell) : PageViewModel(shell)
{
    private bool _loading;
    private ProviderConnection _original = new();
    public IReadOnlyList<Choice<ProviderKind>> Kinds { get; } = [new(ProviderKind.ChatCompletions, "兼容聊天 API"), new(ProviderKind.Ollama, "Ollama 本地服务"), new(ProviderKind.Demo, "内置离线演示")];
    [ObservableProperty] private ProviderConnection? _selectedProvider;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private ProviderKind _kind = ProviderKind.ChatCompletions;
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private string _defaultModel = "";
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private bool _supportsTools;
    [ObservableProperty] private bool _supportsStructuredOutput;
    [ObservableProperty] private string _testResult = "尚未执行连接测试。";
    public bool IsEditable => _original.Id != "demo";
    public string CredentialHint => string.IsNullOrEmpty(_original.CredentialRef) ? "未保存凭据；本地服务可留空" : "凭据已加密保存；留空则保持原凭据";
    partial void OnSelectedProviderChanged(ProviderConnection? value) { if (!_loading && !Shell.IsRefreshing && value is not null) Load(value); }
    partial void OnKindChanged(ProviderKind value)
    {
        if (!_loading && value == ProviderKind.Ollama && string.IsNullOrWhiteSpace(BaseUrl)) BaseUrl = "http://localhost:11434";
    }
    public void Load(ProviderConnection? provider)
    {
        _loading = true; _original = WireJson.Clone(provider ?? new ProviderConnection { Kind = ProviderKind.ChatCompletions });
        SelectedProvider = provider; Name = _original.Name; Kind = _original.Kind; BaseUrl = _original.BaseUrl;
        DefaultModel = _original.DefaultModel; ApiKey = ""; SupportsTools = _original.SupportsTools; SupportsStructuredOutput = _original.SupportsStructuredOutput;
        TestResult = Kind == ProviderKind.Demo ? "固定离线示例，不连接模型服务、不产生API费用。" : "尚未验证当前配置。基础检查不会发送推理请求。";
        OnPropertyChanged(nameof(IsEditable)); OnPropertyChanged(nameof(CredentialHint)); _loading = false;
    }
    public void SyncListSelection() { _loading = true; SelectedProvider = Shell.Providers.FirstOrDefault(p => p.Id == _original.Id); _loading = false; }
    [RelayCommand] private void NewConnection() => Load(null);
    [RelayCommand] private async Task SaveAsync() => await SaveCoreAsync();
    private async Task<bool> SaveCoreAsync()
    {
        if (!IsEditable) return true;
        var value = _original with { Name = Name.Trim(), Kind = Kind, BaseUrl = BaseUrl.Trim().TrimEnd('/'), DefaultModel = DefaultModel.Trim(), SupportsTools = SupportsTools, SupportsStructuredOutput = SupportsStructuredOutput };
        if (!await Shell.ActAsync(async () => await Shell.CallAsync<bool>("providers.save", new SaveProviderRequest(value, ApiKey)), "模型连接已保存；能力仍需实际验证。")) return false;
        ApiKey = ""; _original = Shell.Providers.First(p => p.Id == value.Id); SelectedProvider = _original;
        OnPropertyChanged(nameof(CredentialHint)); return true;
    }
    [RelayCommand] private async Task TestAsync() => await TestCoreAsync(false);
    [RelayCommand] private async Task InferenceTestAsync()
    {
        if (await Services.NativeDialogs.ConfirmAsync("将向所选模型发送一条短推理请求，服务商可能计费。继续？", "真实推理测试", "发送测试"))
            await TestCoreAsync(true);
    }
    private async Task TestCoreAsync(bool inference)
    {
        if (!await SaveCoreAsync()) return;
        TestResult = inference ? "正在执行真实推理测试…" : "正在检查基础连接…";
        if (!await Shell.ActAsync(async () =>
        {
            var result = await Shell.CallAsync<ConnectionTestResult>("providers.test", new ConnectionTestRequest(_original.Id, DefaultModel, inference));
            TestResult = result.Message;
        })) TestResult = Shell.Notice;
    }
}
