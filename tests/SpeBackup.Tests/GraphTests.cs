using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Azure.Core;
using SpeBackup;
using SpeSeed;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Small_create_fails_on_conflict_and_large_upload_sends_exact_unauthenticated_ranges(bool replace)
    {
        const int boundary = 32 * 320 * 1024;
        var existing = replace ? new TargetItem("existing-file", ItemKind.File, 8, "\"original\"") : null;
        var acknowledged = new List<(long Bytes, long Total)>();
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
                AssertGraph(request, replace
                    ? "/v1.0/drives/b%21fixture/items/existing-file/createUploadSession"
                    : "/v1.0/drives/b%21fixture/items/root:/Large.txt:/createUploadSession");
                Assert.Equal(HttpMethod.Post, request.Method);
                if (replace)
                    Assert.Equal("\"original\"", Assert.Single(request.Headers.IfMatch).ToString());
                else
                    Assert.Empty(request.Headers.IfMatch);
                Assert.NotNull(request.Content);
                using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                var item = body.RootElement.GetProperty("item");
                Assert.Equal(["@microsoft.graph.conflictBehavior", "name"], item.EnumerateObject().Select(property => property.Name));
                Assert.Equal(replace ? "replace" : "fail", item.GetProperty("@microsoft.graph.conflictBehavior").GetString());
                Assert.Equal("Large.txt", item.GetProperty("name").GetString());
                return Json($$"""{"uploadUrl":"{{Transfer}}"}""");
            },
            request =>
            {
                CheckRange(request, 0, boundary - 1, boundary + 3);
                Assert.Empty(acknowledged);
                return Json($$"""{"nextExpectedRanges":["{{boundary}}-"]}""", HttpStatusCode.Accepted);
            },
            request =>
            {
                CheckRange(request, boundary, boundary + 2, boundary + 3);
                Assert.Equal(((long)boundary, boundary + 3L), Assert.Single(acknowledged));
                return Throttled(TimeSpan.Zero);
            },
            request =>
            {
                CheckRange(request, boundary, boundary + 2, boundary + 3);
                return Json($$$"""{"id":"large","size":{{{boundary + 3}}},"file":{}}""", HttpStatusCode.Created);
            });
        var drive = Drive(client);
        drive.UploadRangeAcknowledged += (bytes, total) => acknowledged.Add((bytes, total));
        using var zero = new MemoryStream();
        Assert.Equal("file", (await drive.WriteFileAsync("root", "Sample.txt", null, zero, default)).Id);
        Assert.Empty(acknowledged);
        using var large = new MemoryStream(new byte[boundary + 3]);
        Assert.Equal(large.Length, (await drive.WriteFileAsync("root", "Large.txt", existing, large, default)).Size);
        Assert.Equal(((long)boundary, large.Length), Assert.Single(acknowledged));
    }

    [Fact]
    public async Task A_rejected_upload_session_reports_redacted_graph_details_without_changing_the_failure()
    {
        var requestId = Guid.NewGuid();
        var containerId = "b!" + Guid.NewGuid().ToString("N");
        const string privateUri = "https://transfer.example.invalid/session?ticket=synthetic-ticket";
        const string privateToken = "synthetic-credential";
        using var client = Client(request =>
        {
            AssertGraph(request, "/v1.0/drives/b%21fixture/items/root:/Large.txt:/createUploadSession");
            Assert.Equal(HttpMethod.Post, request.Method);
            return Json(JsonSerializer.Serialize(new
            {
                error = new
                {
                    code = "invalidRequest",
                    message = $"Unsupported upload option for {containerId} at {privateUri}. Bearer {privateToken}",
                    innerError = new Dictionary<string, object> { ["code"] = "invalidUploadSession", ["request-id"] = requestId }
                }
            }), HttpStatusCode.BadRequest);
        });
        var drive = Drive(client);
        var failures = new List<UploadSessionFailure>();
        drive.UploadSessionFailed += failures.Add;
        using var payload = new MemoryStream(new byte[32 * 320 * 1024 + 1]);

        var error = await Assert.ThrowsAsync<ToolException>(() => drive.WriteFileAsync("root", "Large.txt", null, payload, default));
        Assert.Equal("Could not create an upload session (HTTP 400).", error.Message);
        var failure = Assert.Single(failures);
        Assert.Equal(400, failure.HttpStatus);
        Assert.Equal(payload.Length, failure.FileBytes);
        Assert.Equal(requestId, failure.RequestId);
        Assert.Equal("invalidRequest", failure.ErrorCode);
        Assert.Equal("invalidUploadSession", failure.InnerErrorCode);
        var message = Assert.IsType<string>(failure.Message);
        Assert.Contains("Unsupported upload option", message);
        Assert.DoesNotContain(privateUri, message);
        Assert.DoesNotContain(privateToken, message);
        Assert.DoesNotContain(containerId, message);
    }

    [Theory]
    [InlineData(0, "not valid JSON")]
    [InlineData(32768, "exceeded the diagnostic size limit")]
    public async Task Unreadable_upload_session_diagnostics_preserve_the_http_failure(int size, string reason)
    {
        using var client = Client(_ => Json(size == 0 ? "<html>error</html>" : new string('x', size), HttpStatusCode.BadRequest));
        var drive = Drive(client);
        var failures = new List<UploadSessionFailure>();
        drive.UploadSessionFailed += failures.Add;
        using var payload = new MemoryStream(new byte[32 * 320 * 1024 + 1]);

        var error = await Assert.ThrowsAsync<ToolException>(() => drive.WriteFileAsync("root", "Large.txt", null, payload, default));
        Assert.Contains("HTTP 400", error.Message);
        var failure = Assert.Single(failures);
        Assert.Null(failure.Message);
        Assert.Contains(reason, failure.DetailsUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_throttled_small_upload_replays_the_same_body_and_precondition(bool replace)
    {
        var existing = replace ? new TargetItem("file", ItemKind.File, 6, "\"original\"") : null;
        using var client = AsyncClient(request => RespondAsync(request, HttpStatusCode.TooManyRequests),
            request => RespondAsync(request, replace ? HttpStatusCode.OK : HttpStatusCode.Created));
        using var content = new MemoryStream("record"u8.ToArray());
        var result = await Drive(client).WriteFileAsync("root", "Sample.txt", existing, content, default);
        Assert.Equal("file", result.Id);
        Assert.Equal(6, content.Length);

        async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, HttpStatusCode status)
        {
            AssertGraph(request, replace ? "/v1.0/drives/b%21fixture/items/file/content" : "/v1.0/drives/b%21fixture/items/root:/Sample.txt:/content");
            Assert.Equal(HttpMethod.Put, request.Method);
            if (replace)
                Assert.Equal("\"original\"", Assert.Single(request.Headers.IfMatch).Tag);
            else
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            var body = Assert.IsAssignableFrom<HttpContent>(request.Content);
            Assert.Equal("record", Encoding.UTF8.GetString(await body.ReadAsByteArrayAsync()));
            return status == HttpStatusCode.TooManyRequests ? Throttled(TimeSpan.Zero) :
                Json("""{"id":"file","size":6,"file":{}}""", status);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Graph_write_retry_respects_retry_after_seconds_and_http_dates(bool useDate)
    {
        var clock = new Stopwatch();
        using var client = Client(
            request =>
            {
                Assert.Equal(HttpMethod.Patch, request.Method);
                var response = Throttled(TimeSpan.FromSeconds(1));
                if (useDate)
                {
                    var serverTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    response.Headers.Date = serverTime;
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(serverTime.AddSeconds(1));
                }
                clock.Start();
                return response;
            },
            request =>
            {
                Assert.Equal(HttpMethod.Patch, request.Method);
                Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(950));
                return Json("{}");
            });
        await Drive(client).PatchContainerPropertiesAsync(new() { ["description"] = "Example" }, default);
    }

    [Fact]
    public async Task A_throttled_write_holds_requests_that_were_already_acquiring_a_token()
    {
        using var client = Client(_ => Throttled(TimeSpan.FromMinutes(1)));
        var token = new DelayedFirstToken();
        var drive = new GraphDrive(client, Cloud.China, token, "b!fixture");
        using var stop = new CancellationTokenSource();
        var read = drive.RootIdAsync(stop.Token);
        await token.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var write = drive.PatchContainerPropertiesAsync(new() { ["description"] = "Example" }, stop.Token);
        token.Release();
        var observation = Task.Delay(TimeSpan.FromMilliseconds(100));
        var finished = await Task.WhenAny(read, write, observation);
        stop.Cancel();
        Assert.Same(observation, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Theory]
    [InlineData(0, 5, "retry limit")]
    [InlineData(360, 1, "longer than five minutes")]
    public async Task Throttling_stops_with_a_safe_error_after_bounded_attempts_or_a_long_hint(int seconds, int attempts, string reason)
    {
        var calls = 0;
        Func<HttpRequestMessage, HttpResponseMessage> respond = _ =>
        {
            calls++;
            return Throttled(TimeSpan.FromSeconds(seconds));
        };
        using var client = Client(Enumerable.Repeat(respond, attempts).ToArray());
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).CreateFolderAsync("root", "Example", default));
        Assert.Equal(attempts, calls);
        Assert.Contains("429", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain("private error details", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Configured_retry_budget_caps_throttled_writes(int maxRetries)
    {
        var calls = 0;
        Func<HttpRequestMessage, HttpResponseMessage> respond = _ =>
        {
            calls++;
            return Throttled(TimeSpan.Zero);
        };
        using var client = Client(Enumerable.Repeat(respond, maxRetries + 1).ToArray());
        var drive = new GraphDrive(client, Cloud.China, new FakeToken(), "b!fixture", new GraphRetryOptions(MaxRetries: maxRetries));
        var retries = new List<int>();
        drive.RetryScheduled += (attempt, delay, status) =>
        {
            Assert.Equal(TimeSpan.Zero, delay);
            Assert.Equal<HttpStatusCode?>(HttpStatusCode.TooManyRequests, status);
            retries.Add(attempt);
        };

        var error = await Assert.ThrowsAsync<ToolException>(() => drive.CreateFolderAsync("root", "Example", default));
        Assert.Equal(maxRetries + 1, calls);
        Assert.Equal(Enumerable.Range(1, maxRetries), retries);
        Assert.Contains("retry limit", error.Message);
    }

    [Fact]
    public async Task A_retry_after_hint_above_the_configured_limit_is_not_replayed_early()
    {
        using var client = Client(_ => Throttled(TimeSpan.FromSeconds(2)));
        var drive = new GraphDrive(client, Cloud.China, new FakeToken(), "b!fixture", new GraphRetryOptions(MaxDelaySeconds: 1));

        var error = await Assert.ThrowsAsync<ToolException>(() => drive.RootIdAsync(default));
        Assert.Contains("configured limit of 1 s", error.Message);
    }

    [Fact]
    public async Task Configured_initial_backoff_is_reported_before_a_cancellable_retry()
    {
        using var client = Client(_ => Json("{}", HttpStatusCode.ServiceUnavailable));
        var drive = new GraphDrive(client, Cloud.China, new FakeToken(), "b!fixture",
            new GraphRetryOptions(InitialDelayMs: 1000, MaxDelaySeconds: 1));
        using var stop = new CancellationTokenSource();
        var scheduled = false;
        drive.RetryScheduled += (attempt, delay, status) =>
        {
            Assert.Equal(1, attempt);
            Assert.Equal(TimeSpan.FromSeconds(1), delay);
            Assert.Equal<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable, status);
            scheduled = true;
            stop.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drive.RootIdAsync(stop.Token));
        Assert.True(scheduled);
    }

    [Fact]
    public async Task A_graph_write_with_an_uncertain_service_error_is_not_replayed()
    {
        using var client = Client(_ => Json("{}", HttpStatusCode.ServiceUnavailable));
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).CreateFolderAsync("root", "Example", default));
        Assert.Contains("HTTP 503", error.Message);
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
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Failed_or_invalid_creation_is_not_retried_or_activated(HttpStatusCode status)
    {
        var type = Guid.NewGuid();
        var calls = 0;
        using var client = Client(_ =>
        {
            calls++;
            return status == HttpStatusCode.TooManyRequests ? Throttled(TimeSpan.FromSeconds(2)) :
                Json($$"""{"id":"b!recovery","status":"inactive","containerTypeId":"{{Guid.NewGuid()}}"}""", status);
        });
        using var diagnostics = new StringWriter();
        var plan = TargetProvisioning.Parse("Recovery demo", type.ToString("D"), apply: true);
        var error = await Assert.ThrowsAsync<ToolException>(() => plan.RunAsync(Cloud.China,
            _ => Task.FromResult(new GraphDrive(client, Cloud.China, new FakeToken(), container: null)), diagnostics, default));
        Assert.Equal(1, calls);
        Assert.Empty(diagnostics.ToString());
        if (status == HttpStatusCode.TooManyRequests)
            Assert.Contains("Wait at least 2 seconds", error.Message);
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
    [InlineData("BACKUP")]
    [InlineData("RESTORE")]
    public async Task Worker_certificate_mode_does_not_require_a_vault_or_fall_back_to_a_secret(string role)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=spe-worker-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddDays(1));
        using var client = Client();
        var directory = Directory.CreateTempSubdirectory("spe-test-certificate-");
        var path = Path.Combine(directory.FullName, "worker.pem");
        var secretSetting = $"SPE_{role}_SECRET_NAME";
        var certificateSetting = $"SPE_{role}_CERTIFICATE_PATH";
        var thumbprintSetting = $"SPE_{role}_CERTIFICATE_THUMBPRINT";
        var settings = new Dictionary<string, string?>
        {
            ["SPE_TENANT_ID"] = Guid.NewGuid().ToString("D"),
            [$"SPE_{role}_CLIENT_ID"] = Guid.NewGuid().ToString("D"),
            ["SPE_MI_CLIENT_ID"] = null,
            ["SPE_VAULT_URL"] = null,
            [secretSetting] = null,
            [certificateSetting] = path,
            [thumbprintSetting] = null
        };
        var original = settings.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            await File.WriteAllTextAsync(path, certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
            foreach (var (name, value) in settings)
                Environment.SetEnvironmentVariable(name, value);

            var service = new AzureServices(Cloud.China);
            Assert.Equal("b!fixture", (await service.DriveAsync(client, "b!fixture", role, default)).ContainerId);

            Environment.SetEnvironmentVariable(thumbprintSetting, certificate.Thumbprint.ToLowerInvariant());
            Assert.Equal("b!fixture", (await service.DriveAsync(client, "b!fixture", role, default)).ContainerId);

            var otherThumbprint = (certificate.Thumbprint[0] == '0' ? "1" : "0") + certificate.Thumbprint[1..];
            Environment.SetEnvironmentVariable(thumbprintSetting, otherThumbprint);
            var mismatch = await Assert.ThrowsAsync<ToolException>(() => service.DriveAsync(client, "b!fixture", role, default));
            Assert.Contains($"does not match {thumbprintSetting}", mismatch.Message);

            Environment.SetEnvironmentVariable(thumbprintSetting, certificate.GetCertHashString(HashAlgorithmName.SHA256));
            var wrongType = await Assert.ThrowsAsync<ToolException>(() => service.DriveAsync(client, "b!fixture", role, default));
            Assert.Contains("SHA-1 certificate thumbprint", wrongType.Message);

            Environment.SetEnvironmentVariable(thumbprintSetting, certificate.Thumbprint);
            Environment.SetEnvironmentVariable(secretSetting, "not-a-fallback");
            var conflict = await Assert.ThrowsAsync<ToolException>(() => service.DriveAsync(client, "b!fixture", role, default));
            Assert.Contains("Configure only one", conflict.Message);

            Environment.SetEnvironmentVariable(secretSetting, null);
            Environment.SetEnvironmentVariable(certificateSetting, Path.Combine(directory.FullName, "uninstalled.pem"));
            var missing = await Assert.ThrowsAsync<ToolException>(() => service.DriveAsync(client, "b!fixture", role, default));
            Assert.Contains("existing PEM file", missing.Message);
        }
        finally
        {
            foreach (var (name, value) in original)
                Environment.SetEnvironmentVariable(name, value);
            File.Delete(path);
            directory.Delete();
        }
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

    [Theory]
    [InlineData(null, Graph)]
    [InlineData("global", "https://graph.microsoft.com")]
    public async Task File_metadata_capture_follows_columns_pages_and_only_archives_declared_fields(string? setting, string graph)
    {
        var next = $"{graph}{MetadataColumnsPath}?$skiptoken=next";
        using var client = Client(
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json($$$"""{"value":[{"name":"Title","readOnly":false,"text":{"maxLength":255}}],"@odata.nextLink":"{{{next}}}"}""");
            },
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(next, request.RequestUri?.AbsoluteUri);
                return Json("""{"value":[{"name":"Reviewer","personOrGroup":{},"@odata.type":"test"}]}""");
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/sourceFile");
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("?$expand=listItem($expand=fields)", request.RequestUri?.Query);
                return Json("""
                    {
                      "id":"sourceFile","file":{},"size":4,"cTag":"bytes-tag","eTag":"new-properties-tag",
                      "createdDateTime":"2025-01-02T03:04:05Z","lastModifiedDateTime":"2025-01-02T04:05:06Z",
                      "createdBy":{"user":{"displayName":"Synthetic Author"}},
                      "lastModifiedBy":{"application":{"displayName":"Synthetic App"}},
                      "@microsoft.graph.downloadUrl":"https://download.example.invalid",
                      "listItem":{"fields":{
                         "Title":"Archived title",
                         "Reviewer":{"displayName":"Synthetic Reviewer","@odata.type":"identity"},
                         "ReviewerLookupId":"7",
                         "Unlisted":"Not captured"
                      }}
                    }
                    """);
            });
        var drive = new GraphDrive(client, Cloud.ForSetting(setting), new FakeToken(graph), "b!fixture");
        var report = await drive.CaptureFileMetadataAsync(
            [new Entry("sourceFile", ItemKind.File, Size: 4, ETag: "old-properties-tag", CTag: "bytes-tag")], 1, default);
        Assert.Equal("b!fixture", report.ContainerId);
        Assert.Equal(new[] { "Reviewer", "Title" }, report.Columns.Keys.Order(StringComparer.Ordinal));
        var file = Assert.Single(report.Files).Value;
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), file.CreatedAt);
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 4, 5, 6, TimeSpan.Zero), file.ModifiedAt);
        Assert.Equal("Synthetic Author", file.CreatedBy?.GetProperty("user").GetProperty("displayName").GetString());
        Assert.Equal("Synthetic App", file.ModifiedBy?.GetProperty("application").GetProperty("displayName").GetString());
        Assert.Equal("Archived title", file.Fields["Title"].GetString());
        Assert.Equal("7", file.LookupIds["Reviewer"].GetString());
        var saved = JsonSerializer.Serialize(report, Format.Json);
        Assert.DoesNotContain("downloadUrl", saved);
        Assert.DoesNotContain("Unlisted", saved);
        Assert.DoesNotContain("@odata.", saved);
    }

    [Fact]
    public async Task Seed_column_provisioning_creates_only_missing_optional_text_columns_and_can_be_repeated()
    {
        const string existing = """{"value":[{"name":"FixtureTag","readOnly":false,"text":{"maxLength":80}}]}""";
        const string complete = """
            {"value":[{"name":"FixtureTag","readOnly":false,"text":{"maxLength":80}},
            {"name":"FixtureLabel","readOnly":false,"required":false,"text":{"maxLength":255,"allowMultipleLines":false}}]}
            """;
        using var client = Client(
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json(existing);
            },
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.NotNull(request.Content);
                using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                var definition = body.RootElement;
                Assert.Equal("FixtureLabel", definition.GetProperty("name").GetString());
                Assert.False(definition.GetProperty("required").GetBoolean());
                Assert.False(definition.GetProperty("hidden").GetBoolean());
                Assert.False(definition.TryGetProperty("defaultValue", out _));
                var text = definition.GetProperty("text");
                Assert.False(text.GetProperty("allowMultipleLines").GetBoolean());
                Assert.False(text.GetProperty("appendChangesToExistingText").GetBoolean());
                Assert.Equal(255, text.GetProperty("maxLength").GetInt32());
                return Json("""{"name":"FixtureLabel"}""", HttpStatusCode.Created);
            },
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json(complete);
            },
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json(complete);
            });

        var drive = Drive(client);
        var first = await SeedColumns.CreateMissingAsync(drive, ["FixtureTag", "FixtureLabel"], default);
        Assert.Equal("FixtureLabel", Assert.Single(first.Created));
        Assert.Equal("FixtureTag", Assert.Single(first.Existing));

        var second = await SeedColumns.CreateMissingAsync(drive, ["FixtureTag", "FixtureLabel"], default);
        Assert.Empty(second.Created);
        Assert.Equal(["FixtureTag", "FixtureLabel"], second.Existing);
    }

    [Theory]
    [InlineData("FixtureTag", "not writable plain text")]
    [InlineData("fixturetag", "different casing")]
    public async Task Seed_column_provisioning_rejects_conflicts_before_creating_any_missing_columns(string actual, string reason)
    {
        using var client = Client(request =>
        {
            AssertGraph(request, MetadataColumnsPath);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json($$$"""{"value":[{"name":"{{{actual}}}","readOnly":true,"text":{"maxLength":255}}]}""");
        });

        var error = await Assert.ThrowsAsync<ToolException>(() =>
            SeedColumns.CreateMissingAsync(Drive(client), ["FixtureLabel", "FixtureTag"], default));
        Assert.Contains(reason, error.Message);
        Assert.Contains("No columns were created", error.Message);
    }

    [Fact]
    public async Task Seed_column_provisioning_requires_the_created_column_to_be_observable()
    {
        using var client = Client(
            _ => Json("""{"value":[]}"""),
            _ => Json("""{"name":"FixtureTag"}""", HttpStatusCode.Created),
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json("""{"value":[]}""");
            });

        var error = await Assert.ThrowsAsync<ToolException>(() =>
            SeedColumns.CreateMissingAsync(Drive(client), ["FixtureTag"], default));
        Assert.Contains("Graph did not confirm 'FixtureTag'", error.Message);
    }

    [Fact]
    public async Task Folder_column_update_uses_the_list_item_fields_endpoint_and_its_etag()
    {
        using var client = Client(
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/testFolder");
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("?$expand=listItem($expand=fields)", request.RequestUri?.Query);
                return Json("""{"id":"testFolder","folder":{},"listItem":{"eTag":"\"folder-fields\"","fields":{}}}""");
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/testFolder/listItem/fields");
                Assert.Equal(HttpMethod.Patch, request.Method);
                Assert.Equal("\"folder-fields\"", Assert.Single(request.Headers.IfMatch).ToString());
                Assert.NotNull(request.Content);
                using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal("seed-tag", body.RootElement.GetProperty("FixtureTag").GetString());
                return Json("{}");
            });
        var drive = new GraphDrive(client, Cloud.China, new FakeToken(Graph), "b!fixture");
        var folder = await drive.ReadItemFieldsAsync("testFolder", ItemKind.Folder, default);
        await drive.PatchItemFieldsAsync(folder.Item.Id, folder.RequireConditionalETag(),
            new Dictionary<string, JsonElement> { ["FixtureTag"] = JsonSerializer.SerializeToElement("seed-tag") }, default);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    public async Task Seed_cleanup_recycles_only_the_verified_file_with_its_etag(HttpStatusCode deleteStatus)
    {
        var root = $"spe-seed-{Format.NewId()}";
        var path = $"{root}/nested/sample.bin";
        var hash = Format.Hash(SHA256.HashData("seed"u8));
        var plan = new SeedCleanup("b!fixture", root, [new(path, "test-file", 4, hash)], [$"{root}/unconfirmed.bin"]);
        var deleteSent = false;
        using var progress = new StringWriter();
        using var client = Client(
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/root");
                return Json("""{"id":"test-root"}""");
            },
            request =>
            {
                AssertGraph(request, $"/v1.0/drives/b%21fixture/root:/{path}");
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json("""{"id":"test-file","file":{},"size":4,"eTag":"\"before-hash\""}""");
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/test-file/content");
                Assert.Equal(HttpMethod.Get, request.Method);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("seed") };
            },
            request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/test-file");
                Assert.Equal(HttpMethod.Delete, request.Method);
                Assert.Equal("\"before-hash\"", Assert.Single(request.Headers.IfMatch).ToString());
                Assert.Contains("Seed cleanup file 1/1: checking identity and content (4 expected bytes).", progress.ToString());
                Assert.DoesNotContain("files checked:", progress.ToString());
                deleteSent = true;
                return new HttpResponseMessage(deleteStatus);
            });

        var outcome = Assert.Single(await plan.ApplyAsync(Drive(client), default, progress));
        Assert.True(deleteSent);
        Assert.Equal(path, outcome.Path);
        Assert.Equal(deleteStatus switch
        {
            HttpStatusCode.NoContent => FileRecycleStatus.Recycled,
            HttpStatusCode.NotFound => FileRecycleStatus.NotFound,
            _ => FileRecycleStatus.VerificationFailed
        }, outcome.Status);
        var recycled = deleteStatus == HttpStatusCode.NoContent ? 1 : 0;
        var output = progress.ToString();
        Assert.Contains($"Seed cleanup files checked: 1/1; recycled: {recycled}; result: {outcome.Status}.", output);
        Assert.DoesNotContain(path, output);
        Assert.DoesNotContain("test-file", output);
    }

    [Theory]
    [InlineData("replacement-file")]
    [InlineData("test-file")]
    public async Task Seed_cleanup_leaves_replaced_or_edited_files_untouched(string observedId)
    {
        var path = $"spe-seed-{Format.NewId()}/nested/sample.bin";
        var calls = new List<Func<HttpRequestMessage, HttpResponseMessage>>
        {
            request =>
            {
                AssertGraph(request, $"/v1.0/drives/b%21fixture/root:/{path}");
                return Json($$"""{"id":"{{observedId}}","file":{},"size":4,"eTag":"\"before-hash\""}""");
            }
        };
        if (observedId == "test-file")
            calls.Add(request =>
            {
                AssertGraph(request, "/v1.0/drives/b%21fixture/items/test-file/content");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("edit") };
            });
        using var client = Client([.. calls]);
        var outcome = await Drive(client).RecycleMatchingFileAsync(path, "test-file", 4, Format.Hash(SHA256.HashData("seed"u8)), default);
        Assert.Equal(FileRecycleStatus.VerificationFailed, outcome);
    }

    [Theory]
    [InlineData("moved", null, "changed")]
    [InlineData(null, "unrelated", "changed")]
    [InlineData(null, null, "outside the configured Graph")]
    public async Task File_metadata_capture_refuses_changed_files_and_cross_cloud_paging(string? ctag, string? etag, string message)
    {
        using var client = Client(
            _ => ctag is null && etag is null
                ? Json("""{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/storage/fileStorage/containers/b!fixture/columns"}""")
                : Json("""{"value":[]}"""),
            _ => Json("""{"id":"sourceFile","file":{},"size":4,"cTag":"bytes-tag","eTag":"properties-tag","listItem":{"fields":{}}}"""));
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).CaptureFileMetadataAsync(
            [new Entry("sourceFile", ItemKind.File, Size: 4, ETag: etag, CTag: ctag)], 1, default));
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("apply")]
    [InlineData("conflict")]
    [InlineData("unverified")]
    public async Task File_metadata_restore_limits_writes_to_verified_files_and_compatible_columns(string mode)
    {
        var columns = MetadataColumns("""
            [
              {"name":"Title","readOnly":false,"text":{"maxLength":32}},
              {"name":"Approved","readOnly":false,"boolean":{}},
              {"name":"Score","readOnly":false,"number":{"minimum":0,"maximum":10}},
              {"name":"Stage","readOnly":false,"choice":{"displayAs":"dropDownMenu","choices":["Todo","Done"]}},
              {"name":"Stable","readOnly":false,"boolean":{}},
              {"name":"Author","readOnly":false,"text":{}},
              {"name":"Notes","readOnly":false,"text":{"appendChangesToExistingText":true}},
              {"name":"Reviewer","readOnly":false,"personOrGroup":{}},
              {"name":"OnlySource","readOnly":false,"text":{}},
              {"name":"Nullable","readOnly":false,"text":{}},
              {"name":"WrongType","readOnly":false,"text":{}},
              {"name":"TooHigh","readOnly":false,"number":{"maximum":10}},
              {"name":"Multi","readOnly":false,"choice":{"displayAs":"checkBoxes","choices":["Done"]}},
              {"name":"Hidden","readOnly":false,"hidden":true,"text":{}}
            ]
            """);
        var targetColumns = new Dictionary<string, JsonElement>(columns);
        targetColumns.Remove("OnlySource");
        targetColumns["WrongType"] = JsonSerializer.SerializeToElement(new { name = "WrongType", readOnly = false, number = new { } });
        var file = SavedFields("""
            {"Title":"Archive text","Approved":true,"Score":2,"Stage":"Done","Stable":true,
             "Author":"Historical user","Notes":"Append text","Reviewer":"Synthetic Reviewer","OnlySource":"Unavailable",
             "Nullable":null,"WrongType":"Not a number","TooHigh":11,"Multi":["Done"],"Hidden":"Audit only"}
            """) with { LookupIds = new() { ["Reviewer"] = JsonSerializer.SerializeToElement("7") } };
        var report = new FileMetadataReport("b!source", columns, new() { ["original"] = file, ["excluded"] = file });
        var (snapshot, audit) = MetadataRestoreJob();
        var apply = mode != "preview";
        var hashes = 0;
        var writes = 0;
        var reads = 0;
        var responses = new List<Func<HttpRequestMessage, HttpResponseMessage>>
        {
            request =>
            {
                AssertGraph(request, MetadataColumnsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json(JsonSerializer.Serialize(new { value = targetColumns.Values }));
            },
            request =>
            {
                AssertGraph(request, MetadataItemPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                reads++;
                return MetadataItem("""{"Title":"Target text","Stable":true,"TargetOnly":"Keep","Nullable":"Keep"}""");
            },
            request =>
            {
                AssertGraph(request, $"{MetadataItemPath}/content");
                Assert.Equal(HttpMethod.Get, request.Method);
                hashes++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("test") };
            }
        };
        if (apply)
        {
            responses.Add(request =>
            {
                AssertGraph(request, $"{MetadataItemPath}/listItem/fields");
                Assert.Equal(HttpMethod.Patch, request.Method);
                Assert.Equal("\"list-tag\"", Assert.Single(request.Headers.IfMatch).ToString());
                using var body = JsonDocument.Parse(Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsStream());
                var fields = body.RootElement;
                Assert.Equal(new[] { "Approved", "Score", "Stage", "Title" },
                    fields.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
                Assert.True(fields.GetProperty("Approved").GetBoolean());
                Assert.Equal(2, fields.GetProperty("Score").GetInt32());
                Assert.Equal("Done", fields.GetProperty("Stage").GetString());
                Assert.Equal("Archive text", fields.GetProperty("Title").GetString());
                writes++;
                return mode == "conflict" ? Json("{}", HttpStatusCode.PreconditionFailed) : Json("{}");
            });
            if (mode != "conflict")
                responses.Add(request =>
                {
                    AssertGraph(request, MetadataItemPath);
                    Assert.Equal(HttpMethod.Get, request.Method);
                    reads++;
                    return mode == "unverified" ? MetadataItem("""{"Title":"Target text"}""") :
                        MetadataItem("""{"Title":"Archive text","Approved":true,"Score":2.0,"Stage":"Done","TargetOnly":"Keep"}""");
                });
        }

        using var client = Client(responses.ToArray());
        var restore = new FileMetadataRestore(Drive(client));
        if (mode is "conflict" or "unverified")
        {
            var error = await Assert.ThrowsAsync<ToolException>(() =>
                restore.RunAsync(snapshot, report, audit, MetadataRunId, apply, default));
            Assert.Contains(mode == "conflict" ? "HTTP 412" : "could not be verified", error.Message);
            Assert.DoesNotContain("Archive text", error.Message);
        }
        else
        {
            var result = await restore.RunAsync(snapshot, report, audit, MetadataRunId, apply, default);
            Assert.Equal(new FileMetadataRestoreResult(snapshot.Point.Id, MetadataRunId, apply, 1, 1, 4, 9), result);
            Assert.DoesNotContain("Archive text", JsonSerializer.Serialize(result, Format.Json));
        }
        Assert.Equal(1, hashes);
        Assert.Equal(apply ? 1 : 0, writes);
        Assert.Equal(mode is "apply" or "unverified" ? 2 : 1, reads);
    }

    [Theory]
    [InlineData("wrong-target")]
    [InlineData("wrong-point")]
    [InlineData("wrong-run")]
    [InlineData("preview")]
    [InlineData("duplicate-target")]
    [InlineData("unknown-source")]
    public async Task File_metadata_restore_refuses_unbound_or_invalid_completion_audits(string mismatch)
    {
        var (snapshot, audit) = MetadataRestoreJob();
        audit = mismatch switch
        {
            "wrong-target" => audit with { TargetContainer = "b!other" },
            "wrong-point" => audit with { Summary = audit.Summary with { Checkpoint = Format.NewId() } },
            "wrong-run" => audit with { Summary = audit.Summary with { RunId = Format.NewId() } },
            "preview" => audit with { Summary = audit.Summary with { Applied = false } },
            "duplicate-target" => audit with
            {
                Summary = audit.Summary with { FilesCreated = 2, FilesVerified = 2 },
                Verified = [..audit.Verified, new RestoredFile("excluded", "restored")]
            },
            "unknown-source" => audit with { Verified = [new RestoredFile("unknown", "restored")] },
            _ => throw new InvalidOperationException()
        };
        using var client = Client();
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            new FileMetadataRestore(Drive(client)).RunAsync(snapshot, new("b!source", [], []), audit, MetadataRunId, true, default));
        Assert.Contains("restore", error.Message);
    }

    [Theory]
    [InlineData(null, "ETag")]
    [InlineData("W/\"list-tag\"", "ETag")]
    [InlineData("\"list-tag\"", "no longer matches")]
    public async Task File_metadata_restore_never_writes_without_a_strong_condition_and_matching_content(string? etag, string reason)
    {
        const string schema = """[{"name":"Title","readOnly":false,"text":{"maxLength":32}}]""";
        var (snapshot, audit) = MetadataRestoreJob();
        using var client = Client(
            _ => Json($$"""{"value":{{schema}}}"""),
            _ => MetadataItem("""{"Title":"Target text"}""", etag),
            request =>
            {
                AssertGraph(request, $"{MetadataItemPath}/content");
                Assert.Equal(HttpMethod.Get, request.Method);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("edit") };
            });
        var report = new FileMetadataReport("b!source", MetadataColumns(schema), new() { ["original"] = SavedFields("""{"Title":"Archive text"}""") });
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            new FileMetadataRestore(Drive(client)).RunAsync(snapshot, report, audit, MetadataRunId, true, default));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void File_metadata_cli_requires_an_explicit_capture_flag_and_a_completed_restore_run()
    {
        string[] backup = ["backup", "--container", "b!source"];
        Assert.False(Command.Parse(backup).CaptureFileMetadata);
        Assert.True(Command.Parse([..backup, "--capture-file-metadata"]).CaptureFileMetadata);
        string[] command = ["restore-file-metadata", "--container", "b!source", "--target-container", "b!fixture"];
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--restore-run", MetadataRunId]));
        string[] point = [..command, "--checkpoint", "latest"];
        Assert.Throws<ToolException>(() => Command.Parse(point));
        Assert.Throws<ToolException>(() => Command.Parse([..point, "--restore-run", "invalid"]));
        string[] valid = [..point, "--restore-run", MetadataRunId];
        Assert.Equal(MetadataRunId, Command.Parse(valid).RestoreRunId);
        Assert.False(Command.Parse(valid).Apply);
        Assert.True(Command.Parse([..valid, "--apply"]).Apply);
    }

    [Fact]
    public void Container_access_inspection_requires_one_point_and_rejects_write_options()
    {
        string[] command = ["inspect-container-access", "--container", "b!source"];
        Assert.Throws<ToolException>(() => Command.Parse(command));
        string[] monthly = [..command, "--month", "2025-01"];
        Assert.Equal("2025-01", Command.Parse(monthly).Point.Month);
        Assert.Throws<ToolException>(() => Command.Parse([..monthly, "--checkpoint", "latest"]));
        Assert.Throws<ToolException>(() => Command.Parse([..monthly, "--apply"]));
        Assert.Throws<ToolException>(() => Command.Parse([..monthly, "--target-container", "b!target"]));
    }

    [Theory]
    [InlineData(null, Graph)]
    [InlineData("global", "https://graph.microsoft.com")]
    public async Task Container_access_comparison_only_reads_target_grants_and_reports_mapped_rows(string? setting, string graph)
    {
        var source = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        var target = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var point = Format.NewId();
        var access = ArchivedContainerAccess.FromAudit(point, Format.ScopeKey("b!source"),
            new AccessAudit(JsonSerializer.SerializeToElement(new { id = "b!source" }),
            [
                UserGrant(source[0], "reader"), UserGrant(source[1], "manager"), UserGrant(source[2], "writer"),
                UserGrant(source[3], "principalOwner"), UserGrant(source[4], "writer"),
                UserGrant(source[4], "reader"), UserGrant(source[6], "owner"),
                JsonSerializer.SerializeToElement(new { roles = new[] { "reader" }, grantedToV2 = new { group = new { id = Guid.NewGuid() } } })
            ]));
        var identityMap = new ContainerIdentityMap(point, "b!source", "b!fixture",
            target.Select((id, i) => new ContainerUserMap(source[i], id)).ToArray());
        using var client = Client(request =>
        {
            AssertGraph(request, "/v1.0/storage/fileStorage/containers/b%21fixture/permissions");
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("", request.RequestUri?.Query);
            return Json(JsonSerializer.Serialize(new { value = new[] { UserGrant(target[0], "reader"), UserGrant(target[1], "writer") } }));
        });

        var summary = await ContainerAccessComparison.CompareAsync(access,
            new GraphDrive(client, Cloud.ForSetting(setting), new FakeToken(graph), "b!fixture"), identityMap, default);
        Assert.Equal(point, summary.Checkpoint);
        Assert.Equal(8, summary.SourcePermissionRecords);
        Assert.Equal(2, summary.TargetPermissionRecords);
        Assert.Equal(2, summary.UnmappedSourceRecords);
        Assert.Equal(new[]
        {
            new ContainerAccessMatch(1, ContainerRole.Reader, ContainerRole.Reader, ContainerAccessMatchStatus.AlreadyMatches),
            new ContainerAccessMatch(2, ContainerRole.Manager, ContainerRole.Writer, ContainerAccessMatchStatus.TargetRoleConflict),
            new ContainerAccessMatch(3, ContainerRole.Writer, null, ContainerAccessMatchStatus.NotListedInTarget),
            new ContainerAccessMatch(4, ContainerRole.PrincipalOwner, null, ContainerAccessMatchStatus.UnsupportedSource),
            new ContainerAccessMatch(5, null, null, ContainerAccessMatchStatus.UnsupportedSource),
            new ContainerAccessMatch(6, null, null, ContainerAccessMatchStatus.SourceNotListed)
        }, summary.Users);
        var result = JsonSerializer.Serialize(summary, Format.Json);
        foreach (var id in source.Concat(target))
            Assert.DoesNotContain(id.ToString(), result);
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("duplicate-source")]
    [InlineData("duplicate-target")]
    public async Task Container_access_comparison_refuses_unbound_or_ambiguous_mappings_before_graph_reads(string mismatch)
    {
        var point = Format.NewId();
        var access = new ArchivedContainerAccess(point, "b!source", []);
        var pair = new ContainerUserMap(Guid.NewGuid(), Guid.NewGuid());
        var map = new ContainerIdentityMap(point, "b!source", "b!fixture", [pair]);
        map = mismatch switch
        {
            "checkpoint" => map with { Checkpoint = Format.NewId() },
            "source" => map with { SourceContainer = "b!other" },
            "target" => map with { TargetContainer = "b!other" },
            "duplicate-source" => map with { Users = [pair, pair with { TargetObjectId = Guid.NewGuid() }] },
            "duplicate-target" => map with { Users = [pair, pair with { SourceObjectId = Guid.NewGuid() }] },
            _ => throw new InvalidOperationException()
        };
        using var client = Client();
        var error = await Assert.ThrowsAsync<ToolException>(() => ContainerAccessComparison.CompareAsync(access, Drive(client), map, default));
        Assert.Contains(mismatch.StartsWith("duplicate", StringComparison.Ordinal) ? "unique" : "does not match", error.Message);
        Assert.DoesNotContain(pair.TargetObjectId.ToString(), error.Message);
    }

    [Fact]
    public void Container_access_comparison_requires_an_explicit_absolute_map_and_has_no_apply_mode()
    {
        string[] command = ["compare-container-access", "--container", "b!source", "--checkpoint", "latest",
            "--target-container", "b!fixture"];
        Assert.Throws<ToolException>(() => Command.Parse(command));
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--identity-map", "access.local.json"]));
        var path = Path.GetFullPath("access.local.json");
        string[] withMap = [..command, "--identity-map", path];
        var comparison = Command.Parse(withMap);
        Assert.Equal(path, comparison.IdentityMapPath);
        Assert.False(comparison.VerifyTargetIdentities);
        Assert.True(Command.Parse([..withMap, "--verify-target-identities"]).VerifyTargetIdentities);
        Assert.Throws<ToolException>(() => Command.Parse([..withMap, "--apply"]));
    }

    [Fact]
    public async Task Directory_verification_checks_only_missing_target_grants_and_reports_user_state_without_ids()
    {
        var source = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var target = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var point = Format.NewId();
        var access = new ArchivedContainerAccess(point, "b!source",
            source.Select(id => new ContainerPermission(ContainerRole.Reader, id, true)).ToArray());
        var map = new ContainerIdentityMap(point, "b!source", "b!fixture",
            target.Select((id, i) => new ContainerUserMap(source[i], id)).ToArray());
        using var targetHttp = Client(request =>
        {
            AssertGraph(request, "/v1.0/storage/fileStorage/containers/b%21fixture/permissions");
            return Json(JsonSerializer.Serialize(new { value = new[] { UserGrant(target[4], "reader") } }));
        });
        var checkedUsers = 0;
        using var directoryHttp = Client(
            request => UserState(request, target[0], true, "Member"),
            request => UserState(request, target[1], false, "Member"),
            request => UserState(request, target[2], true, "Guest"),
            request =>
            {
                AssertGraph(request, $"/v1.0/users/{target[3]:D}");
                checkedUsers++;
                return Json("{}", HttpStatusCode.NotFound);
            });
        var comparison = await ContainerAccessComparison.CompareAsync(access, Drive(targetHttp), map, default,
            new GraphDrive(directoryHttp, Cloud.China, new FakeToken(), container: null));

        Assert.Equal(4, checkedUsers);
        Assert.Equal(new TargetUserState?[]
        {
            TargetUserState.ActiveMember, TargetUserState.Disabled, TargetUserState.Guest, TargetUserState.NotFound, null
        }, comparison.Users.Select(user => user.TargetIdentity));
        Assert.All(comparison.Users[..4], row => Assert.Equal(ContainerAccessMatchStatus.NotListedInTarget, row.Status));
        Assert.Equal(ContainerAccessMatchStatus.AlreadyMatches, comparison.Users[4].Status);
        var json = JsonSerializer.Serialize(comparison, Format.Json);
        Assert.DoesNotContain("person@example.invalid", json);
        Assert.DoesNotContain(target[0].ToString(), json);

        HttpResponseMessage UserState(HttpRequestMessage request, Guid id, bool enabled, string kind)
        {
            AssertGraph(request, $"/v1.0/users/{id:D}");
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("?$select=id,accountEnabled,userType", request.RequestUri?.Query);
            checkedUsers++;
            return Json(JsonSerializer.Serialize(new { id, accountEnabled = enabled, userType = kind, userPrincipalName = "person@example.invalid" }));
        }
    }

    [Theory]
    [InlineData(true, "verifiable identity")]
    [InlineData(false, "HTTP 403")]
    public async Task Directory_verification_refuses_mismatched_results_and_does_not_hide_access_denial(bool mismatched, string reason)
    {
        var expected = Guid.NewGuid();
        using var client = Client(request =>
        {
            AssertGraph(request, $"/v1.0/users/{expected:D}");
            return mismatched ? Json(JsonSerializer.Serialize(new { id = Guid.NewGuid(), accountEnabled = true, userType = "Member" })) :
                Json("{}", HttpStatusCode.Forbidden);
        });
        var directory = new GraphDrive(client, Cloud.China, new FakeToken(), container: null);
        var error = await Assert.ThrowsAsync<ToolException>(() => directory.ReadTargetUserStateAsync(expected, default));
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain(expected.ToString(), error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Container_grant_restore_requires_the_reviewed_plan_and_only_adds_verified_missing_users(bool changedPrincipal)
    {
        const string container = "b!source";
        const string targetContainer = "b!fixture";
        const string targetPath = "/v1.0/storage/fileStorage/containers/b%21fixture";
        const string principal = "recovered@example.invalid";
        var type = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var source = Guid.NewGuid();
        var existingSource = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var existingTarget = Guid.NewGuid();
        var storage = new WorkflowTests.MemoryObjects();
        var archive = new Archive(storage, Format.ScopeKey(container));
        var report = new AccessAudit(JsonSerializer.SerializeToElement(new { id = container, containerTypeId = type }),
            [UserGrant(source, "writer"), UserGrant(existingSource, "reader")]);
        var point = await archive.CommitAsync(null, "root", "cursor", DateTimeOffset.UtcNow, true, 0, [], report, default);
        var access = await archive.ReadContainerAccessAsync(new Selection(point.Id, null, null), default);
        var approval = new ContainerIdentityMap(point.Id, container, targetContainer,
            [new(source, destination, ContainerRole.Writer), new(existingSource, existingTarget, ContainerRole.Reader)], tenant);

        var posts = 0;
        using var targetHttp = Client(ActiveTarget, CurrentGrants, ActiveTarget, CurrentGrants,
            request =>
            {
                AssertGraph(request, $"{targetPath}/permissions");
                Assert.Equal(HttpMethod.Post, request.Method);
                posts++;
                using var body = JsonDocument.Parse(Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsStream());
                Assert.Equal("writer", Assert.Single(body.RootElement.GetProperty("roles").EnumerateArray()).GetString());
                Assert.Equal("fail", body.RootElement.GetProperty("@microsoft.graph.conflictBehavior").GetString());
                Assert.Equal(principal, body.RootElement.GetProperty("grantedToV2").GetProperty("user").GetProperty("userPrincipalName").GetString());
                return Json(UserGrant(destination, "writer").GetRawText(), HttpStatusCode.Created);
            },
            request =>
            {
                AssertGraph(request, $"{targetPath}/permissions");
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json(JsonSerializer.Serialize(new { value = new[] { UserGrant(existingTarget, "reader"), UserGrant(destination, "writer") } }));
            });
        using var directoryHttp = Client(
            request => User(request, principal),
            request => User(request, changedPrincipal ? "different@example.invalid" : principal),
            request => User(request, principal));
        using var diagnostics = new StringWriter();
        var restore = new ContainerAccessRestore(archive, Drive(targetHttp),
            new GraphDrive(directoryHttp, Cloud.China, new FakeToken(), container: null), diagnostics);
        var preview = await restore.RunAsync(access, approval, tenant, false, null, default);
        Assert.False(preview.Applied);
        Assert.Equal(0, posts);
        Assert.Equal(new[] { new ContainerGrantPlanRow(1, ContainerRole.Writer, true), new ContainerGrantPlanRow(2, ContainerRole.Reader, false) }, preview.Users);
        Assert.Empty(storage.Keys(Area.State, "restore-audit/"));
        Assert.DoesNotContain(principal, JsonSerializer.Serialize(preview, Format.Json));
        Assert.DoesNotContain(destination.ToString(), JsonSerializer.Serialize(preview, Format.Json));
        if (changedPrincipal)
        {
            var stale = await Assert.ThrowsAsync<ToolException>(() =>
                restore.RunAsync(access, approval, tenant, true, preview.ApprovalDigest, default));
            Assert.Contains("plan changed", stale.Message);
            Assert.Equal(0, posts);
            Assert.Empty(storage.Keys(Area.State, "restore-audit/"));
        }
        else
        {
            var restored = await restore.RunAsync(access, approval, tenant, true, preview.ApprovalDigest, default);
            Assert.Equal(1, restored.Added);
            Assert.Equal(1, restored.AlreadyMatches);
            Assert.Equal(1, posts);
            var runId = Assert.IsType<string>(restored.RunId);
            Assert.Contains(runId, diagnostics.ToString());
            var audits = storage.Keys(Area.State, "restore-audit/").ToArray();
            Assert.Equal(2, audits.Length);
            Assert.Contains(audits, key => key.EndsWith($"access-{runId}-completed.json", StringComparison.Ordinal));
            foreach (var key in audits)
            {
                await using var saved = Assert.IsType<BlobRead>(await storage.OpenAsync(Area.State, key, default));
                using var reader = new StreamReader(saved.Content, leaveOpen: true);
                var json = await reader.ReadToEndAsync();
                Assert.DoesNotContain(principal, json);
                Assert.DoesNotContain(destination.ToString(), json);
            }
        }

        HttpResponseMessage ActiveTarget(HttpRequestMessage request)
        {
            AssertGraph(request, targetPath);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(JsonSerializer.Serialize(new { id = targetContainer, containerTypeId = type, status = "active" }));
        }

        HttpResponseMessage CurrentGrants(HttpRequestMessage request)
        {
            AssertGraph(request, $"{targetPath}/permissions");
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(JsonSerializer.Serialize(new { value = new[] { UserGrant(existingTarget, "reader") } }));
        }

        HttpResponseMessage User(HttpRequestMessage request, string upn)
        {
            AssertGraph(request, $"/v1.0/users/{destination:D}");
            Assert.Equal("?$select=id,accountEnabled,userType,userPrincipalName", request.RequestUri?.Query);
            return Json(JsonSerializer.Serialize(new { id = destination, accountEnabled = true, userType = "Member", userPrincipalName = upn }));
        }
    }

    [Theory]
    [InlineData("role", "does not match an unambiguous archived direct grant")]
    [InlineData("tenant", "requires the target tenant")]
    [InlineData("type", "active target of the backed-up container type")]
    public async Task Container_grant_restore_checks_scope_and_does_not_apply_unarchived_roles(string mismatch, string reason)
    {
        var source = Guid.NewGuid();
        var point = Format.NewId();
        var type = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var access = new ArchivedContainerAccess(point, "b!source", [new(ContainerRole.Reader, source, true)], type);
        var approval = new ContainerIdentityMap(point, "b!source", "b!fixture",
            [new(source, Guid.NewGuid(), mismatch == "role" ? ContainerRole.Writer : ContainerRole.Reader)],
            mismatch == "tenant" ? Guid.NewGuid() : tenant);
        using var target = mismatch == "tenant" ? Client() : Client(
            _ => Json(JsonSerializer.Serialize(new { id = "b!fixture", containerTypeId = mismatch == "type" ? Guid.NewGuid() : type, status = "active" })),
            _ => Json("""{"value":[]}"""));
        using var directory = Client();
        var storage = new WorkflowTests.MemoryObjects();
        var restore = new ContainerAccessRestore(new Archive(storage, Format.ScopeKey("b!source")), Drive(target),
            new GraphDrive(directory, Cloud.China, new FakeToken(), container: null), TextWriter.Null);
        var error = await Assert.ThrowsAsync<ToolException>(() => restore.RunAsync(access, approval, tenant, false, null, default));
        Assert.Contains(reason, error.Message);
        Assert.Empty(storage.Keys(Area.State, "restore-audit/"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "No existing role was replaced")]
    [InlineData(HttpStatusCode.Created, "did not confirm the expected user and role")]
    public async Task Add_container_grant_refuses_conflicts_and_unexpected_graph_recipients(HttpStatusCode status, string reason)
    {
        var id = Guid.NewGuid();
        using var client = Client(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            return Json(UserGrant(Guid.NewGuid(), "writer").GetRawText(), status);
        });
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            Drive(client).AddContainerGrantAsync(id, "recovered@example.invalid", ContainerRole.Writer, default));
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain(id.ToString(), error.Message);
    }

    [Fact]
    public void Container_grant_restore_requires_a_confirmation_digest_only_for_apply()
    {
        var path = Path.GetFullPath("access.local.json");
        string[] command = ["restore-container-access", "--container", "b!source", "--checkpoint", "latest",
            "--target-container", "b!fixture", "--identity-map", path];
        var digest = Format.ScopeKey("sample approval");
        Assert.False(Command.Parse(command).Apply);
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--apply"]));
        Assert.Throws<ToolException>(() => Command.Parse([..command, "--confirm-plan", digest]));
        var applied = Command.Parse([..command, "--apply", "--confirm-plan", digest]);
        Assert.True(applied.Apply);
        Assert.Equal(digest, applied.ConfirmPlan);
    }

    private static JsonElement UserGrant(Guid id, string role) =>
        JsonSerializer.SerializeToElement(new { roles = new[] { role }, grantedToV2 = new { user = new { id } } });

    [Theory]
    [InlineData(null, Graph)]
    [InlineData("global", "https://graph.microsoft.com")]
    public async Task File_versions_follow_global_or_china_pages_and_download_only_pinned_versions(string? setting, string graph)
    {
        var cloud = Cloud.ForSetting(setting);
        var next = $"{graph}{VersionsPath}?$skiptoken=next";
        var location = new Uri("https://synthetic-transfer" + cloud.TransferSuffixes[0] + "/old-version");
        using var client = Client(
            request =>
            {
                AssertGraph(request, VersionedItemPath);
                return VersionedItem();
            },
            request =>
            {
                AssertGraph(request, VersionsPath);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Json($$$"""
                    {
                      "value":[
                        {"id":"3.0","size":4},
                        {"id":"2.0","size":3,"lastModifiedDateTime":"2025-01-02T03:04:05Z",
                         "lastModifiedBy":{"user":{"displayName":"Synthetic editor"}},
                         "@microsoft.graph.downloadUrl":"https://download.example.invalid"}
                      ],
                      "@odata.nextLink":"{{{next}}}"
                    }
                    """);
            },
            request =>
            {
                Assert.Equal(next, request.RequestUri?.AbsoluteUri);
                AssertGraph(request, VersionsPath);
                return Json("""{"value":[{"id":"1.0","size":2}]}""");
            },
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/current");
                return Json("""{"id":"3.0","size":4}""");
            },
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/2.0/content");
                Assert.Equal(HttpMethod.Get, request.Method);
                return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = location } };
            },
            request =>
            {
                Assert.Equal(location, request.RequestUri);
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("old") };
            },
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/2.0");
                return Json("""{"id":"2.0","size":3,"lastModifiedDateTime":"2025-01-02T03:04:05Z"}""");
            },
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/current");
                return Json("""{"id":"3.0","size":4}""");
            },
            request =>
            {
                AssertGraph(request, VersionedItemPath);
                return VersionedItem();
            });
        var source = new GraphDrive(client, cloud, new FakeToken(graph), "b!fixture");
        var entry = new Entry("sourceFile", ItemKind.File, Size: 4, ETag: "\"drive-tag\"");
        var history = await source.ReadFileVersionsAsync(entry, default);
        Assert.Equal("3.0", history.CurrentVersionId);
        Assert.Equal(new[] { "2.0", "1.0" }, history.PreviousVersions.Select(version => version.Id));
        var version = history.PreviousVersions[0];
        Assert.Equal("Synthetic editor", version.ModifiedBy?.GetProperty("user").GetProperty("displayName").GetString());
        Assert.DoesNotContain("downloadUrl", JsonSerializer.Serialize(history, Format.Json));
        using var bytes = new MemoryStream();
        await source.CopyFileVersionAsync(entry.Id, version, bytes, default);
        Assert.Equal("old", Encoding.UTF8.GetString(bytes.ToArray()));
        await source.RecheckFileVersionsAsync(entry, history.CurrentVersionId, default);
    }

    [Theory]
    [InlineData("""[{"id":"2.0","size":4}]""")]
    [InlineData("""[{"id":"3.0","size":4},{"id":"3.0","size":4}]""")]
    public async Task File_versions_reject_an_ambiguous_current_or_repeated_history_entry(string versions)
    {
        using var client = Client(_ => VersionedItem(), _ => Json($$"""{"value":{{versions}}}"""),
            _ => Json("""{"id":"3.0","size":4}"""));
        var entry = new Entry("sourceFile", ItemKind.File, Size: 4, ETag: "\"drive-tag\"");
        var error = await Assert.ThrowsAsync<ToolException>(() => Drive(client).ReadFileVersionsAsync(entry, default));
        Assert.Contains("Could not align", error.Message);
    }

    [Fact]
    public async Task Historical_file_range_reads_are_unauthenticated_and_recheck_the_original_version()
    {
        using var client = Client(
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/2.0");
                return Json($$"""{"id":"2.0","size":4,"@microsoft.graph.downloadUrl":"{{Transfer}}"}""");
            },
            request =>
            {
                Assert.Equal(Transfer, request.RequestUri);
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(new RangeHeaderValue(1, 2), request.Headers.Range);
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("ld"u8.ToArray()) { Headers = { ContentRange = new ContentRangeHeaderValue(1, 2, 4) } }
                };
            },
            request =>
            {
                AssertGraph(request, $"{VersionsPath}/2.0");
                return Json("""{"id":"2.0","size":5}""");
            });
        var ranges = await Drive(client).OpenFileVersionRangesAsync("sourceFile", new FileVersion("2.0", 4, null, null), default);
        var bytes = new byte[2];
        await ranges.ReadAsync(1, bytes, default);
        Assert.Equal("ld", Encoding.UTF8.GetString(bytes));
        var check = Assert.IsType<Func<CancellationToken, Task>>(ranges.CheckVersionAsync);
        var changed = await Assert.ThrowsAsync<ToolException>(() => check(default));
        Assert.Contains("historical version changed", changed.Message);
    }

    [Fact]
    public void File_version_capture_requires_its_own_backup_flag()
    {
        string[] command = ["backup", "--container", "b!source"];
        Assert.False(Command.Parse(command).CaptureFileVersions);
        var captured = Command.Parse([..command, "--capture-file-versions"]);
        Assert.True(captured.CaptureFileVersions);
        Assert.False(captured.CaptureAccess);
        Assert.False(captured.CaptureFileMetadata);
    }

    [Fact]
    public void Historical_file_commands_require_an_exact_path_and_disallow_overwriting()
    {
        string[] list = ["list-file-versions", "--container", "b!source", "--month", "2025-01"];
        Assert.Throws<ToolException>(() => Command.Parse(list));
        var listing = Command.Parse([..list, "--path", "Docs/Note.txt"]);
        Assert.Equal("Docs/Note.txt", listing.Path);
        Assert.Throws<ToolException>(() => Command.Parse([..list, "--path", "Docs/Note.txt", "--apply"]));

        string[] restore = ["restore-file-version", "--container", "b!source", "--checkpoint", "latest",
            "--target-container", "b!target", "--path", "Docs/Note.txt"];
        Assert.Throws<ToolException>(() => Command.Parse([..restore, "--version-id", "2.0"]));
        Assert.Throws<ToolException>(() => Command.Parse([..restore, "--into", "Historical", "--version-id", "current"]));
        string[] valid = [..restore, "--into", "Historical", "--version-id", "2.0"];
        var preview = Command.Parse(valid);
        Assert.Equal("2.0", preview.VersionId);
        Assert.False(preview.Apply);
        Assert.Throws<ToolException>(() => Command.Parse([..valid, "--apply", "--conflict", "overwrite"]));
        var id = Format.NewId();
        Assert.Throws<ToolException>(() => Command.Parse([..valid, "--resume", id]));
        var applied = Command.Parse([..valid, "--apply", "--resume", id]);
        Assert.True(applied.Apply);
        Assert.Equal(id, applied.ResumeId);
    }

    private const string VersionedItemPath = "/v1.0/drives/b%21fixture/items/sourceFile";
    private const string VersionsPath = VersionedItemPath + "/versions";

    private static HttpResponseMessage VersionedItem() => Json("""{"id":"sourceFile","size":4,"eTag":"\"drive-tag\""}""");

    private const string MetadataColumnsPath = "/v1.0/storage/fileStorage/containers/b%21fixture/columns";
    private const string MetadataItemPath = "/v1.0/drives/b%21fixture/items/restored";
    private static readonly string MetadataRunId = Format.NewId();

    private static Dictionary<string, JsonElement> MetadataColumns(string columns)
    {
        using var document = JsonDocument.Parse(columns);
        return document.RootElement.EnumerateArray().ToDictionary(column => column.GetProperty("name").GetString()
            ?? throw new InvalidOperationException("The synthetic column needs a name."), column => column.Clone());
    }

    private static FileMetadata SavedFields(string fields) => new(null, null, null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(fields) ?? throw new InvalidOperationException(), []);

    private static (Snapshot Snapshot, RestoreCompletion Audit) MetadataRestoreJob()
    {
        var digest = Format.Hash(SHA256.HashData("test"u8));
        var point = new Checkpoint(Format.NewId(), DateTimeOffset.UtcNow, "root", true, 2, digest);
        var snapshot = new Snapshot(point, new()
        {
            ["original"] = new Entry("original", ItemKind.File, "root", "Note", 4, Sha256: digest),
            ["excluded"] = new Entry("excluded", ItemKind.File, "root", "Already there", 4, Sha256: digest)
        });
        var summary = new RestoreSummary(point.Id, true, MetadataRunId, 0, 0, 1, 0, 0, 1, 1);
        return (snapshot, new RestoreCompletion("b!fixture", summary, [new RestoredFile("original", "restored")]));
    }

    private static HttpResponseMessage MetadataItem(string fields, string? etag = "\"list-tag\"") => Json($$"""
        {
          "id":"restored","file":{},"size":4,"eTag":"\"drive-tag\"",
          "listItem":{
             "@odata.etag":{{JsonSerializer.Serialize(etag)}},
             "fields":{{fields}}
          }
        }
        """);

    private static HttpResponseMessage ContainerMetadata(
        Guid type, string name, bool ocr, string description = "Previous", string status = "active") =>
        Json(JsonSerializer.Serialize(new
        {
            id = "b!fixture", containerTypeId = type, displayName = name, status, description,
            settings = new { isOcrEnabled = ocr, isItemVersioningEnabled = true, itemMajorVersionLimit = 50 }
        }));

    private static GraphDrive Drive(HttpClient client) => new(client, Cloud.China, new FakeToken(), "b!fixture");
    private static HttpClient Client(params Func<HttpRequestMessage, HttpResponseMessage>[] calls) =>
        new(new Responses(calls.Select<Func<HttpRequestMessage, HttpResponseMessage>, Func<HttpRequestMessage, Task<HttpResponseMessage>>>(
            call => request => Task.FromResult(call(request)))));

    private static HttpClient AsyncClient(params Func<HttpRequestMessage, Task<HttpResponseMessage>>[] calls) => new(new Responses(calls));

    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Throttled(TimeSpan delay) =>
        new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(delay) },
            Content = new StringContent("private error details")
        };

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

    private sealed class Responses(IEnumerable<Func<HttpRequestMessage, Task<HttpResponseMessage>>> calls) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Func<HttpRequestMessage, Task<HttpResponseMessage>>> handlers = new(calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handlers.TryDequeue(out var handle) ? handle(request) : throw new InvalidOperationException("Unexpected synthetic HTTP request.");
    }

    private sealed class DelayedFirstToken : TokenCredential
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FakeToken credential = new();
        private int calls;

        public Task Entered => entered.Task;
        public void Release() => released.TrySetResult();

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            credential.GetToken(requestContext, cancellationToken);

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await released.Task.WaitAsync(cancellationToken);
            }
            return await credential.GetTokenAsync(requestContext, cancellationToken);
        }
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
