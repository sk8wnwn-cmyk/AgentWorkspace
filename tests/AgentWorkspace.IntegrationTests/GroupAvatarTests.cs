using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using Xunit;

namespace AgentWorkspace.IntegrationTests;

public sealed class GroupAvatarTests
{
    [Fact]
    public async Task CustomPortraitPersistsAndPresetCanReplaceItWhileTaskIsActive()
    {
        await using var fx = new EngineFixture(new BlockingRuntime());
        var group = (await fx.Snapshot()).State.Groups.Single();
        var pixels = new string('_', ChatGroup.AvatarImageEncodedLength);
        await fx.Command("groups.save", new GroupRequest(group.Name, group.MemberIds, group.Id, AvatarIndex: 2, AvatarPixels: pixels));
        await fx.Command("groups.save", new GroupRequest(group.Name, group.MemberIds, group.Id));
        Assert.Equal(pixels, (await fx.Snapshot()).State.Groups.Single().AvatarPixels);
        Assert.Equal(pixels, fx.Store.Load().Groups.Single().AvatarPixels);
        await Assert.ThrowsAsync<DomainException>(() => fx.Command("groups.avatar", new GroupAvatarRequest(group.Id, 3, pixels[..^1] + "+")));

        await fx.Command("messages.send", new SendMessageRequest(group.Id, "验证修改头像时的执行状态", InputMode.NewTask));
        var active = await fx.WaitFor(s => s.State.Runs.Any(r => r.Tasks.Any(t => t.Status == WorkStatus.Running)));
        await fx.Command("groups.avatar", new GroupAvatarRequest(group.Id, 3));
        var updated = await fx.Snapshot();
        Assert.Equal(3, updated.State.Groups.Single().AvatarIndex);
        Assert.Null(updated.State.Groups.Single().AvatarPixels);
        var current = Assert.Single(updated.State.Runs);
        Assert.Equal(Assert.Single(active.State.Runs).Id, current.Id);
        Assert.Equal(RunStatus.Running, current.Status);
        Assert.Equal(group.MemberIds, updated.State.Groups.Single().MemberIds);
    }
}
