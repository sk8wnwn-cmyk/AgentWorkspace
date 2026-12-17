using AgentWorkspace.Infrastructure.Runtimes;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class LocalCliModelTests
{
    [Fact]
    public async Task ProviderIdsAndEffortRemainNative()
    {
        await using var fx = new EngineFixture();
        string path = Path.Combine(fx.DirectoryPath, "providers.json");
        await File.WriteAllTextAsync(path, """
            {"activeId":"second","providers":[
              {"id":"first","name":"Local","models":{"main":"m-1"}},
              {"id":"second","name":"Real name","models":{"main":"M-2","sonnet":"M-2","opus":"M-3"}}]}
            """);
        var entries = CliProfile.Profiles(path, [], out var active);
        Assert.Equal("second", active);
        Assert.Equal("Real name", entries.First().SourceLabel);
        Assert.Equal(new[] { "M-2", "M-3", "m-1" }, entries.Select(e => e.ModelId));
        Assert.Equal(new[] { "low", "high" }, CliProfile.HelpValues("--effort <level> Effort (low, high)", "--effort"));
        Assert.Equal(new[] { "default", "plan" }, CliProfile.HelpValues("--permission-mode <x> (choices: \"default\", \"plan\")", "--permission-mode"));
        var args = new List<string>();
        CliProfile.AppendOptions(new() { Engine = "workbuddy", Model = "glm-5.1", ReasoningEffort = "minimal" }, args);
        Assert.Equal(new[] { "--model", "glm-5.1", "--effort", "minimal" }, args);
        args.Clear();
        CliProfile.AppendOptions(new() { Engine = "deveco", ModelSource = "dev", Model = "M-2", ReasoningEffort = "high" }, args);
        Assert.Equal(new[] { "--model", "dev/M-2", "--variant", "high" }, args);
        Assert.Throws<AgentWorkspace.Domain.DomainException>(() =>
            CliProfile.AppendOptions(new() { Engine = "claude-haha", NativeMode = "bypassPermissions" }, args));
    }

    [Fact]
    public void WorkBuddyModelHelpOnlyIncludesNamedOptions()
    {
        const string help = """
            --not-model Currently supported: (wrong)
            --model <model> Current model. Currently supported: (auto, glm-5.1, fast-model, auto, --skip)
            """;
        Assert.Equal(new[] { "auto", "glm-5.1", "fast-model" }, LocalCliModels.WorkBuddyModels(help));
        Assert.Empty(LocalCliModels.WorkBuddyModels("--model <model> Specify an ID"));
    }

    [Fact]
    public async Task ReadOnlyKnownModelFields()
    {
        await using var fx = new EngineFixture();
        var file = Path.Combine(fx.DirectoryPath, "model.json");
        await File.WriteAllTextAsync(file, """
          {"model":"test-1","availableModels":["test-1","test-2"],"env":{"ANTHROPIC_MODEL":"test-3","OTHER":"ignored"}}
          """);
        Assert.Equal(new[] { "test-1", "test-2", "test-3" }, LocalCliModels.Configured(file, true));
        await File.WriteAllTextAsync(file, """
          {"recent":[{"providerID":"dev","modelID":"recent"}],"variant":{"dev/recent":"small","dev/fast":"large","wrong":"ignored"}}
          """);
        Assert.Equal(new[] { "dev/recent", "dev/fast" }, LocalCliModels.Configured(file, false));
    }
}
