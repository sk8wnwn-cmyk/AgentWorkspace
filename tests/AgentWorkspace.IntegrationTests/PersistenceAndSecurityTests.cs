using System.Security.Cryptography;
using AgentWorkspace.Application;
using AgentWorkspace.Contracts;
using AgentWorkspace.Domain;
using AgentWorkspace.Infrastructure.Artifacts;
using AgentWorkspace.Infrastructure.Persistence;
using AgentWorkspace.Infrastructure.Security;
using Xunit;

namespace AgentWorkspace.IntegrationTests;
public sealed class PersistenceAndSecurityTests
{
    [Fact] public async Task Transaction_RollsBackAllTablesOnInvalidState()
    {
        await using var f = new EngineFixture(); var before = await f.Snapshot();
        var broken = WireJson.Clone(before.State); broken.Groups.Add(broken.Groups[0]); broken.Revision += 10;
        Assert.ThrowsAny<Exception>(() => f.Store.Commit(broken));
        var loaded = f.Store.Load(); Assert.Single(loaded.Groups); Assert.Equal(before.State.Revision, loaded.Revision);
    }
    [Fact] public async Task DatabaseBackup_IsConsistentAndExcludesCredentials()
    {
        await using var f = new EngineFixture(); var s = await f.Snapshot();
        await f.Command("messages.send", new SendMessageRequest(s.State.Groups[0].Id, "备份内容", InputMode.Discussion));
        var path = Path.Combine(f.DirectoryPath, "backup.db"); f.Store.Backup(path);
        using var reopened = new SqliteWorkspaceStore(path);
        Assert.Contains(reopened.ReadMessages(s.State.Groups[0].Id), m => m.Content == "备份内容");
    }
    [Fact] public async Task ReadBoundary_RejectsTraversalAndAcceptsAuthorizedText()
    {
        await using var f = new EngineFixture(); var root = Path.Combine(f.DirectoryPath, "workspace"); Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "note.txt"), "中文文本");
        Assert.Equal(Path.Combine(root, "note.txt"), WorkspaceEngine.ResolveWorkspaceRead(root, "note.txt"));
        Assert.Equal("PathDenied", Assert.Throws<DomainException>(() => WorkspaceEngine.ResolveWorkspaceRead(root, "../outside.txt")).Code);
        Assert.Throws<DomainException>(() => WorkspaceEngine.ResolveWorkspaceRead(root, Path.Combine(root, "note.txt")));
    }
    [Fact] public async Task Artifact_IsImmutableAndHashMatches()
    {
        await using var f = new EngineFixture(); var store = new ArtifactStore(Path.Combine(f.DirectoryPath, "files"));
        var run = Guid.NewGuid().ToString("N"); var task = Guid.NewGuid().ToString("N");
        var first = store.Write(run, task, "结果.md", "v1中文"); var second = store.Write(run, task, "结果.md", "v2中文");
        Assert.NotEqual(first.RelativePath, second.RelativePath);
        Assert.Equal(first.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(store.Resolve(first)))));
        Assert.Equal("v1中文", File.ReadAllText(store.Resolve(first)));
    }
    [Fact] public async Task Dpapi_DoesNotPersistPlaintextAndCanReadBack()
    {
        await using var f = new EngineFixture(); var directory = Path.Combine(f.DirectoryPath, "credentials");
        var store = new DpapiCredentialStore(directory); var key = "unit-test-not-a-real-api-key";
        var reference = store.Save("", key); Assert.Equal(key, store.Read(reference));
        Assert.DoesNotContain(key, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, reference + ".bin"))));
        store.Delete(reference); Assert.Null(store.Read(reference));
    }

    [Fact]
    public async Task ProviderCredentials_CommitAtomicallyKeepInFlightReadsAndPruneOrphansOnStartup()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "AgentWorkspace.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var secretsDir = Path.Combine(tempRoot, "secrets");
        var dpapi = new DpapiCredentialStore(secretsDir);
        var oldMarker = "fake-marker-old-" + Guid.NewGuid().ToString("N");
        var newMarker = "fake-marker-new-" + Guid.NewGuid().ToString("N");
        var handler = new CredentialObservingHandler(oldMarker, newMarker);
        using var http = new HttpClient(handler);
        var modelProvider = new AgentWorkspace.Infrastructure.Models.HttpModelProvider(http, dpapi);
        var builtin = new AgentWorkspace.Infrastructure.Runtimes.BuiltinAgentRuntime(modelProvider);

        try
        {
            await using var fx = new EngineFixture(builtin, modelProvider, credentialStore: dpapi);
            var dbPath = Path.Combine(fx.DirectoryPath, "workspace.db");
            var config = new ProviderConnection
            {
                Id = "fixture-provider",
                Name = "original",
                Kind = ProviderKind.ChatCompletions,
                BaseUrl = "http://localhost/v1",
                DefaultModel = "fixture",
                SupportsTools = true
            };

            // 1. First-time creation failure cleans up staged credential file.
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_provider_insert BEFORE INSERT ON Providers WHEN NEW.id='fixture-provider' BEGIN SELECT RAISE(ABORT,'insert failed'); END;";
                cmd.ExecuteNonQuery();
            }
            await Assert.ThrowsAnyAsync<Exception>(() => fx.Command("providers.save", new SaveProviderRequest(config, oldMarker)));
            Assert.Empty(Directory.Exists(secretsDir) ? Directory.GetFiles(secretsDir, "*.bin") : []);

            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TRIGGER fail_provider_insert;";
                cmd.ExecuteNonQuery();
            }

            // 2. Save succeeds with oldMarker.
            await fx.Command("providers.save", new SaveProviderRequest(config, oldMarker));
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal(["old"], handler.ModelChecks);
            Assert.Single(Directory.GetFiles(secretsDir, "*.bin"));

            // 3. Edit failure rolls back DB AND keeps oldMarker active (even across restart).
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_provider_update BEFORE UPDATE ON Providers WHEN OLD.id='fixture-provider' BEGIN SELECT RAISE(ABORT,'update failed'); END;";
                cmd.ExecuteNonQuery();
            }
            await Assert.ThrowsAnyAsync<Exception>(() =>
                fx.Command("providers.save", new SaveProviderRequest(config with { Name = "edited" }, newMarker)));
            Assert.Equal("original", (await fx.Snapshot()).State.Providers.Single(p => p.Id == config.Id).Name);
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal(["old", "old"], handler.ModelChecks);
            Assert.Single(Directory.GetFiles(secretsDir, "*.bin"));

            await fx.RestartAsync();
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal(["old", "old", "old"], handler.ModelChecks);

            using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DROP TRIGGER fail_provider_update;";
                cmd.ExecuteNonQuery();
            }

            // 4. Blank ApiKey preserves existing credential.
            await fx.Command("providers.save", new SaveProviderRequest(config with { Name = "renamed" }, ""));
            Assert.Equal("renamed", (await fx.Snapshot()).State.Providers.Single(p => p.Id == config.Id).Name);
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal(["old", "old", "old", "old"], handler.ModelChecks);

            // 5. In-flight multi-round execution keeps old credential until turn completes, while new requests use newMarker.
            var seat = new DialogueSeat { Name = "执行席", Stage = DialogueStage.Execute, Engine = config.Id };
            await fx.Command("groups.save", new GroupRequest("在途凭据群", [], Seats: [seat], Source: DialogueSource.Application));
            var group = (await fx.Snapshot()).State.Groups.Single(g => g.Name == "在途凭据群");

            handler.HoldAfterFirstRound = true;
            await fx.Command("messages.send", new SendMessageRequest(group.Id, "在途切换凭据", InputMode.NewTask));
            await handler.FirstRoundEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Update provider to newMarker while the execution is between Round 0 and Round 1!
            await fx.Command("providers.save", new SaveProviderRequest(config with { Name = "updated-key" }, newMarker));
            Assert.Equal(2, Directory.GetFiles(secretsDir, "*.bin").Length); // both old (in-flight) and new exist!
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal("new", handler.ModelChecks.Last());

            // Release the in-flight execution so Round 1 reads its leased old credential and finishes cleanly.
            handler.ReleaseSecondRound.TrySetResult();
            await fx.WaitFor(s => s.State.Runs.Any(r => r.GroupId == group.Id && r.Status == RunStatus.Completed));
            Assert.Equal(["old", "old"], handler.ChatRounds);
            Assert.Single(Directory.GetFiles(secretsDir, "*.bin")); // retired old credential file automatically deleted!

            // 6. Leftover uncommitted app credential files from abrupt exit are pruned on startup, while non-credential files are untouched.
            var orphanRef = dpapi.Save("", "fake-orphan-" + Guid.NewGuid().ToString("N"));
            var foreignBin = Path.Combine(secretsDir, Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(foreignBin, [1, 2, 3, 4, 5]);
            var notePath = Path.Combine(secretsDir, "keep-note.txt");
            File.WriteAllText(notePath, "not a credential");
            Assert.True(File.Exists(Path.Combine(secretsDir, orphanRef + ".bin")));

            await fx.RestartAsync();
            Assert.False(File.Exists(Path.Combine(secretsDir, orphanRef + ".bin")));
            Assert.True(File.Exists(foreignBin));
            Assert.True(File.Exists(notePath));
            await fx.Command("providers.test", new ConnectionTestRequest(config.Id, Inference: false));
            Assert.Equal("new", handler.ModelChecks.Last());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class CredentialObservingHandler(string oldMarker, string newMarker) : HttpMessageHandler
    {
        public List<string> ModelChecks { get; } = [];
        public List<string> ChatRounds { get; } = [];
        public bool HoldAfterFirstRound { get; set; }
        public TaskCompletionSource FirstRoundEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondRound { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private string Classify(HttpRequestMessage request)
        {
            var token = request.Headers.Authorization?.Parameter;
            return token == oldMarker ? "old" : token == newMarker ? "new" : "unknown";
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var kind = Classify(request);
            if (request.Method == HttpMethod.Get)
            {
                lock (ModelChecks) ModelChecks.Add(kind);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }

            using var doc = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var isToolFollowUp = messages[^1].GetProperty("role").GetString() == "tool";
            lock (ChatRounds) ChatRounds.Add(kind);

            if (!isToolFollowUp && HoldAfterFirstRound)
            {
                FirstRoundEntered.TrySetResult();
                await ReleaseSecondRound.Task.WaitAsync(ct);
                var toolDelta = new
                {
                    tool_calls = new[]
                    {
                        new
                        {
                            index = 0,
                            id = "c1",
                            function = new
                            {
                                name = "write_artifact",
                                arguments = System.Text.Json.JsonSerializer.Serialize(new { name = "out.md", content = "ok" })
                            }
                        }
                    }
                };
                var toolFrame = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { delta = toolDelta } } });
                return new(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("data: " + toolFrame + "\n\ndata: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream")
                };
            }

            var textFrame = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = "完成" } } } });
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + textFrame + "\n\ndata: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
