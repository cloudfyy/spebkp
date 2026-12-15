using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using SpeBackup;
using Xunit;

namespace SpeBackup.Tests;

public sealed class GraphTests
{
    private const string Graph = "https://microsoftgraph.chinacloudapi.cn";
    private static readonly Uri Transfer = new("https://synthetic-transfer" + Cloud.China.TransferSuffixes[0] + "/file");

    [Fact]
    public async Task Delta_honors_retry_after_and_uses_the_last_entry_from_all_pages()
    {
        using var client = Client(
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/root");
                return Json("""{"id":"root"}""");
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/root/delta");
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return response;
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/root/delta");
                return Json($$$"""
                    {"value":[{"id":"one","name":"Folder","parentReference":{"id":"root"},"folder":{}}],
                      "@odata.nextLink":"{{{Graph}}}/v1.0/next"}
                    """);
            },
            request =>
            {
                AssertGraph(request, "/v1.0/next");
                return Json($$$"""{"value":[{"id":"one","deleted":{}}],"@odata.deltaLink":"{{{Graph}}}/v1.0/checkpoint"}""");
            });
        var delta = await Drive(client).ReadDeltaAsync(null, default);
        Assert.Equal(ItemKind.Deleted, Assert.Single(delta.Entries).Value.Kind);
        Assert.Equal($"{Graph}/v1.0/checkpoint", delta.Cursor);
    }

    [Fact]
    public async Task Off_cloud_continuations_are_rejected_without_sending_a_request()
    {
        using var client = Client(
            _ => Json("""{"id":"root"}"""),
            _ => Json("""{"value":[],"@odata.nextLink":"https://external.example.invalid/v1.0/next"}"""));
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).ReadDeltaAsync(null, default));
        Assert.Contains("outside", error.Message);
    }

    [Fact]
    public async Task Download_redirect_does_not_forward_bearer_and_source_etag_is_checked()
    {
        using var client = Client(
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/sample/content");
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = Transfer } };
            },
            request =>
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(Transfer, request.RequestUri);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("a"u8.ToArray()) };
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/sample");
                return Json("""{"id":"sample","size":1,"eTag":"\"changed\""}""");
            });
        using var file = new MemoryStream();
        var item = new Entry("sample", ItemKind.File, "root", "Sample", 1, "\"initial\"");
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).CopyFileAsync(item, file, default));
        Assert.Contains("changed", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ranged_download_refreshes_an_expired_link_and_requires_the_requested_range(bool correctRange)
    {
        var renewed = new Uri(Transfer, "/renewed");
        using var client = Client(
            request => Metadata(request, Transfer),
            request =>
            {
                CheckDownload(request, Transfer);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            },
            request => Metadata(request, renewed),
            request =>
            {
                CheckDownload(request, renewed);
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("abc"u8.ToArray())
                    {
                        Headers = { ContentRange = correctRange ? new ContentRangeHeaderValue(2, 4, 10) : new ContentRangeHeaderValue(3, 5, 10) }
                    }
                };
            });
        var source = await Drive(client).OpenFileRangesAsync(new Entry("sample", ItemKind.File, "root", "Demo", 10, "\"initial\""), default);
        var bytes = new byte[3];
        if (correctRange)
        {
            await source.ReadAsync(2, bytes, default);
            Assert.Equal("abc", Encoding.UTF8.GetString(bytes));
        }
        else
        {
            await Assert.ThrowsAsync<ToolException>(() => source.ReadAsync(2, bytes, default));
        }

        static HttpResponseMessage Metadata(HttpRequestMessage request, Uri url)
        {
            AssertGraph(request, "/v1.0/drives/b%21fixture/items/sample");
            Assert.Null(request.Headers.Range);
            return Json($$"""{"id":"sample","size":10,"eTag":"\"initial\"","@microsoft.graph.downloadUrl":"{{url}}"}""");
        }

        static void CheckDownload(HttpRequestMessage request, Uri url)
        {
            Assert.Equal(url, request.RequestUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("bytes=2-4", request.Headers.Range?.ToString());
        }
    }

    [Fact]
    public async Task Range_ignored_by_the_transfer_host_falls_back_to_a_verified_whole_file_download()
    {
        var bytes = new byte[ScratchDisk.RangeSize + 1];
        bytes[^1] = 42;
        using var client = Client(
            _ => Json($$"""{"id":"sample","size":{{bytes.Length}},"eTag":"\"initial\"","@microsoft.graph.downloadUrl":"{{Transfer}}"}"""),
            request =>
            {
                Assert.NotNull(request.Headers.Range);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("not a range"u8.ToArray()) };
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/sample/content");
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = Transfer } };
            },
            request =>
            {
                Assert.Null(request.Headers.Range);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            },
            _ => Json($$"""{"id":"sample","size":{{bytes.Length}},"eTag":"\"initial\""}"""));
        var drive = Drive(client);
        var item = new Entry("sample", ItemKind.File, "root", "Demo", bytes.Length, "\"initial\"");
        var directory = Directory.CreateTempSubdirectory("spe-range-fallback-");
        try
        {
            using var diagnostics = new StringWriter();
            await using var file = await new ScratchDisk(directory.FullName).DownloadAsync(
                item.Size, (destination, ct) => drive.CopyFileAsync(item, destination, ct),
                ct => drive.OpenFileRangesAsync(item, ct), diagnostics, default);
            Assert.Equal(Format.Hash(SHA256.HashData(bytes)), Format.Hash(await SHA256.HashDataAsync(file.Content)));
            Assert.Contains("Downloading the complete file instead", diagnostics.ToString());
            Assert.Empty(directory.GetFiles("*.part", SearchOption.AllDirectories));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Small_create_fails_on_conflict_and_large_upload_sends_exact_unauthenticated_ranges()
    {
        const int boundary = 32 * 320 * 1024;
        using var client = Client(
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/root:/Sample.txt:/content");
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                Assert.Contains("conflictBehavior=fail", request.RequestUri?.Query);
                return Json("""{"id":"file","size":0,"file":{}}""", HttpStatusCode.Created);
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/root:/Large.txt:/createUploadSession");
                return Json($$"""{"uploadUrl":"{{Transfer}}"}""");
            },
            request =>
            {
                CheckRange(request, 0, boundary - 1, boundary + 3);
                return Json($$"""{"nextExpectedRanges":["{{boundary}}-"]}""", HttpStatusCode.Accepted);
            },
            request =>
            {
                CheckRange(request, boundary, boundary + 2, boundary + 3);
                return Json($$$"""{"id":"large","size":{{{boundary + 3}}},"file":{}}""", HttpStatusCode.Created);
            });
        using var zero = new MemoryStream();
        Assert.Equal("file", (await Drive(client).WriteFileAsync("root", "Sample.txt", null, zero, default)).Id);
        using var large = new MemoryStream(new byte[boundary + 3]);
        Assert.Equal(large.Length, (await Drive(client).WriteFileAsync("root", "Large.txt", null, large, default)).Size);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Saved_upload_session_uses_the_server_offset_and_records_intent_before_the_final_range(bool exists, bool closedRange)
    {
        const int boundary = 32 * 320 * 1024;
        var suffix = closedRange ? $"{boundary}-{boundary + 2}" : $"{boundary}-";
        var savedFinalIntent = false;
        using var client = Client(
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(Transfer, request.RequestUri);
                Assert.Null(request.Headers.Authorization);
                return exists ? Json($$"""{"nextExpectedRanges":["{{suffix}}"]}""") :
                    new HttpResponseMessage(HttpStatusCode.NotFound);
            },
            request =>
            {
                Assert.True(savedFinalIntent);
                CheckRange(request, boundary, boundary + 2, boundary + 3);
                return Json($$$"""{"id":"large","size":{{{boundary + 3}}},"file":{}}""", HttpStatusCode.Created);
            });
        using var content = new MemoryStream(new byte[boundary + 3]);
        var resume = new UploadResume(new UploadSessionState(Transfer.AbsoluteUri), (state, _) =>
        {
            Assert.Equal(Transfer.AbsoluteUri, state.Url);
            savedFinalIntent = state.CommitAttempted;
            return Task.CompletedTask;
        });
        if (exists)
            Assert.Equal("large", (await Drive(client).WriteFileAsync("root", "Demo", null, content, default, resume)).Id);
        else
        {
            await Assert.ThrowsAsync<UploadSessionExpiredException>(() =>
                Drive(client).WriteFileAsync("root", "Demo", null, content, default, resume));
            Assert.False(savedFinalIntent);
        }
    }

    [Theory]
    [InlineData(null, Graph, ".sharepoint.cn")]
    [InlineData("global", "https://graph.microsoft.com", ".sharepoint.com")]
    public async Task Target_verification_uses_the_selected_cloud_and_does_not_forward_authentication(
        string? setting, string graph, string sharePointSuffix)
    {
        var transfer = new Uri($"https://synthetic-transfer{sharePointSuffix}/file");
        using var client = Client(
            request =>
            {
                Assert.Equal(graph, request.RequestUri?.GetLeftPart(UriPartial.Authority));
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = transfer } };
            },
            request =>
            {
                Assert.Equal(transfer, request.RequestUri);
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("test"u8.ToArray()) };
            });
        var drive = new GraphDrive(client, Cloud.ForSetting(setting), new FakeToken(graph), "b!fixture");
        Assert.Equal(Format.Hash(SHA256.HashData("test"u8)), await drive.HashFileAsync("sample", default));
    }

    [Theory]
    [InlineData(null, Graph, "inactive")]
    [InlineData("global", "https://graph.microsoft.com", "inactive")]
    [InlineData("global", "https://graph.microsoft.com", "active")]
    public async Task Provisioning_creates_and_activates_only_the_returned_target(
        string? setting, string graph, string status)
    {
        var type = Guid.NewGuid();
        var calls = 0;
        using var client = Client(
            request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"{graph}/v1.0/storage/fileStorage/containers", request.RequestUri?.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                var content = Assert.IsAssignableFrom<HttpContent>(request.Content);
                using var body = System.Text.Json.JsonDocument.Parse(content.ReadAsStream());
                Assert.Equal(type, body.RootElement.GetProperty("containerTypeId").GetGuid());
                Assert.Equal("Recovery demo", body.RootElement.GetProperty("displayName").GetString());
                Assert.Equal(2, body.RootElement.EnumerateObject().Count());
                return Json($$"""{"id":"b!recovery","status":"{{status}}","containerTypeId":"{{type}}"}""", HttpStatusCode.Created);
            },
            request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"{graph}/v1.0/storage/fileStorage/containers/b%21recovery/activate", request.RequestUri?.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Null(request.Content);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            });
        using var diagnostics = new StringWriter();
        var cloud = Cloud.ForSetting(setting);
        var plan = TargetProvisioning.Parse(" Recovery demo ", type.ToString("D"), apply: true);
        var result = await plan.RunAsync(cloud,
            _ => Task.FromResult(new GraphDrive(client, cloud, new FakeToken(graph), container: null)), diagnostics, default);
        Assert.True(result.Applied);
        Assert.Equal("active", result.Status);
        Assert.Equal("b!recovery", result.TargetContainerId);
        Assert.Equal(status == "inactive" ? 2 : 1, calls);
    }

    [Fact]
    public async Task Provisioning_reports_the_created_id_if_activation_fails()
    {
        var type = Guid.NewGuid();
        using var client = Client(
            _ => Json($$"""{"id":"b!recovery","status":"inactive","containerTypeId":"{{type}}"}""", HttpStatusCode.Created),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var diagnostics = new StringWriter();
        var plan = TargetProvisioning.Parse("Recovery demo", type.ToString("D"), apply: true);
        var error = await Assert.ThrowsAsync<ToolException>(() => plan.RunAsync(Cloud.China,
            _ => Task.FromResult(new GraphDrive(client, Cloud.China, new FakeToken(), container: null)), diagnostics, default));
        Assert.Contains("b!recovery", diagnostics.ToString());
        Assert.Contains("do not repeat creation", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Created)]
    public async Task Failed_or_invalid_creation_is_not_retried_or_activated(HttpStatusCode status)
    {
        var type = Guid.NewGuid();
        var calls = 0;
        using var client = Client(_ =>
        {
            calls++;
            return Json($$"""{"id":"b!recovery","status":"inactive","containerTypeId":"{{Guid.NewGuid()}}"}""", status);
        });
        using var diagnostics = new StringWriter();
        var plan = TargetProvisioning.Parse("Recovery demo", type.ToString("D"), apply: true);
        await Assert.ThrowsAsync<ToolException>(() => plan.RunAsync(Cloud.China,
            _ => Task.FromResult(new GraphDrive(client, Cloud.China, new FakeToken(), container: null)), diagnostics, default));
        Assert.Equal(1, calls);
        Assert.Empty(diagnostics.ToString());
    }

    [Fact]
    public async Task Provisioning_preview_does_not_initialize_the_cloud_client()
    {
        var type = Guid.NewGuid();
        var command = Command.Parse(["create-target", "--name", "Recovery demo", "--container-type-id", type.ToString("D")]);
        var plan = Assert.IsType<TargetProvisioning>(command.Provisioning);
        var result = await plan.RunAsync(Cloud.China, _ => throw new InvalidOperationException("Preview connected to Graph."), TextWriter.Null, default);
        Assert.False(result.Applied);
        Assert.Equal(type, result.ContainerTypeId);
        Assert.Null(result.TargetContainerId);
    }

    [Theory]
    [InlineData("  ", "generated")]
    [InlineData("Demo\nNext", "generated")]
    [InlineData("Demo", "not-a-guid")]
    public void Invalid_provisioning_arguments_are_rejected(string name, string type)
    {
        var typeId = type == "generated" ? Guid.NewGuid().ToString("D") : type;
        Assert.Throws<ToolException>(() => Command.Parse(["create-target", "--name", name, "--container-type-id", typeId, "--apply"]));
        Assert.Throws<ToolException>(() => Command.Parse(["restore", "--container", "b!source", "--checkpoint", "latest", "--apply"]));
    }

    [Fact]
    public void Storage_and_vault_must_match_the_selected_cloud()
    {
        var china = Cloud.ForSetting(null);
        var global = Cloud.ForSetting("global");
        var chinaBlob = $"https://synthetic{china.StorageSuffix}";
        var globalVault = $"https://synthetic{global.VaultSuffix}";

        Cloud.ServiceOrigin(chinaBlob, china.StorageSuffix, "SPE_BLOB_URL");
        Cloud.ServiceOrigin(globalVault, global.VaultSuffix, "SPE_VAULT_URL");
        Assert.Throws<ToolException>(() => Cloud.ServiceOrigin(chinaBlob, global.StorageSuffix, "SPE_BLOB_URL"));
        Assert.Throws<ToolException>(() => Cloud.ServiceOrigin(globalVault, china.VaultSuffix, "SPE_VAULT_URL"));
        Assert.Throws<ToolException>(() => Cloud.ForSetting("unknown"));
    }

    [Theory]
    [InlineData(null, Graph)]
    [InlineData("global", "https://graph.microsoft.com")]
    public async Task Container_property_capture_uses_the_dual_cloud_custom_property_dictionary_without_access_grants(
        string? setting, string graph)
    {
        var type = Guid.NewGuid();
        var cloud = Cloud.ForSetting(setting);
        using var client = Client(
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal($"{graph}/v1.0/storage/fileStorage/containers/b%21fixture", request.RequestUri?.AbsoluteUri);
                return ContainerMetadata(type, "Demo", false);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal($"{graph}/v1.0/storage/fileStorage/containers/b%21fixture/customProperties", request.RequestUri?.AbsoluteUri);
                return Json("""{"@odata.context":"synthetic","TeamCode":{"value":"Blue"},"Filter":{"value":"Demo","isSearchable":true,"isPatternToken":true}}""");
            });
        var drive = new GraphDrive(client, cloud, new FakeToken(graph), "b!fixture");
        var captured = await drive.CaptureContainerAsync(captureAccess: false, captureProperties: true, default);
        Assert.Null(captured.Access);
        var properties = Assert.IsType<ContainerProperties>(captured.Properties);
        Assert.Equal("active", properties.Status);
        Assert.Equal(type, properties.ContainerTypeId);
        Assert.Equal(new ContainerCustomProperty("Blue"), properties.CustomProperties["TeamCode"]);
        Assert.Equal(new ContainerCustomProperty("Demo", true, true), properties.CustomProperties["Filter"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Container_property_restore_only_applies_safe_changes_and_verifies_readback(bool apply, bool confirmed)
    {
        var type = Guid.NewGuid();
        var calls = 0;
        using var client = Client(
            _ => ContainerMetadata(type, "Old", false),
            _ => Json("""{"TeamCode":{"value":"Old"},"Keep":{"value":"Target only"}}"""),
            request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Patch, request.Method);
                AssertGraph(request, "/v1.0/storage/fileStorage/containers/b%21fixture");
                using var body = JsonDocument.Parse(Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsStream());
                Assert.Equal("Demo", body.RootElement.GetProperty("displayName").GetString());
                Assert.Equal("", body.RootElement.GetProperty("description").GetString());
                var setting = Assert.Single(body.RootElement.GetProperty("settings").EnumerateObject());
                Assert.Equal("isOcrEnabled", setting.Name);
                Assert.True(setting.Value.GetBoolean());
                Assert.Equal(3, body.RootElement.EnumerateObject().Count());
                return Json("{}");
            },
            request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Patch, request.Method);
                AssertGraph(request, "/v1.0/storage/fileStorage/containers/b%21fixture/customProperties");
                using var body = JsonDocument.Parse(Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsStream());
                var property = Assert.Single(body.RootElement.EnumerateObject());
                Assert.Equal("TeamCode", property.Name);
                Assert.Equal("Blue", property.Value.GetProperty("value").GetString());
                Assert.True(property.Value.GetProperty("isSearchable").GetBoolean());
                Assert.Equal(2, property.Value.EnumerateObject().Count());
                return Json("{}");
            },
            _ => ContainerMetadata(type, "Demo", true, description: ""),
            _ => confirmed ? Json("""{"TeamCode":{"value":"Blue","isSearchable":true},"Keep":{"value":"Target only"}}""") :
                Json("""{"TeamCode":{"value":"Old"},"Keep":{"value":"Target only"}}"""));
        var saved = new ContainerProperties("b!source", type, "Demo", "", "inactive",
            JsonSerializer.SerializeToElement(new
            {
                isOcrEnabled = true, isItemVersioningEnabled = false, itemMajorVersionLimit = 25, otherSetting = true
            }),
            new Dictionary<string, ContainerCustomProperty>
            {
                ["TeamCode"] = new("Blue", IsSearchable: true),
                ["Filter"] = new("Demo", IsPatternToken: true)
            });
        var restore = new ContainerPropertyRestore(Drive(client));
        if (apply && !confirmed)
        {
            var error = await Assert.ThrowsAsync<ToolException>(() => restore.RunAsync("checkpoint", saved, true, default));
            Assert.Contains("could not be verified", error.Message);
        }
        else
        {
            var result = await restore.RunAsync("checkpoint", saved, apply, default);
            Assert.Equal(apply, result.Applied);
            Assert.Equal(new[] { "displayName", "description" }, result.Properties);
            Assert.Equal("isOcrEnabled", Assert.Single(result.Settings));
            Assert.Equal(1, result.CustomProperties);
            Assert.Equal(3, result.SkippedSettings);
            Assert.Equal(1, result.SkippedCustomProperties);
        }
        Assert.Equal(apply ? 2 : 0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Container_property_restore_rejects_an_inactive_or_different_type_target(bool differentType)
    {
        var type = Guid.NewGuid();
        using var client = Client(
            _ => ContainerMetadata(differentType ? Guid.NewGuid() : type, "Target", false,
                status: differentType ? "active" : "inactive"),
            _ => Json("{}"));
        var saved = new ContainerProperties("b!source", type, "Source", null, "active", null, []);
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            new ContainerPropertyRestore(Drive(client)).RunAsync("checkpoint", saved, true, default));
        Assert.Contains("active target of the same container type", error.Message);
    }

    [Fact]
    public void Container_property_restore_requires_a_point_and_target_and_defaults_to_preview()
    {
        string[] command = ["restore-container-properties", "--container", "b!source"];
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--checkpoint", "latest"]));
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--target-container", "b!target"]));
        string[] valid = [..command, "--checkpoint", "latest", "--target-container", "b!target"];
        Assert.False(Command.Parse(valid).Apply);
        Assert.True(Command.Parse([..valid, "--apply"]).Apply);
    }

    private static HttpResponseMessage ContainerMetadata(
        Guid type, string name, bool ocr, string description = "Previous", string status = "active") =>
        Json(JsonSerializer.Serialize(new
        {
            id = "b!fixture", containerTypeId = type, displayName = name, status, description,
            settings = new { isOcrEnabled = ocr, isItemVersioningEnabled = true, itemMajorVersionLimit = 50 }
        }));

    private static GraphDrive Drive(HttpClient client) => new(client, Cloud.China, new FakeToken(), "b!fixture");
    private static HttpClient Client(params Func<HttpRequestMessage, HttpResponseMessage>[] calls) => new(new Responses(calls));

    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static void AssertGraph(HttpRequestMessage request, string path)
    {
        Assert.Equal(path, request.RequestUri?.AbsolutePath);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
    }

    private static void CheckRange(HttpRequestMessage request, long from, long to, long total)
    {
        Assert.Equal(Transfer, request.RequestUri);
        Assert.Null(request.Headers.Authorization);
        Assert.Equal(new ContentRangeHeaderValue(from, to, total), request.Content?.Headers.ContentRange);
        Assert.Equal(to - from + 1, request.Content?.Headers.ContentLength);
    }

    private sealed class Responses(Func<HttpRequestMessage, HttpResponseMessage>[] calls) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> handlers = new(calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handlers.Dequeue()(request));
    }

    private sealed class FakeToken(string graph = Graph) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal($"{graph}/.default", Assert.Single(requestContext.Scopes));
            return new AccessToken("synthetic-value", DateTimeOffset.UtcNow.AddMinutes(5));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
