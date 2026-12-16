using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using UglyToad.PdfPig;

namespace HtmlToPdf.Tests;

/// <summary>
/// End-to-end tests through the HTTP API. They need a Chrome binary: set PUPPETEER_EXECUTABLE_PATH
/// (e.g. to a chrome-headless-shell) or they are skipped (they pass without doing anything).
/// </summary>
public class ApiTests : IClassFixture<ApiTests.Factory>
{
    private static readonly string? Chrome = Environment.GetEnvironmentVariable("PUPPETEER_EXECUTABLE_PATH");
    private readonly Factory _factory;

    public ApiTests(Factory factory) => _factory = factory;

    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("HtmlToPdf:WarmUpOnStart", "false");
            builder.UseSetting("HtmlToPdf:MaxConcurrentRenders", "4");
        }
    }

    [Fact]
    public async Task Rejects_requests_without_url_or_html()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/pdf", new { format = "A4" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rejects_non_http_urls()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/pdf", new { url = "file:///etc/passwd" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Renders_html_with_header_and_footer_on_every_page()
    {
        if (string.IsNullOrEmpty(Chrome)) return;
        var client = _factory.CreateClient();

        var body = string.Concat(Enumerable.Range(1, 3).Select(i => $"<h1 style='break-before:page'>Section {i}</h1>"));
        var response = await client.PostAsJsonAsync("/pdf", new
        {
            html = $"<html><body>{body}</body></html>",
            headerHtml = "<div style='font-size:10px;width:100%;text-align:center'>MY HEADER</div>",
            footerHtml = "<div style='font-size:10px;width:100%;text-align:right'>Page <span class='pageNumber'></span>/<span class='totalPages'></span></div>",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        using var pdf = PdfDocument.Open(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(3, pdf.NumberOfPages);
        foreach (var page in pdf.GetPages())
        {
            var text = string.Concat(page.Text.Where(c => !char.IsWhiteSpace(c)));
            Assert.Contains("MYHEADER", text);
            Assert.Contains($"Page{page.Number}/3", text);
        }
    }

    [Fact]
    public async Task Handles_many_parallel_requests()
    {
        if (string.IsNullOrEmpty(Chrome)) return;
        var client = _factory.CreateClient();

        var tasks = Enumerable.Range(0, 24).Select(i =>
            client.PostAsJsonAsync("/pdf", new { html = $"<h1>Document {i}</h1>", waitUntil = "load" }));
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }
}
