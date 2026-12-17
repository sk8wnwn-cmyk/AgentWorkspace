using System.Collections.ObjectModel;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed record ActivityKind(string Name, string Color, string Mark)
{
    private const string Dot = "M0,5 A5,5 0 1 1 10,5 A5,5 0 1 1 0,5 Z";
    public static readonly ActivityKind[] Legend =
    [
        new("调度判断", "#885CCB", "M5,0 L10,5 5,10 0,5 Z"),
        new("执行", "#307AD5", Dot),
        new("工具调用", "#B37612", "M5,0 L10,9 0,9 Z"),
        new("交付", "#288748", "M0,0 H10 V10 H0 Z"),
        new("状态", "#727F90", "M0,3 H10 V7 H0 Z"),
        new("异常", "#CF4A58", "M2,0 H8 V10 H2 Z"),
        new("思考 · AI 判断", "#178591", "F0 " + Dot + " M2.6,5 A2.4,2.4 0 1 1 7.4,5 A2.4,2.4 0 1 1 2.6,5 Z")
    ];
    public static ActivityKind From(RunLogEntry entry) => entry switch
    {
        { Level: "Error" or "Warning" } => Legend[5],
        { Category: "AI检查点" } => Legend[6],
        { Category: "规则检查点" or "审核退回" } => Legend[0],
        { Category: "派发" or "席位交接" } => Legend[1],
        { Category: "工具" or "DSH 审批" } => Legend[2],
        { Category: "交付" } => Legend[3],
        _ => Legend[4]
    };
}

public sealed record ActivityPoint(RunLogEntry Entry, int Number)
{
    public ActivityKind Kind => ActivityKind.From(Entry);
    public string Label => $"{Number} · {Entry.Category}";
    public string Preview => $"{Label}　{Entry.CreatedUtc.ToLocalTime():HH:mm:ss}\n{Entry.Summary}";
    public string Hint => $"{Kind.Name} · {Preview}";
}

public sealed class ChatActivity
{
    private const int RecentLimit = 8;
    private string? _run;
    private string? _cursor;
    private readonly HashSet<string> _seen = [];
    public ObservableCollection<ActivityPoint> Points { get; } = [];
    public ObservableCollection<ActivityPoint> RecentPoints { get; } = [];
    public void Select(string? run)
    {
        if (run == _run) return;
        _run = run; _cursor = null; _seen.Clear(); Points.Clear(); RecentPoints.Clear();
    }
    public async Task RefreshAsync(string? run, IWorkspaceClient client)
    {
        Select(run);
        if (run is null) return;
        List<RunLogEntry> page;
        do
        {
            page = await client.SendAsync<List<RunLogEntry>>("runs.activity", new ActivityQuery(run, _cursor));
            if (_run != run) return;
            foreach (var entry in page)
            {
                if (_seen.Add(entry.Id)) Points.Add(new(entry, Points.Count + 1));
                _cursor = entry.Id;
            }
        } while (page.Count == 80);
        int first = Math.Max(0, Points.Count - RecentLimit);
        while (RecentPoints.Count > 0 && RecentPoints[0].Number <= first) RecentPoints.RemoveAt(0);
        int next = RecentPoints.Count == 0 ? first : RecentPoints[^1].Number;
        for (int index = next; index < Points.Count; index++) RecentPoints.Add(Points[index]);
    }
}
