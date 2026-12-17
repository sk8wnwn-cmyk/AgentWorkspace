using AgentWorkspace.Contracts;
namespace AgentWorkspace.Infrastructure;
public sealed class SystemClock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }
