namespace LawHive.Documents.Api;

public sealed class DocumentsOptions
{
    public const string Section = "Documents";

    public string DatabasePath { get; set; } = "data/documents.db";
    public string StoragePath { get; set; } = "storage";

    /// <summary>Documents processed concurrently by the pipeline workers.</summary>
    public int MaxConcurrentDocuments { get; set; } = 2;

    public long MaxUploadBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Pages below this OCR confidence are listed as "verify manually".</summary>
    public double LowConfidenceThreshold { get; set; } = 0.80;

    public EncryptionOptions Encryption { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
}

/// <summary>Encryption at rest of original files in <see cref="DocumentsOptions.StoragePath"/> (AES-256-GCM).</summary>
public sealed class EncryptionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Base64 of a 32-byte key (e.g. injected from a secret store as Documents__Encryption__Key). When empty, a random
    /// key is generated once and stored in <see cref="KeyFile"/> protected with Windows DPAPI (current user).
    /// </summary>
    public string? Key { get; set; }

    public string KeyFile { get; set; } = "data/keys/storage.key";

    /// <summary>Encrypt plaintext files left by earlier versions when the service starts.</summary>
    public bool EncryptExistingFilesOnStartup { get; set; } = true;
}

public sealed class SecurityOptions
{
    /// <summary>User id that becomes owner of cases created before access control existed (they are inaccessible otherwise).</summary>
    public string? LegacyCaseOwner { get; set; }
}
