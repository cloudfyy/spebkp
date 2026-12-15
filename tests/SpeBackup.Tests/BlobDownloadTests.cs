using System.Net;
using System.Net.Http.Headers;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Xunit;

namespace SpeBackup.Tests;

public sealed class BlobDownloadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Archive_range_is_pinned_to_the_discovered_blob_version(bool sameVersion)
    {
        using var handler = new Responses(sameVersion);
        using var http = new HttpClient(handler);
        var client = new BlobContainerClient(new Uri("https://storage.example.invalid/archive"),
            new BlobClientOptions { Transport = new HttpClientTransport(http) });
        var source = await new AzureObjects(client, client).OpenRangesAsync(Area.Archive, "sample", default);
        var bytes = new byte[3];

        if (sameVersion)
        {
            await source.ReadAsync(4, bytes, default);
            Assert.Equal("abc"u8.ToArray(), bytes);
        }
        else
        {
            await Assert.ThrowsAsync<ToolException>(() => source.ReadAsync(4, bytes, default));
        }
        Assert.Equal(2, handler.RequestCount);
    }

    private sealed class Responses(bool sameVersion) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal("/archive/sample", request.RequestUri?.AbsolutePath);
            if (request.Method == HttpMethod.Head)
            {
                var response = Create(HttpStatusCode.OK, new ByteArrayContent([]), "\"demo-version\"");
                response.Content.Headers.ContentLength = 12;
                return Task.FromResult(response);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("\"demo-version\"", Assert.Single(request.Headers.IfMatch).Tag);
            Assert.Equal("bytes=4-6", Assert.Single(request.Headers.GetValues("x-ms-range")));
            var partial = Create(HttpStatusCode.PartialContent, new ByteArrayContent("abc"u8.ToArray()),
                sameVersion ? "\"demo-version\"" : "\"different-version\"");
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, 6, 12);
            return Task.FromResult(partial);
        }

        private static HttpResponseMessage Create(HttpStatusCode code, HttpContent body, string etag)
        {
            body.Headers.LastModified = DateTimeOffset.UtcNow;
            var response = new HttpResponseMessage(code) { Content = body, Headers = { ETag = new EntityTagHeaderValue(etag) } };
            response.Headers.Add("x-ms-blob-type", "BlockBlob");
            return response;
        }
    }
}
