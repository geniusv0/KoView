using System.Security.Cryptography;
using System.Text.Json;

namespace KoVideo;

internal sealed record CaptionApiKeys(string? OpenAI, string? Claude)
{
    public string? Get(CaptionProvider provider) => provider == CaptionProvider.OpenAI ? OpenAI : Claude;
}

internal sealed class CaptionApiKeyStore(string path)
{
    public static CaptionApiKeyStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoView", "CaptionApiKeys.dat"));

    public CaptionApiKeys Read()
    {
        try
        {
            byte[] encrypted;
            try { encrypted = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return new(null, null); }
            catch (DirectoryNotFoundException) { return new(null, null); }
            byte[] contents = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<CaptionApiKeys>(contents) ?? throw new JsonException(); }
            finally { CryptographicOperations.ZeroMemory(contents); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            throw new InvalidOperationException("저장한 자막 API 키를 읽을 수 없습니다.", error);
        }
    }

    public void Save(CaptionApiKeys keys)
    {
        if (keys.OpenAI is null && keys.Claude is null)
        {
            try { File.Delete(path); }
            catch (DirectoryNotFoundException) { }
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] contents = JsonSerializer.SerializeToUtf8Bytes(keys);
        try
        {
            byte[] encrypted = ProtectedData.Protect(contents, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, overwrite: true);
        }
        catch (CryptographicException error)
        {
            throw new InvalidOperationException("Windows에서 자막 API 키를 암호화할 수 없습니다.", error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contents);
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
