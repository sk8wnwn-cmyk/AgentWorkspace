using System.Text.Json;

namespace AgentWorkspace.Desktop.Services;

internal sealed record ChatDraft(string Text, bool Discussion);

internal sealed class ChatDraftStore(string dataRoot)
{
    private readonly string _path = Path.Combine(dataRoot, "ui-drafts.json");

    internal Dictionary<string, ChatDraft> Load()
    {
        try
        {
            var drafts = JsonSerializer.Deserialize<Dictionary<string, ChatDraft>>(File.ReadAllText(_path));
            return drafts?.Where(pair => !string.IsNullOrWhiteSpace(pair.Value?.Text))
                .ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal bool TrySave(Dictionary<string, ChatDraft> drafts)
    {
        string temporary = _path + ".tmp";
        try
        {
            if (drafts.Count == 0)
            {
                File.Delete(temporary);
                File.Delete(_path);
            }
            else
            {
                Directory.CreateDirectory(dataRoot);
                File.WriteAllText(temporary, JsonSerializer.Serialize(drafts));
                File.Move(temporary, _path, overwrite: true);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Discard a partial write while keeping the previous atomic snapshot.
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
