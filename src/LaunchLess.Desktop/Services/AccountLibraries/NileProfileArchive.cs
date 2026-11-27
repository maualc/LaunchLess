using LaunchLess.Desktop.Infrastructure;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

public static class NileProfileArchive
{
    private const string EntropyScope = "DownloadEngineProfile/v1";

    // Produces a protected candidate only. The caller must verify the account and
    // complete library before committing it over an existing active profile.
    public static byte[] CreateProtectedCandidate(NileRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var identity = Encoding.UTF8.GetBytes(registration.AccountId);
        var key = SHA256.HashData(identity);
        var profile = Encoding.UTF8.GetBytes(registration.Profile.ToJsonString());
        byte[]? archiveBytes = null;
        try
        {
            var filename = Convert.ToHexString(MD5.HashData(identity)).ToLowerInvariant() + ".enc";
            using var cipher = Aes.Create();
            cipher.Key = key;
            cipher.Mode = CipherMode.CBC;
            cipher.Padding = PaddingMode.PKCS7;
            cipher.GenerateIV();
            var payload = cipher.EncryptCbc(profile, cipher.IV, PaddingMode.PKCS7);
            using var ivCipher = Aes.Create();
            ivCipher.Key = key;
            var encryptedIv = ivCipher.EncryptEcb(cipher.IV, PaddingMode.None);
            using var output = new MemoryStream();
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var user = archive.CreateEntry("nile/current_user.json").Open())
                    JsonSerializer.Serialize(user, new { name = registration.DisplayName, user_id = registration.AccountId });
                using var entry = archive.CreateEntry("nile/" + filename).Open();
                entry.Write(encryptedIv);
                entry.Write(payload);
            }
            archiveBytes = output.ToArray();
            return DataProtectionHelper.Protect(archiveBytes, EntropyScope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(identity);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(profile);
            if (archiveBytes is not null) CryptographicOperations.ZeroMemory(archiveBytes);
        }
    }
}
