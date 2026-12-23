using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using LawHive.Contracts;
using LawHive.Documents.Api;
using LawHive.Documents.Api.Storage;
using LawHive.ServiceDefaults;
using LawHive.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LawHive.Documents.Tests;

public class ServiceTokenTests
{
    private static readonly UserIdentity Alice = new("dev:alice", "Alice", "alice@example.test");

    [Fact]
    public void ValidTokenRoundTripsUserAndCallingService()
    {
        var tokens = TestAuth.Tokens();
        var principal = tokens.Validate(tokens.Issue("gateway", Alice), out var failure);
        Assert.Null(failure);
        Assert.Equal(Alice, UserIdentity.From(principal));
        Assert.Equal("gateway", principal!.FindFirst(ServiceClaims.CallingService)!.Value);
    }

    [Fact]
    public void TokenSignedWithAnotherKeyIsRejected()
    {
        var forged = TestAuth.Tokens("some-other-key-that-is-long-enough-0123456789").Issue("gateway", Alice);
        Assert.Null(TestAuth.Tokens().Validate(forged, out var failure));
        Assert.Equal("Invalid signature", failure);
    }

    [Fact]
    public void TamperedPayloadIsRejected()
    {
        var token = TestAuth.Tokens().Issue("gateway", Alice);
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[1]))).Replace("dev:alice", "dev:mallo");
        var tampered = $"{parts[0]}.{Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{parts[2]}";
        Assert.Null(TestAuth.Tokens().Validate(tampered, out _));
    }

    [Fact]
    public void UnsignedAlgNoneTokenIsRejected()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var none = $"{B64("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64("{\"iss\":\"lawhive\",\"aud\":\"lawhive-services\",\"exp\":9999999999,\"svc\":\"gateway\",\"sub\":\"x\"}")}.";
        Assert.Null(TestAuth.Tokens().Validate(none, out var failure));
        Assert.Equal("Unsupported algorithm", failure);
    }

    [Fact]
    public void ExpiredTokenIsRejected()
    {
        var past = new FixedTime(DateTimeOffset.UtcNow.AddHours(-1));
        var options = new ServiceAuthOptions { SigningKey = TestAuth.SigningKey };
        var token = new ServiceTokenService(options, past).Issue("gateway", Alice);
        Assert.Null(new ServiceTokenService(options).Validate(token, out var failure));
        Assert.Equal("Token expired", failure);
    }

    [Fact]
    public void ShortOrMissingKeyFailsFast()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceTokenService(new ServiceAuthOptions { SigningKey = "" }));
        Assert.Throws<InvalidOperationException>(() => new ServiceTokenService(new ServiceAuthOptions { SigningKey = "too-short" }));
    }

    private static string Pad(string b64Url)
    {
        var b = b64Url.Replace('-', '+').Replace('_', '/');
        return b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public class AuthenticationRejectionTests(DocumentsApiFactory factory) : IClassFixture<DocumentsApiFactory>
{
    [Theory]
    [InlineData("GET", "/api/cases")]
    [InlineData("POST", "/api/cases")]
    [InlineData("GET", "/api/documents/00000000-0000-0000-0000-000000000001/file")]
    public async Task RequestsWithoutTokenAreRejected(string method, string path)
    {
        var response = await factory.CreateClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "POST" ? JsonContent.Create(new { }) : null });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ForgedOrGarbageTokensAreRejected()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestAuth.Token("gateway", "dev:alice", key: "attacker-guessed-key-which-is-long-enough-123"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.jwt");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "YWxpY2U6cGFzcw==");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);
    }

    [Fact]
    public async Task HealthProbesStayAnonymous()
    {
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/alive")).StatusCode);
    }

    [Fact]
    public async Task ServiceTokenWithoutUserCannotTouchCases()
    {
        var client = factory.CreateClient().Authorize("agents", null);
        var create = await client.PostAsJsonAsync("/api/cases", new CreateCaseRequest("No user", "Client", null, null), ServiceDefaultsExtensions.JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<CaseDto>>("/api/cases", ServiceDefaultsExtensions.JsonOptions))!);
    }
}

public class CaseAccessControlTests(DocumentsApiFactory factory) : IClassFixture<DocumentsApiFactory>
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = ServiceDefaultsExtensions.JsonOptions;

    private async Task<(CaseDto Case, DocumentDto Doc, DraftDto Draft)> SeedCaseOwnedBy(HttpClient owner, string title)
    {
        var created = await owner.PostAsJsonAsync("/api/cases", new CreateCaseRequest(title, "Client", null, null), Json);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var matter = (await created.Content.ReadFromJsonAsync<CaseDto>(Json))!;

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes($"Confidential settlement terms for {title} {Guid.NewGuid()}"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "files", "settlement.txt");
        var upload = await owner.PostAsync($"/api/cases/{matter.Id}/documents", form);
        var doc = Assert.Single((await upload.Content.ReadFromJsonAsync<List<DocumentDto>>(Json))!);

        var draft = new DraftResponse(Guid.NewGuid(), matter.Id, "memo", "Memo", "Body", [], [], VerificationReport.Empty, [], DateTimeOffset.UtcNow);
        var saved = await owner.PostAsJsonAsync($"/api/cases/{matter.Id}/drafts", draft, Json);
        return (matter, doc, (await saved.Content.ReadFromJsonAsync<DraftDto>(Json))!);
    }

    [Fact]
    public async Task NonMemberCannotReachAnyCaseMaterial()
    {
        var alice = factory.ClientFor("dev:alice");
        var mallory = factory.ClientFor("dev:mallory");
        var (matter, doc, draft) = await SeedCaseOwnedBy(alice, "Privileged matter");

        Assert.DoesNotContain((await mallory.GetFromJsonAsync<List<CaseDto>>("/api/cases", Json))!, c => c.Id == matter.Id);

        string[] reads =
        [
            $"/api/cases/{matter.Id}", $"/api/cases/{matter.Id}/documents", $"/api/cases/{matter.Id}/facts", $"/api/cases/{matter.Id}/drafts",
            $"/api/cases/{matter.Id}/members", $"/api/cases/{matter.Id}/audit",
            $"/api/documents/{doc.Id}", $"/api/documents/{doc.Id}/text", $"/api/documents/{doc.Id}/file",
            $"/api/drafts/{draft.Id}", $"/api/drafts/{draft.Id}/docx"
        ];
        foreach (var path in reads)
        {
            Assert.True((await mallory.GetAsync(path)).StatusCode == HttpStatusCode.NotFound, $"GET {path} should be hidden from non-members");
        }

        using var form = new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "files", "x.txt" } };
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.PostAsync($"/api/cases/{matter.Id}/documents", form)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.PostAsync($"/api/documents/{doc.Id}/reprocess", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.PutAsJsonAsync($"/api/drafts/{draft.Id}", new UpdateDraftRequest("pwned", "x"), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.PutAsJsonAsync($"/api/cases/{matter.Id}/members/dev:mallory", new SetCaseMemberRequest("Owner"), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.DeleteAsync($"/api/drafts/{draft.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.DeleteAsync($"/api/cases/{matter.Id}")).StatusCode);

        // Nothing was changed, and the owner still sees everything.
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync($"/api/documents/{doc.Id}/file")).StatusCode);
        Assert.Equal("Memo", (await alice.GetFromJsonAsync<DraftDto>($"/api/drafts/{draft.Id}", Json))!.Title);
    }

    [Fact]
    public async Task AgentsActingForANonMemberAreAlsoDenied()
    {
        var (matter, _, _) = await SeedCaseOwnedBy(factory.ClientFor("dev:alice"), "Via agents");
        var agentsForMallory = factory.ClientFor("dev:mallory", callingService: "agents");
        Assert.Equal(HttpStatusCode.NotFound, (await agentsForMallory.GetAsync($"/api/cases/{matter.Id}/facts")).StatusCode);
        var agentsForAlice = factory.ClientFor("dev:alice", callingService: "agents");
        Assert.Equal(HttpStatusCode.OK, (await agentsForAlice.GetAsync($"/api/cases/{matter.Id}/facts")).StatusCode);
    }

    [Fact]
    public async Task MembersWorkOnTheCaseButOnlyOwnersAdministerIt()
    {
        var alice = factory.ClientFor("dev:alice");
        var bob = factory.ClientFor("dev:bob");
        var (matter, doc, _) = await SeedCaseOwnedBy(alice, "Shared matter");

        var added = await alice.PutAsJsonAsync($"/api/cases/{matter.Id}/members/dev:bob", new SetCaseMemberRequest("Member", "Bob"), Json);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);

        Assert.Contains((await bob.GetFromJsonAsync<List<CaseDto>>("/api/cases", Json))!, c => c.Id == matter.Id);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"/api/documents/{doc.Id}/file")).StatusCode);
        var members = await bob.GetFromJsonAsync<List<CaseMemberDto>>($"/api/cases/{matter.Id}/members", Json);
        Assert.Equal(["dev:alice:Owner", "dev:bob:Member"], members!.Select(m => $"{m.UserId}:{m.Role}").ToArray());

        // Owner-only operations.
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/cases/{matter.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/cases/{matter.Id}/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PutAsJsonAsync($"/api/cases/{matter.Id}/members/dev:bob", new SetCaseMemberRequest("Owner"), Json)).StatusCode);

        // The last owner cannot be removed or demoted.
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PutAsJsonAsync($"/api/cases/{matter.Id}/members/dev:alice", new SetCaseMemberRequest("Member"), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.DeleteAsync($"/api/cases/{matter.Id}/members/dev:alice")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync($"/api/cases/{matter.Id}/members/dev:carol", new SetCaseMemberRequest("Admin"), Json)).StatusCode);

        // A member may leave; afterwards access is gone.
        Assert.Equal(HttpStatusCode.NoContent, (await bob.DeleteAsync($"/api/cases/{matter.Id}/members/dev:bob")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/documents/{doc.Id}/file")).StatusCode);
    }

    [Fact]
    public async Task AuditLogRecordsWhoViewedDownloadedExportedAndDeleted()
    {
        var alice = factory.ClientFor("dev:alice");
        var mallory = factory.ClientFor("dev:mallory");
        var (matter, doc, draft) = await SeedCaseOwnedBy(alice, "Audited matter");

        await alice.GetAsync($"/api/documents/{doc.Id}/text");
        await alice.GetAsync($"/api/documents/{doc.Id}/file");
        await alice.GetAsync($"/api/drafts/{draft.Id}/docx?clean=true");
        await alice.DeleteAsync($"/api/drafts/{draft.Id}");
        await mallory.GetAsync($"/api/documents/{doc.Id}/file");

        var audit = (await alice.GetFromJsonAsync<List<AuditEntryDto>>($"/api/cases/{matter.Id}/audit", Json))!;
        AuditEntryDto Single(string action) => Assert.Single(audit, a => a.Action == action);

        Assert.Equal("dev:alice", Single("case.created").UserId);
        Assert.Equal(doc.Id.ToString(), Single("document.uploaded").ResourceId);
        Assert.Equal("dev:alice", Single("document.viewed").UserId);
        var download = Single("document.downloaded");
        Assert.Equal(("dev:alice", "gateway", "settlement.txt"), (download.UserId, download.CallingService, download.Detail));
        Assert.Equal(draft.Id.ToString(), Single("draft.exported").ResourceId);
        Assert.Equal(draft.Id.ToString(), Single("draft.deleted").ResourceId);
        var denied = Single("access.denied");
        Assert.Equal(("dev:mallory", "denied"), (denied.UserId, denied.Outcome));
        Assert.Contains("download document", denied.Detail);

        // Deleting the case keeps the trail (no cascade), so deletions remain attributable.
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/cases/{matter.Id}")).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LawHive.Documents.Api.Data.LawHiveDbContext>();
        Assert.Contains(db.AuditLog.Where(a => a.CaseId == matter.Id), a => a.Action == "case.deleted" && a.UserId == "dev:alice");
    }

    [Fact]
    public async Task UploadedOriginalsAreEncryptedOnDiskAndDecryptedOnDownload()
    {
        var alice = factory.ClientFor("dev:alice");
        var (_, doc, _) = await SeedCaseOwnedBy(alice, "Encrypted matter");

        var original = await alice.GetByteArrayAsync($"/api/documents/{doc.Id}/file");
        Assert.StartsWith("Confidential settlement terms for Encrypted matter", Encoding.UTF8.GetString(original));

        var stored = Directory.GetFiles(Path.Combine(factory.Root, "storage"), $"{doc.Id:N}.*", SearchOption.AllDirectories);
        var raw = await File.ReadAllBytesAsync(Assert.Single(stored));
        Assert.True(FileEncryption.IsEncrypted(raw));
        Assert.DoesNotContain("Confidential", Encoding.UTF8.GetString(raw));
        Assert.True(File.Exists(Path.Combine(factory.Root, "keys", "storage.key")), "DPAPI-protected key file should be created");
    }
}

public class FileEncryptionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lawhive-tests", "enc-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(FileEncryption.KeySize);

    [Fact]
    public void RoundTripRestoresExactBytes()
    {
        var crypto = new FileEncryption(Key);
        var plain = RandomNumberGenerator.GetBytes(100_000);
        var sealedBytes = crypto.Encrypt(plain, "case/doc.pdf");
        Assert.Equal(plain.Length + FileEncryption.HeaderSize, sealedBytes.Length);
        Assert.Equal(plain, crypto.Decrypt(sealedBytes, "case/doc.pdf"));
        Assert.Equal(plain, crypto.Decrypt(sealedBytes, "CASE\\doc.pdf")); // separator/case-insensitive path binding
        Assert.NotEqual(sealedBytes, crypto.Encrypt(plain, "case/doc.pdf")); // fresh nonce every time
    }

    [Fact]
    public void TamperingWrongKeyOrMovedFileFailToDecrypt()
    {
        var crypto = new FileEncryption(Key);
        var sealedBytes = crypto.Encrypt("privileged"u8, "a/b.txt");

        var tampered = (byte[])sealedBytes.Clone();
        tampered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => crypto.Decrypt(tampered, "a/b.txt"));
        Assert.ThrowsAny<CryptographicException>(() => crypto.Decrypt(sealedBytes, "a/other.txt"));
        Assert.ThrowsAny<CryptographicException>(() => new FileEncryption(RandomNumberGenerator.GetBytes(32)).Decrypt(sealedBytes, "a/b.txt"));
    }

    [Fact]
    public void ConfiguredKeyMustBe32BytesOfBase64()
    {
        Assert.Equal(Key, FileEncryption.LoadKey(new EncryptionOptions { Key = Convert.ToBase64String(Key) }, _root));
        Assert.Throws<InvalidOperationException>(() => FileEncryption.LoadKey(new EncryptionOptions { Key = Convert.ToBase64String(new byte[16]) }, _root));
        Assert.Throws<InvalidOperationException>(() => FileEncryption.LoadKey(new EncryptionOptions { Key = "not base64!" }, _root));
    }

    [Fact]
    public void DpapiKeyFileIsCreatedOnceAndReused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var options = new EncryptionOptions { KeyFile = Path.Combine(_root, "keys", "storage.key") };
        var first = FileEncryption.LoadKey(options, _root);
        var second = FileEncryption.LoadKey(options, _root);
        Assert.Equal(first, second);
        Assert.NotEqual(first, File.ReadAllBytes(options.KeyFile)); // stored wrapped, not raw
    }

    [Fact]
    public async Task StoreEncryptsLegacyPlaintextFilesAndStillReadsThem()
    {
        var options = Options.Create(new DocumentsOptions
        {
            StoragePath = Path.Combine(_root, "storage"),
            Encryption = new EncryptionOptions { Key = Convert.ToBase64String(Key) }
        });
        var env = new TestEnvironment(_root);

        // A file written before encryption existed, in the store's {caseId}/{documentId}.ext layout.
        var caseDir = Guid.NewGuid().ToString("N");
        var legacyRelative = Path.Combine(caseDir, Guid.NewGuid().ToString("N") + ".txt");
        Directory.CreateDirectory(Path.Combine(_root, "storage", caseDir));
        await File.WriteAllTextAsync(Path.Combine(_root, "storage", legacyRelative), "old plaintext original");

        // Files that are not the store's own (e.g. source files when the storage root overlaps a project folder) must never be touched.
        var foreign = new[] { Path.Combine(_root, "storage", "FileStore.cs"), Path.Combine(_root, "storage", caseDir, "notes.txt") };
        foreach (var f in foreign) await File.WriteAllTextAsync(f, "not a stored original");

        var store = new LocalFileStore(options, env, NullLogger<LocalFileStore>.Instance);
        Assert.Equal("old plaintext original", Encoding.UTF8.GetString(await store.ReadAsync(legacyRelative, default))); // readable before migration
        Assert.Equal(1, store.EncryptExistingFiles());
        Assert.Equal(0, store.EncryptExistingFiles());
        Assert.All(foreign, f => Assert.Equal("not a stored original", File.ReadAllText(f)));
        Assert.True(FileEncryption.IsEncrypted(await File.ReadAllBytesAsync(Path.Combine(_root, "storage", legacyRelative))));
        Assert.Equal("old plaintext original", Encoding.UTF8.GetString(await store.ReadAsync(legacyRelative, default)));

        var path = await store.SaveAsync(Guid.NewGuid(), Guid.NewGuid(), "new.pdf", "new"u8.ToArray(), default);
        Assert.Equal("new", Encoding.UTF8.GetString(await store.ReadAsync(path, default)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = root;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
