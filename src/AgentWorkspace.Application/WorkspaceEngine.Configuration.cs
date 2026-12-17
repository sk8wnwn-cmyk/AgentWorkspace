using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private void SaveGroup(GroupRequest request)
    {
        Require(!string.IsNullOrWhiteSpace(request.Name) && request.Name.Trim().Length <= 64, "群名称需要1至64个字符。");
        ValidateGroupAvatar(request.AvatarIndex, request.AvatarPixels);
        if (request.Seats is not null) { SaveDialogueGroup(request); return; }
        var group = request.Id is null ? new ChatGroup() : RequireVisibleGroup(request.Id);
        int memberLimit = ChatGroup.MaxMembers - (group.CoordinatorId is not null || request.Coordinator is not null ? 1 : 0);
        Require(request.MemberIds.Count <= memberLimit && request.MemberIds.All(id => _state.Agents.Any(a => a.Id == id && a.Enabled && a.SeatGroupId is null)), $"请选择有效成员，本群可选 {memberLimit} 个协作成员。");
        Require(!group.DialogueWorkflow, "请在独立对话编辑器管理此群。");
        if (request.Id is not null && _state.Runs.Any(r => r.Id == group.ActiveRunId && !Domain.Scheduling.RunRules.IsTerminal(r.Status)))
            Require(group.MemberIds.Where(id => id != group.CoordinatorId).ToHashSet().SetEquals(request.MemberIds), "请先停止当前协作，再更改成员。");
        if (request.Id is null) { Require(_state.Groups.Count < 64, "当前版本最多64个群组。"); _state.Groups.Add(group); }
        group.Name = request.Name.Trim(); group.MemberIds = request.MemberIds.Distinct().ToList(); group.AutoCollaborate = request.AutoCollaborate;
        if (group.CoordinatorId is { } existing) group.MemberIds.Insert(0, existing);
        if (request.Coordinator is { } coordinator) ConfigureCoordinator(group, coordinator);
        ApplyGroupAvatar(group, request.AvatarIndex, request.AvatarPixels);
    }

    private void SaveGroupAvatar(GroupAvatarRequest request)
    {
        ValidateGroupAvatar(request.AvatarIndex, request.AvatarPixels);
        var group = RequireVisibleGroup(request.Id);
        ApplyGroupAvatar(group, request.AvatarIndex, request.AvatarPixels);
    }

    private static void ValidateGroupAvatar(int? index, string? pixels)
    {
        Require(index is null or (>= 0 and < ChatGroup.AvatarCount), "请选择列表中的群头像。");
        Require(pixels is null || (pixels.Length == ChatGroup.AvatarImageEncodedLength &&
            pixels.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')), "自定义头像数据无效，请重新选择图片。");
    }

    private static void ApplyGroupAvatar(ChatGroup group, int? index, string? pixels)
    {
        if (index is int preset) group.AvatarIndex = preset;
        if (index is not null || pixels is not null) group.AvatarPixels = pixels;
    }

    private void SaveAgent(AgentDefinition agent)
    {
        Require(agent.SeatGroupId is null && agent.Seat is null && !_state.Agents.Any(a => a.Id == agent.Id && a.SeatGroupId is not null), "在群设置中修改独立对话。");
        Require(!string.IsNullOrWhiteSpace(agent.Name) && agent.Name.Length <= 40, "Agent名称需要1至40个字符。");
        Require(agent.SystemPrompt.Length <= 16000, "角色设定过长。");
        if (agent.Runtime == RuntimeKind.BuiltIn)
        {
            var provider = _state.Providers.FirstOrDefault(p => p.Id == agent.ProviderId && p.Enabled);
            Require(provider is not null, "请选择有效模型连接。");
            Require(!string.IsNullOrWhiteSpace(agent.ModelId), "请输入模型ID。");
        }
        else if (agent.Runtime == RuntimeKind.LocalProcess)
            Require(File.Exists(agent.ExternalCommand), "请选择实际存在的可编程Agent可执行文件。");
        else Require(Uri.TryCreate(agent.RemoteEndpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https", "请输入有效远程任务接口地址。");
        if (!string.IsNullOrEmpty(agent.WorkspacePath)) Require(Directory.Exists(agent.WorkspacePath), "工作区目录不存在。");
        Require(!agent.AllowCommands, "当前预览版尚未开放命令工具；请保持关闭。", "UnsupportedCapability");
        Require(!agent.AllowWrite, "当前预览版只生成独立产物，尚未开放覆盖工作区文件。", "UnsupportedCapability");
        var old = _state.Agents.FindIndex(a => a.Id == agent.Id);
        if (old >= 0)
        {
            Require(agent.ConfigVersion == _state.Agents[old].ConfigVersion, "配置已被修改，请刷新后再保存。", "RevisionConflict");
            agent.ConfigVersion++;
            _state.Agents[old] = agent;
        }
        else { Require(_state.Agents.Count(a => a.SeatGroupId is null) < 64, "当前版本最多64位Agent。"); _state.Agents.Add(agent); }
    }
    private void DisableAgent(string id)
    {
        Require(!_state.Runs.Any(r => !Domain.Scheduling.RunRules.IsTerminal(r.Status) && r.Tasks.Any(t => t.AgentId == id)), "请先停止使用该Agent的任务。");
        var agent = _state.Agents.FirstOrDefault(a => a.Id == id) ?? throw new DomainException("AgentMissing", "Agent不存在。");
        Require(agent.SeatGroupId is null, "请在所属群移除这一对话。");
        agent.Enabled = false;
        foreach (var group in _state.Groups) group.MemberIds.Remove(id);
    }
    private sealed record StagedCredentialChange(string? StagedNewRef, string? RetiredOldRef);

    private StagedCredentialChange SaveProvider(SaveProviderRequest request)
    {
        var provider = request.Provider;
        Require(provider.Id != "demo", "内置演示连接不可修改。");
        Require(!string.IsNullOrWhiteSpace(provider.Name) && provider.Name.Length <= 80, "请填写模型连接名称，最多80个字符。");
        Require(provider.Kind != ProviderKind.Demo, "演示连接由软件内置管理。");
        Require(Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo), "请输入有效HTTP/HTTPS服务地址。");
        Require(!string.IsNullOrWhiteSpace(provider.DefaultModel), "请输入默认模型ID。");
        var old = _state.Providers.FirstOrDefault(p => p.Id == provider.Id);
        var previousRef = old?.CredentialRef ?? "";
        string? stagedNewRef = null;
        string? retiredOldRef = null;
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            stagedNewRef = _credentials.Save("", request.ApiKey.Trim());
            provider.CredentialRef = stagedNewRef;
            if (!string.IsNullOrEmpty(previousRef) && !string.Equals(previousRef, stagedNewRef, StringComparison.OrdinalIgnoreCase))
                retiredOldRef = previousRef;
        }
        else
        {
            provider.CredentialRef = previousRef;
        }
        if (old is not null) _state.Providers[_state.Providers.IndexOf(old)] = provider;
        else _state.Providers.Add(provider);
        return new(stagedNewRef, retiredOldRef);
    }
    private void SaveSettings(AppSettings settings)
    {
        settings.DefaultLimits.Validate();
        Require(settings.GlassTransparency is >= 0 and <= 100, "玻璃透明度需在 0–100% 之间。");
        Require(AuroraPalette.IsValid(settings.IdleColors) && AuroraPalette.IsValid(settings.RunningColors),
            $"每组流光需要 1 至 {AuroraPalette.Limit} 个 #RRGGBB 颜色。");
        Require(settings.Theme is "Light" or "Dark" or "System" or "Alabaster" or "WarmDark", "主题设置无效。");
        Require(string.IsNullOrEmpty(settings.AccentTone) ||
            settings.AccentTone is "Cobalt" or "Iris" or "Emerald" or "Amber" or "Graphite", "强调色设置无效。");
        if (string.IsNullOrEmpty(settings.AccentTone)) settings.AccentTone = "Cobalt";
        Require(_state.Providers.Any(p => p.Id == settings.RouterProviderId), "请选择有效调度模型连接。");
        _state.Settings = settings;
    }
}
