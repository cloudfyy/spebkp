using System.Net;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Xunit;

namespace SpeBackup.Tests;

public sealed class OperationLogTests : IDisposable
{
    private readonly DirectoryInfo local = Directory.CreateTempSubdirectory("spe-run-log-test-");

    [Fact]
    public async Task Restore_preview_writes_one_create_only_record_without_request_details()
    {
        using var handler = new BlobUpload(HttpStatusCode.Created, body =>
            Assert.Equal(body, File.ReadAllText(Assert.Single(local.GetFiles("*.json")).FullName)));
        using var http = new HttpClient(handler);
        using var diagnostics = new StringWriter();
        var command = Command.Parse(["restore", "--container", "b!demo-source",
            "--target-container", "b!demo-target", "--checkpoint", "latest", "--path", "Demo/Private.txt"]);
        var started = new DateTimeOffset(2000, 1, 2, 1, 0, 0, TimeSpan.FromHours(8));

        await Log(http).WriteAsync(command, started, new RunOutcome(0), diagnostics);

        using var json = JsonDocument.Parse(handler.Body);
        Assert.Equal("Information", json.RootElement.GetProperty("Level").GetString());
        var entry = json.RootElement.GetProperty("Properties");
        var id = entry.GetProperty("RunId").GetString();
        Assert.True(Format.IsCheckpoint(id));
        Assert.Equal($"/spe-logs/runs/2000/01/01/{id}.json", handler.Path);
        Assert.Equal("restore", entry.GetProperty("Operation").GetString());
        Assert.Equal("preview", entry.GetProperty("Mode").GetString());
        Assert.Equal("succeeded", entry.GetProperty("Status").GetString());
        Assert.Equal(started.ToUniversalTime(), entry.GetProperty("StartedAt").GetDateTimeOffset());
        Assert.DoesNotContain("demo-source", handler.Body);
        Assert.DoesNotContain("demo-target", handler.Body);
        Assert.DoesNotContain("Private.txt", handler.Body);
        Assert.Empty(diagnostics.ToString());
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Failed_operation_is_logged_and_upload_failure_is_reported_without_raw_service_text(HttpStatusCode response)
    {
        using var handler = new BlobUpload(response);
        using var http = new HttpClient(handler);
        using var diagnostics = new StringWriter();
        var command = Command.Parse(["backup", "--container", "b!fixture", "--daily"]);
        await Log(http).WriteAsync(command, DateTimeOffset.UtcNow, new RunOutcome(1, FailureCategory.AzureData, 503), diagnostics);

        using var json = JsonDocument.Parse(handler.Body);
        Assert.Equal("Error", json.RootElement.GetProperty("Level").GetString());
        var entry = json.RootElement.GetProperty("Properties");
        Assert.Equal("failed", entry.GetProperty("Status").GetString());
        Assert.Equal("AzureData", entry.GetProperty("ErrorCategory").GetString());
        Assert.Equal(503, entry.GetProperty("AzureHttpStatus").GetInt32());
        if (response == HttpStatusCode.Forbidden)
        {
            var file = Assert.Single(local.GetFiles());
            Assert.Equal(handler.Body, await File.ReadAllTextAsync(file.FullName));
            Assert.Contains("HTTP 403", diagnostics.ToString());
            Assert.Contains("command result is unchanged", diagnostics.ToString());
            Assert.DoesNotContain(BlobUpload.SyntheticServiceText, diagnostics.ToString());
        }
        else
        {
            Assert.Empty(diagnostics.ToString());
        }
    }

    [Fact]
    public async Task Run_logs_locally_even_without_a_blob_client()
    {
        using var diagnostics = new StringWriter();
        var command = Command.Parse(["list", "--container", "b!fixture"]);
        await new OperationLog(local.FullName).WriteAsync(command, DateTimeOffset.UtcNow, new RunOutcome(1, FailureCategory.Operation), diagnostics);

        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(local.GetFiles("*.json")).FullName));
        Assert.Equal("Operation", record.RootElement.GetProperty("Properties").GetProperty("ErrorCategory").GetString());
        Assert.Empty(diagnostics.ToString());
    }

    [Fact]
    public async Task Missing_local_directory_is_reported_without_preventing_blob_upload()
    {
        using var handler = new BlobUpload(HttpStatusCode.Created);
        using var http = new HttpClient(handler);
        using var diagnostics = new StringWriter();
        var command = Command.Parse(["list", "--container", "b!fixture"]);
        await Log(http, Path.Combine(local.FullName, "missing")).WriteAsync(command, DateTimeOffset.UtcNow, new RunOutcome(0), diagnostics);

        Assert.Equal(1, handler.Requests);
        Assert.Contains("Local log", diagnostics.ToString());
        Assert.Empty(local.GetFileSystemInfos());
    }

    public void Dispose() => local.Delete(recursive: true);

    private OperationLog Log(HttpClient http, string? directory = null) => new(directory ?? local.FullName, new BlobContainerClient(
        new Uri("https://storage.example.invalid/spe-logs"), new BlobClientOptions { Transport = new HttpClientTransport(http) }));

    private sealed class BlobUpload(HttpStatusCode status, Action<string>? beforeResponse = null) : HttpMessageHandler
    {
        public const string SyntheticServiceText = "synthetic internal details";
        public string Body { get; private set; } = "";
        public string? Path { get; private set; }
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Assert.Equal("BlockBlob", Assert.Single(request.Headers.GetValues("x-ms-blob-type")));
            Path = request.RequestUri?.AbsolutePath;
            Body = await Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsStringAsync(cancellationToken);
            beforeResponse?.Invoke(Body);

            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.Forbidden)
            {
                response.Content = new StringContent($"<Error><Code>AuthorizationPermissionMismatch</Code><Message>{SyntheticServiceText}</Message></Error>");
            }
            return response;
        }
    }
}
