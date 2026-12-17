using System.Security.Cryptography;
using System.Text;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Application;

public sealed partial class WorkspaceEngine
{
    private sealed record ReviewGrant(string TaskId, int Generation, string ReviewerId, int Config, string Path);
    // Session-only. Never persist source text, replay permission on retry or grant access to the directory.
    private readonly Dictionary<string, ReviewGrant> _reviewGrants = [];

    private void AuthorizeReview(CollaborationRun run, WorkTask task, DecisionRequest request)
    {
        var reviewer = _state.Agents.FirstOrDefault(a => a.Enabled && a.Id == task.AgentId);
        Require(reviewer is not null && request.ReviewerId == reviewer.Id && request.ReviewerConfig == reviewer.ConfigVersion,
            "审查席配置已变化，请重新打开审查面板。", "ReviewerChanged");
        var path = request.ReviewFile ?? "";
        var (folder, file) = ApprovedDelivery(run, reviewer!, path);
        Require(VerifyDelivery(folder, path).Sha256 == file.Sha256, "文件自交付后已变化，不能授权复审。", "DeliveryChanged");
        ResetWorkflowSteps([task]);
        run.InputRevision++;
        run.RevisionNote = request.Feedback;
        run.RevisionFeedbackStage = DialogueStage.Review;
        run.StatusReason = $"已授权审查席只读复审 {path}。";
        _reviewGrants[run.Id] = new(task.Id, run.Generation + 1, reviewer!.Id, reviewer.ConfigVersion, path);
    }

    private static (string Folder, WorkspaceDelivery File) ApprovedDelivery(CollaborationRun run, AgentDefinition agent, string relative)
    {
        var matches = run.Tasks.Where(t => t.Stage == DialogueStage.Execute && t.Status == WorkStatus.Succeeded)
            .SelectMany(t => t.Deliveries.Where(f => f.RelativePath == relative).Select(f => (Task: t, File: f))).ToArray();
        Require(matches.Length == 1 && !relative.Contains(':') && !relative.Any(char.IsControl),
            "只能授权本轮已核验的单个交付文件。", "DeliveryMissing");
        var (task, file) = matches[0];
        var folder = task.DeliveryWorkspace ?? agent.WorkspacePath;
        Require(string.Equals(folder, agent.WorkspacePath, StringComparison.OrdinalIgnoreCase),
            "交付目录与当前工作区不一致，请重新核验。", "DeliveryChanged");
        return (folder, file);
    }

    private async Task<ToolResult> ReadForReviewAsync(string runId, ExecutionRequest request, string relative, CancellationToken ct)
    {
        Require(request.Task.Stage == DialogueStage.Review && request.ReviewPath == relative &&
                SeatEngines.IsTextCli(request.Agent.Seat?.Engine), "复审仅可读取已授权的交付路径。", "ReviewDenied");
        (string folder, WorkspaceDelivery file) delivery;
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.Single(r => r.Id == runId);
            if (!Current(run, request)) throw new OperationCanceledException(ct);
            Require(_state.Agents.Any(a => a.Id == request.Agent.Id && a.Enabled && a.ConfigVersion == request.Agent.ConfigVersion),
                "审查席配置已变更。", "ReviewerChanged");
            delivery = ApprovedDelivery(run, request.Agent, relative);
        }
        finally { _gate.Release(); }
        var (folder, file) = delivery;
        return await ReadCheckedTextAsync(ResolveWorkspaceRead(folder, relative), file.Sha256, ct);
    }

    private async Task<ToolResult> ReadReviewArtifactAsync(string runId, ExecutionRequest request, string id, CancellationToken ct)
    {
        ArtifactRecord file;
        await _gate.WaitAsync(ct);
        try
        {
            var run = _state.Runs.Single(r => r.Id == runId);
            if (!Current(run, request)) throw new OperationCanceledException(ct);
            Require(DeliveredArtifactIds(run, includeReplies: false).Contains(id), "仅可读取本轮执行席交付。", "ReviewDenied");
            file = _state.Artifacts.SingleOrDefault(a => a.RunId == runId && a.Id == id)
                ?? throw new DomainException("DeliveryMissing", "交付已不存在。");
        }
        finally { _gate.Release(); }
        return await ReadCheckedTextAsync(_artifacts.Resolve(file), file.Sha256, ct);
    }

    private static async Task<ToolResult> ReadCheckedTextAsync(string path, string expectedHash, CancellationToken ct)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Require(stream.Length is > 0 and <= 96_000, "仅支持非空 UTF-8 文本，最多 24,000 字。", "ReviewLimit");
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, ct);
            Require(Convert.ToHexString(SHA256.HashData(bytes)) == expectedHash,
                "文件自交付后已变化，不能授权复审。", "DeliveryChanged");
            var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            Require(!text.Contains('\0') && text.Length <= 24_000, "仅支持 UTF-8 文本，最多 24,000 字。", "ReviewLimit");
            return new(true, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new DomainException("ReviewRead", "不能读取此交付，请确认文件可访问且为 UTF-8 文本。");
        }
    }

    private string? ConsumeReviewGrant(CollaborationRun run, WorkTask task, AgentDefinition reviewer)
    {
        if (!_reviewGrants.Remove(run.Id, out var grant) || grant.Generation != run.Generation) return null;
        Require(grant.TaskId == task.Id && grant.ReviewerId == reviewer.Id && grant.Config == reviewer.ConfigVersion,
            "审查席已变化，本次授权作废。", "ReviewerChanged");
        _ = ApprovedDelivery(run, reviewer, grant.Path);
        return grant.Path;
    }
}
