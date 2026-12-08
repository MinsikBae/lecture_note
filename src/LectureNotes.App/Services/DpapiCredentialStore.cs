using System.Security.Cryptography;
using System.Text;

namespace LectureNotes.App.Services;

public sealed class DpapiCredentialStore
{
    private static readonly string CredentialPath = Path.Combine(AppSettingsStore.LocalFolder, "credentials.dat");

    public string Load()
    {
        if (!File.Exists(CredentialPath))
            return "";

        var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(CredentialPath), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Save(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("OpenAI API 키를 입력하세요.");

        var plaintext = Encoding.UTF8.GetBytes(key.Trim());
        try
        {
            AppSettingsStore.Write(CredentialPath, ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Delete() => File.Delete(CredentialPath);
}
