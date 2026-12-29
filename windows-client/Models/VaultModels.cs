using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace AuraCloud.Models;

public interface IVaultClient
{
    event Action? VaultChanged;
    bool IsUnlocked { get; }
    bool HasLocalCache { get; }
    long Revision { get; }
    bool IsDirty { get; }
    VaultDocument GetDocumentSnapshot();
    Task<(bool Ok, string Message)> UnlockOrInitializeAsync(string passphrase, bool rememberInDpapi = true);
    Task<(bool Ok, string Message)> ChangeMasterPassphraseAsync(string currentPassphrase, string newPassphrase);
    void Lock(bool clearSavedPassphrase = false);
    void UpdateVault(Action<VaultDocument> mutator);
    Task<(bool Ok, string Message)> SyncNowAsync(CancellationToken ct = default);
}

public sealed class VaultFolder
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class VaultCustomField
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("isHidden")] public bool IsHidden { get; set; }
}

public sealed class SecretHistoryEntry
{
    [JsonPropertyName("password")] public string Password { get; set; } = string.Empty;
    [JsonPropertyName("changedUtc")] public string ChangedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class SecretContainer
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = "password";
    [JsonPropertyName("password")] public string Password { get; set; } = string.Empty;
    [JsonPropertyName("totpSecret")] public string TotpSecret { get; set; } = string.Empty;
    [JsonPropertyName("notes")] public string Notes { get; set; } = string.Empty;
    [JsonPropertyName("customFields")] public List<VaultCustomField> CustomFields { get; set; } = new();
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
    [JsonPropertyName("passwordUpdatedUtc")] public string PasswordUpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    [JsonPropertyName("history")] public List<SecretHistoryEntry> History { get; set; } = new();
    [JsonPropertyName("createdUtc")] public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class ServiceBinding
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("containerId")] public string ContainerId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = "both";
    [JsonPropertyName("urls")] public List<string> Urls { get; set; } = new();
    [JsonPropertyName("appProcessNames")] public List<string> AppProcessNames { get; set; } = new();
    [JsonPropertyName("windowTitlePatterns")] public List<string> WindowTitlePatterns { get; set; } = new();
    [JsonPropertyName("username")] public string Username { get; set; } = string.Empty;
    [JsonPropertyName("totpSecretOverride")] public string TotpSecretOverride { get; set; } = string.Empty;
    [JsonPropertyName("autoTypeSequence")] public string AutoTypeSequence { get; set; } = string.Empty;
    [JsonPropertyName("folderId")] public string FolderId { get; set; } = string.Empty;
    [JsonPropertyName("favorite")] public bool Favorite { get; set; }
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
    [JsonPropertyName("notes")] public string Notes { get; set; } = string.Empty;
    [JsonPropertyName("lastUsedUtc")] public string? LastUsedUtc { get; set; }
    [JsonPropertyName("createdUtc")] public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class VaultCardEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("cardholderName")] public string CardholderName { get; set; } = string.Empty;
    [JsonPropertyName("cardNumber")] public string CardNumber { get; set; } = string.Empty;
    [JsonPropertyName("expMonth")] public int ExpMonth { get; set; } = 1;
    [JsonPropertyName("expYear")] public int ExpYear { get; set; } = DateTime.UtcNow.Year + 3;
    [JsonPropertyName("brand")] public string Brand { get; set; } = string.Empty;
    [JsonPropertyName("notes")] public string Notes { get; set; } = string.Empty;
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class VaultAddressEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("fullName")] public string FullName { get; set; } = string.Empty;
    [JsonPropertyName("email")] public string Email { get; set; } = string.Empty;
    [JsonPropertyName("phone")] public string Phone { get; set; } = string.Empty;
    [JsonPropertyName("country")] public string Country { get; set; } = string.Empty;
    [JsonPropertyName("city")] public string City { get; set; } = string.Empty;
    [JsonPropertyName("postalCode")] public string PostalCode { get; set; } = string.Empty;
    [JsonPropertyName("addressLine")] public string AddressLine { get; set; } = string.Empty;
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class VaultDocument
{
    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; } = 2;
    [JsonPropertyName("folders")] public List<VaultFolder> Folders { get; set; } = new();
    [JsonPropertyName("containers")] public List<SecretContainer> Containers { get; set; } = new();
    [JsonPropertyName("services")] public List<ServiceBinding> Services { get; set; } = new();
    [JsonPropertyName("cards")] public List<VaultCardEntry> Cards { get; set; } = new();
    [JsonPropertyName("addresses")] public List<VaultAddressEntry> Addresses { get; set; } = new();
    [JsonPropertyName("deletedIds")] public Dictionary<string, string> DeletedIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");

    // Legacy v1 compatibility property (read-only during migration)
    [JsonPropertyName("passwords")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LegacyPasswordEntry>? Passwords { get; set; }

    public void EnsureMigrated()
    {
        FormatVersion = 2;
        Folders ??= new();
        Containers ??= new();
        Services ??= new();
        Cards ??= new();
        Addresses ??= new();
        DeletedIds ??= new(StringComparer.OrdinalIgnoreCase);

        if (Passwords is { Count: > 0 } && Containers.Count == 0 && Services.Count == 0)
        {
            foreach (var lp in Passwords)
            {
                var id = string.IsNullOrWhiteSpace(lp.Id) ? Guid.NewGuid().ToString("N") : lp.Id;
                var title = !string.IsNullOrWhiteSpace(lp.Title) ? lp.Title : (!string.IsNullOrWhiteSpace(lp.Origin) ? lp.Origin : "Запись");
                var url = !string.IsNullOrWhiteSpace(lp.Url) ? lp.Url : lp.Origin;
                var created = string.IsNullOrWhiteSpace(lp.CreatedUtc) ? DateTime.UtcNow.ToString("O") : lp.CreatedUtc;
                var updated = string.IsNullOrWhiteSpace(lp.UpdatedUtc) ? DateTime.UtcNow.ToString("O") : lp.UpdatedUtc;
                var cId = $"c_{id}";
                Containers.Add(new SecretContainer
                {
                    Id = cId,
                    Name = title,
                    Kind = "password",
                    Password = lp.Password ?? string.Empty,
                    TotpSecret = lp.TotpSecret ?? string.Empty,
                    Notes = lp.Notes ?? string.Empty,
                    PasswordUpdatedUtc = updated,
                    CreatedUtc = created,
                    UpdatedUtc = updated
                });
                Services.Add(new ServiceBinding
                {
                    Id = id,
                    ContainerId = cId,
                    Title = title,
                    Kind = "web",
                    Urls = string.IsNullOrWhiteSpace(url) ? new() : new() { url },
                    Username = lp.Username ?? string.Empty,
                    CreatedUtc = created,
                    UpdatedUtc = updated
                });
            }
        }
        Passwords = null;
    }
}

public sealed class LegacyPasswordEntry
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("username")] public string? Username { get; set; }
    [JsonPropertyName("password")] public string? Password { get; set; }
    [JsonPropertyName("totpSecret")] public string? TotpSecret { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("createdUtc")] public string? CreatedUtc { get; set; }
    [JsonPropertyName("updatedUtc")] public string? UpdatedUtc { get; set; }
}

public sealed class EncryptedEnvelope
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("kdf")] public string Kdf { get; set; } = "pbkdf2-sha256";
    [JsonPropertyName("iterations")] public int Iterations { get; set; } = 600_000;
    [JsonPropertyName("saltBase64")] public string SaltBase64 { get; set; } = string.Empty;
    [JsonPropertyName("nonceBase64")] public string NonceBase64 { get; set; } = string.Empty;
    [JsonPropertyName("tagBase64")] public string TagBase64 { get; set; } = string.Empty;
    [JsonPropertyName("ciphertextBase64")] public string CiphertextBase64 { get; set; } = string.Empty;
    [JsonPropertyName("compressed")] public bool Compressed { get; set; } = true;
}

public sealed class LocalVaultCacheFile
{
    [JsonPropertyName("revision")] public long Revision { get; set; }
    [JsonPropertyName("dirty")] public bool Dirty { get; set; }
    [JsonPropertyName("updatedUtc")] public DateTimeOffset? UpdatedUtc { get; set; }
    [JsonPropertyName("envelope")] public EncryptedEnvelope? Envelope { get; set; }
}

public static class PasswordGeneratorHelper
{
    public static string Generate(int length = 20, bool includeSymbols = true)
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_=+?:";
        var pools = includeSymbols
            ? new[] { lower, upper, digits, symbols }
            : new[] { lower, upper, digits };

        var all = string.Concat(pools);
        var chars = new char[Math.Clamp(length, 8, 64)];
        int idx = 0;
        foreach (var pool in pools)
        {
            if (idx < chars.Length)
                chars[idx++] = pool[RandomNumberGenerator.GetInt32(pool.Length)];
        }
        while (idx < chars.Length)
        {
            chars[idx++] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }
        for (int i = chars.Length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }
}
