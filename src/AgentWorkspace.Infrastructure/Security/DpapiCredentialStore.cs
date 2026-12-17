using System.Security.Cryptography;
using System.Text;
using AgentWorkspace.Contracts;

namespace AgentWorkspace.Infrastructure.Security;

public sealed class DpapiCredentialStore(string directory) : ICredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgentWorkspace.credentials.v1");
    private string FileFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid credential reference.");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, id + ".bin");
    }
    public string Save(string reference, string value)
    {
        var id = string.IsNullOrEmpty(reference) ? Guid.NewGuid().ToString("N") : reference;
        var path = FileFor(id);
        var plain = Encoding.UTF8.GetBytes(value);
        try
        {
            var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, path, true);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
            return id;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public string? Read(string reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var path = FileFor(reference);
        if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Delete(string reference)
    {
        if (string.IsNullOrEmpty(reference)) return;
        var path = FileFor(reference);
        if (File.Exists(path)) File.Delete(path);
    }

    public void PruneUnreferenced(IReadOnlySet<string> activeReferences)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            if ((new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var fileName = info.Name;
                if (fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    var stem = fileName[..^4];
                    if (!Guid.TryParseExact(stem, "N", out _) || activeReferences.Contains(stem)) continue;
                    if (IsOwnedCredentialBlob(file)) File.Delete(file);
                }
                else if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                         fileName.Contains(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    var binIdx = fileName.IndexOf(".bin", StringComparison.OrdinalIgnoreCase);
                    var stem = fileName[..binIdx];
                    if (!Guid.TryParseExact(stem, "N", out _)) continue;
                    if (info.Length == 0 || IsOwnedCredentialBlob(file)) File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsOwnedCredentialBlob(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length is 0 or > 65_536) return false;
            var plain = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            CryptographicOperations.ZeroMemory(plain);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
