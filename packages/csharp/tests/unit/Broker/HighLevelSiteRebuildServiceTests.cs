using System.Net;
using System.Text;
using System.Text.Json;
using Broker.Services;
using BrokerCore.Data;
using BrokerCore.Models;
using Microsoft.Extensions.Logging.Abstractions;
using SiteCrawlerWorker.Services;

namespace Unit.Tests.Broker;

public sealed class HighLevelSiteRebuildServiceTests : IDisposable
{
    private const int FakeLinkedPageCount = 35;
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), $"b4a-site-rebuild-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(tempRoot))
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // SQLite can briefly hold the file after disposal on Windows test runners.
            }
        }
    }

    [Theory]
    [InlineData("site_rebuild", true)]
    [InlineData("site_rebuild", false)]
    [InlineData("doc_gen", false)]
    [InlineData("code_gen", false)]
    [InlineData("system_scaffold", false)]
    public async Task GenerateAndDeliverAsync_RequiresApprovalBeforePublication(string kind, bool allow)
    {
        Directory.CreateDirectory(tempRoot);
        var dbPath = Path.Combine(tempRoot, "broker.db");
        using var db = BrokerDb.UseSqlite($"Data Source={dbPath}");
        new BrokerDbInitializer(db).Initialize();

        WriteProfile(db, "line-site-user");
        var googleClientPath = WriteOAuthClient();
        var handler = new FakeGoogleDriveHandler();
        using var googleHttp = new HttpClient(handler);
        var driveOptions = new GoogleDriveDeliveryOptions
        {
            OAuthClientJsonPath = googleClientPath,
            DefaultFolderId = "drive-folder",
            DefaultShareMode = "anyone_with_link",
            DefaultIdentityMode = "shared_delegated",
            SharedDelegatedChannel = "line",
            SharedDelegatedUserId = "shared-owner",
            DelegatedRedirectUri = "http://localhost/google/callback",
        };
        var oauth = new GoogleDriveOAuthService(db, driveOptions, googleHttp, NullLogger<GoogleDriveOAuthService>.Instance);
        var start = oauth.StartAuthorization("line", "shared-owner");
        var completed = await oauth.CompleteAuthorizationAsync(ExtractState(start.AuthorizationUrl), "fake-code", null);
        completed.Success.Should().BeTrue();

        var drive = new GoogleDriveShareService(driveOptions, oauth, googleHttp, NullLogger<GoogleDriveShareService>.Instance);
        var workspace = new HighLevelLineWorkspaceService(db, new HighLevelCoordinatorOptions
        {
            AccessRoot = Path.Combine(tempRoot, "managed"),
        });
        var downloadOptions = new BrokerArtifactDownloadOptions { SigningSecret = "test-secret" };
        var downloadService = new BrokerArtifactDownloadService(
            workspace, new SidecarPublicUrlResolver(downloadOptions), downloadOptions);
        var gate = new RecordingGate(allow);
        var delivery = new LineArtifactDeliveryService(workspace, drive, downloadService,
            NullLogger<LineArtifactDeliveryService>.Instance, gate);
        var service = new HighLevelSiteRebuildService(
            workspace,
            delivery,
            new FakePageFetcher(),
            NullLogger<HighLevelSiteRebuildService>.Instance);
        var draft = new HighLevelTaskDraft
        {
            DraftId = "draft-site",
            Channel = "line",
            UserId = "line-site-user",
            TaskType = kind,
            ProjectName = "SiteCopy",
            ProjectFolderName = "sitecopy",
            OriginalMessage = kind == "site_rebuild" ? "/重製網站 https://example.edu/ 深度3 #SiteCopy" : "計算機",
            Summary = $"summary line-site-user {tempRoot}",
            ScaffoldSpec = new HighLevelSystemScaffoldSpec
            {
                Channel = "line",
                UserId = "line-site-user",
                DraftId = "draft-site",
                ConfirmedRequirements = ["confirmed"],
                RequirementNotes = ["additional"]
            },
            ManagedPaths = new HighLevelManagedPaths
            {
                AccessRoot = tempRoot,
                ProjectRoot = Path.Combine(tempRoot, "managed", "line", "line-site-user", "projects", "sitecopy"),
                DocumentsRoot = Path.Combine(tempRoot, "managed", "line", "line-site-user", "documents"),
            },
        };

        var profile = new HighLevelUserProfile
        {
            Channel = "line",
            UserId = "line-site-user",
        };
        if (!allow)
        {
            var documents = workspace.GetManagedPaths(profile.UserId, ensureExists: true)!.DocumentsRoot;
            draft.ManagedPaths.DocumentsRoot = documents;
            var project = draft.ManagedPaths.ProjectRoot;
            var previous = new[]
            {
                Path.Combine(project, "index.html"),
                Path.Combine(project, "generated-site", "site", "index.html"),
                Path.Combine(project, "frontend", "index.html"),
                Path.Combine(documents, "sitecopy-site-package.zip"),
                Path.Combine(documents, "sitecopy-scaffold.zip"),
                Path.Combine(documents, "sitecopy.html"),
                Path.Combine(documents, "SiteCopy.txt")
            };
            foreach (var file in previous)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "previous");
            }

            var factory = new ClientFactory(googleHttp);
            switch (kind)
            {
                case "doc_gen":
                    var doc = await new HighLevelDocumentArtifactService(new HighLevelLlmOptions(), drive,
                        oauth, delivery, factory, NullLogger<HighLevelDocumentArtifactService>.Instance)
                        .GenerateAndDeliverAsync(draft, profile);
                    doc.Success.Should().BeFalse();
                    doc.Content.Should().BeEmpty();
                    break;
                case "code_gen":
                    var code = await new HighLevelCodeArtifactService(new HighLevelLlmOptions(), drive,
                        delivery, factory, NullLogger<HighLevelCodeArtifactService>.Instance)
                        .GenerateAndDeliverAsync(draft, profile, "task-site");
                    code.Success.Should().BeFalse();
                    code.Content.Should().BeEmpty();
                    break;
                case "system_scaffold":
                    var scaffold = await new HighLevelSystemScaffoldService(workspace, delivery,
                        new HighLevelSystemScaffoldSpecStore(db), new HighLevelSystemScaffoldIterationStore(db),
                        new HighLevelSystemScaffoldProgressStore(db), NullLogger<HighLevelSystemScaffoldService>.Instance)
                        .GenerateAndDeliverAsync(draft, profile, "task-site");
                    scaffold.Success.Should().BeFalse();
                    scaffold.PackageFilePath.Should().BeEmpty();
                    break;
                default:
                    var site = await service.GenerateAndDeliverAsync(draft, profile, "task-site");
                    site.Success.Should().BeFalse();
                    site.PackageFilePath.Should().BeEmpty();
                    break;
            }
            var candidate = gate.Candidates.Should().ContainSingle().Which;
            candidate.TaskId.Should().Be(kind == "doc_gen" ? draft.DraftId : "task-site");
            candidate.Kind.Should().Be(kind);
            candidate.Requirement.Should().Contain(draft.OriginalMessage).And.Contain("confirmed")
                .And.Contain("additional").And.NotContain(tempRoot).And.NotContain(profile.UserId);
            if (kind is "site_rebuild" or "system_scaffold")
            {
                gate.SawArchive.Should().BeTrue();
                File.Exists(candidate.FilePath).Should().BeFalse();
            }
            else
                candidate.Text.Should().NotBeNullOrWhiteSpace();
            handler.UploadCount.Should().Be(0);
            workspace.ListArtifacts(profile.UserId).Should().BeEmpty();
            db.Query<SharedContextEntry>("SELECT * FROM shared_context_entries WHERE document_id LIKE 'hlm.notify.line.%'")
                .Should().BeEmpty();
            foreach (var file in previous)
                File.ReadAllText(file).Should().Be("previous");
            return;
        }

        var result = await service.GenerateAndDeliverAsync(draft, profile, "task-site");

        result.Success.Should().BeTrue(result.Message);
        gate.Candidates.Should().ContainSingle();
        handler.UploadCount.Should().Be(1);
        File.Exists(Path.Combine(result.GeneratedSiteRoot, "index.html")).Should().BeTrue();
        result.PagesCrawled.Should().Be(FakeLinkedPageCount + 1);
        result.RoutesGenerated.Should().Be(FakeLinkedPageCount + 1);
        result.QualityReport.IsPassed.Should().BeTrue();
        result.QualityReport.ComponentRequestCount.Should().Be(0);
        result.QualityReport.GeneratedComponentCount.Should().Be(0);
        result.VerificationReport.IsPassed.Should().BeTrue();
        result.VerificationReport.HasArchive.Should().BeTrue();
        result.VerificationReport.ArchiveEntries.Should().Contain("runtime.js");
        result.PackageFileName.Should().EndWith(".zip");
        File.Exists(result.PackageFilePath).Should().BeTrue();
        result.Delivery?.GoogleDrive?.Success.Should().BeTrue();
        result.Delivery?.GoogleDrive?.DownloadLink.Should().Contain("drive.google.com");
        workspace.ListArtifacts("line-site-user")
            .Should()
            .ContainSingle(item => item.RelatedTaskType == "site_rebuild" && item.UploadedToGoogleDrive);
    }

    private string WriteOAuthClient()
    {
        var path = Path.Combine(tempRoot, "oauth-client.json");
        File.WriteAllText(path, """
            {
              "installed": {
                "client_id": "fake-client",
                "project_id": "fake-project",
                "auth_uri": "https://accounts.google.com/o/oauth2/v2/auth",
                "token_uri": "https://oauth2.googleapis.com/token",
                "client_secret": "fake-secret"
              }
            }
            """, Encoding.UTF8);
        return path;
    }

    private static void WriteProfile(BrokerDb db, string userId)
    {
        db.Insert(new SharedContextEntry
        {
            EntryId = "ctx-profile",
            DocumentId = $"hlm.profile.line.{userId}",
            Version = 1,
            Key = $"hlm.profile.line.{userId}",
            ContentRef = JsonSerializer.Serialize(new HighLevelUserProfile
            {
                Channel = "line",
                UserId = userId,
            }),
            ContentType = "application/json",
            Acl = """{"read":["*"],"write":["system:test"]}""",
            AuthorPrincipalId = "system:test",
            TaskId = "global",
            CreatedAt = DateTime.UtcNow,
        });
    }

    private static string ExtractState(string authorizationUrl)
    {
        var uri = new Uri(authorizationUrl);
        return uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .Where(parts => parts[0] == "state")
            .Select(parts => Uri.UnescapeDataString(parts[1]))
            .Single();
    }

    private sealed class FakePageFetcher : IPageFetcher
    {
        public Task<PageFetchResult> FetchAsync(Uri uri, CancellationToken ct)
            => FetchAsync(uri, long.MaxValue, ct);

        public Task<PageFetchResult> FetchAsync(Uri uri, long maxBytes, CancellationToken ct)
        {
            var html = uri.AbsolutePath switch
            {
                "/" => BuildRootHtml(),
                _ => string.Empty,
            };
            if (string.IsNullOrWhiteSpace(html) &&
                uri.AbsolutePath.StartsWith("/page-", StringComparison.OrdinalIgnoreCase))
            {
                html = $"""
                    <!doctype html><html><head><title>{uri.AbsolutePath.Trim('/')}</title></head>
                    <body><main><section><h1>{uri.AbsolutePath.Trim('/')}</h1><p>Generated page.</p></section></main></body></html>
                    """;
            }

            return Task.FromResult(string.IsNullOrWhiteSpace(html)
                ? PageFetchResult.Fail(uri, 404, "not_found")
                : PageFetchResult.Ok(uri, 200, "text/html", html));
        }

        private static string BuildRootHtml()
        {
            var links = string.Concat(Enumerable.Range(1, FakeLinkedPageCount)
                .Select(index => $"""<a href="/page-{index:00}">Page {index:00}</a>"""));
            return $"""
                <!doctype html><html><head><title>Example University</title></head>
                <body><header>{links}</header>
                <main><section><h1>Example University</h1><p>Welcome.</p></section></main></body></html>
                """;
        }
    }

    [Fact]
    public async Task MissingGate_FailsClosed()
    {
        var delivery = new LineArtifactDeliveryService(null!, null!, null!, NullLogger<LineArtifactDeliveryService>.Instance);
        var draft = new HighLevelTaskDraft { DraftId = "draft", OriginalMessage = "document", TaskType = "doc_gen" };
        var error = await delivery.CheckLocalReleaseAsync(draft, "", "a.txt", CancellationToken.None, text: "body");
        error.Should().Be("semantic_release_unavailable");
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RecordingGate(bool allow) : ISemanticReleaseGate
    {
        public List<ReleaseCandidate> Candidates { get; } = [];
        public bool SawArchive { get; private set; }

        public Task<ReleaseDecision> CheckAsync(ReleaseCandidate candidate, CancellationToken cancellationToken)
        {
            Candidates.Add(candidate);
            SawArchive = File.Exists(candidate.FilePath);
            var bytes = candidate.FilePath == null
                ? Encoding.UTF8.GetBytes(candidate.Text!)
                : File.ReadAllBytes(candidate.FilePath);
            return Task.FromResult(new ReleaseDecision(allow, allow ? "matched" : "mismatch",
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
        }
    }

    private sealed class FakeGoogleDriveHandler : HttpMessageHandler
    {
        public int UploadCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("oauth2.googleapis.com/token", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new
                {
                    access_token = "fake-access-token",
                    refresh_token = "fake-refresh-token",
                    scope = "https://www.googleapis.com/auth/drive.file",
                });
            }

            if (url.Contains("oauth2/v2/userinfo", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new { email = "owner@example.com" });
            }

            if (url.Contains("/upload/drive/v3/files", StringComparison.OrdinalIgnoreCase))
            {
                UploadCount++;
                return Json(new
                {
                    id = "drive-site-package",
                    name = "sitecopy-site-package.zip",
                    mimeType = "application/octet-stream",
                    webViewLink = "https://drive.google.com/file/d/drive-site-package/view",
                    webContentLink = "https://drive.google.com/uc?id=drive-site-package&export=download",
                });
            }

            if (url.Contains("/permissions", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new { id = "permission-id" });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}"),
            });
        }

        private static Task<HttpResponseMessage> Json(object body)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }
    }
}
