using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bytehawk.Launcher.Models;

namespace Bytehawk.Launcher.Services;

/// <summary>
/// Admin apps: catalog entries that stay hidden until the admin password is entered (Settings → Admin apps, or
/// Ctrl+Shift+A). They're stored encrypted in catalog.json's "locked" list, so the password is never in the catalog
/// or in the launcher, and a wrong password simply can't decrypt them.
/// </summary>
public static class AdminApps
{
    /// <summary>Reads the "locked" blocks from catalog JSON (empty when there are none or the JSON is bad).</summary>
    public static List<LockedCatalog> ParseLocked(string json)
    {
        try
        {
            var cat = JsonSerializer.Deserialize<CatalogFile>(json, JsonStore.Options);
            return cat?.Locked?.Where(l => !string.IsNullOrEmpty(l.Data)).ToList() ?? new();
        }
        catch
        {
            return new();
        }
    }

    /// <summary>
    /// Decrypts every block the password opens. Returns null when the password opens none of them (wrong password),
    /// otherwise the admin entries (marked <see cref="CatalogEntry.AdminOnly"/>).
    /// </summary>
    public static List<CatalogEntry>? Unlock(IEnumerable<LockedCatalog> blocks, string password)
    {
        List<CatalogEntry>? result = null;
        foreach (var b in blocks)
        {
            var entries = TryDecrypt(b, password);
            if (entries == null) continue;
            result ??= new();
            foreach (var e in entries.Where(e => e.HasRepo || e.ComingSoon))
            {
                e.AdminOnly = true;
                e.FromRemote = true;
                result.Add(e);
            }
        }
        return result;
    }

    private static List<CatalogEntry>? TryDecrypt(LockedCatalog b, string password)
    {
        try
        {
            byte[] salt = Convert.FromBase64String(b.Salt);
            byte[] iv = Convert.FromBase64String(b.Iv);
            byte[] data = Convert.FromBase64String(b.Data);
            byte[] mac = Convert.FromBase64String(b.Mac);
            int iterations = b.Iterations is >= 10_000 and <= 5_000_000 ? b.Iterations : 600_000;
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 64);
            byte[] encKey = key[..32], macKey = key[32..];

            byte[] expected = HMACSHA256.HashData(macKey, iv.Concat(data).ToArray());
            if (!CryptographicOperations.FixedTimeEquals(expected, mac)) return null; // wrong password (or tampered)

            using var aes = Aes.Create();
            aes.Key = encKey;
            byte[] plain = aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
            return JsonSerializer.Deserialize<List<CatalogEntry>>(plain, JsonStore.Options);
        }
        catch (Exception ex)
        {
            Log.Error("Admin apps: couldn't open a locked catalog block", ex);
            return null;
        }
    }

    // ----- "Keep unlocked on this PC": the password, encrypted for this Windows account -----

    public static string Protect(string password) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser));

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Bytehawk.Launcher.AdminApps");
}
