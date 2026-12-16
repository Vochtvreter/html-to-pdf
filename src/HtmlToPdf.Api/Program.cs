using HtmlToPdf.Core;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddHtmlToPdf();
builder.Services.Configure<HtmlToPdfOptions>(builder.Configuration.GetSection(HtmlToPdfOptions.SectionName));
builder.Services.AddProblemDetails();
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 20 * 1024 * 1024);

var app = builder.Build();

app.MapGet("/", () => Results.Text(
    "HtmlToPdf service. POST /pdf with JSON {\"url\": \"https://...\", \"headerHtml\": \"...\", \"footerHtml\": \"...\"} " +
    "or GET /pdf?url=https://... . See README for all options.\n"));

// JSON API: every PdfRequest option is available.
app.MapPost("/pdf", (PdfRequest request, [FromQuery] bool? download, IPdfRenderer renderer, HttpContext http) =>
    RenderAsync(request, download, renderer, http));

// Convenience for quick tests / links: /pdf?url=...&format=A4&landscape=true&headerHtml=...
app.MapGet("/pdf", ([AsParameters] PdfQuery query, IPdfRenderer renderer, HttpContext http) =>
    RenderAsync(query.ToRequest(), query.Download, renderer, http));

app.MapGet("/health", (BrowserPool pool) => Results.Ok(new { status = "ok", pool = pool.GetStats() }));
app.MapGet("/stats", (BrowserPool pool) => Results.Ok(pool.GetStats()));

app.Run();

static async Task<IResult> RenderAsync(PdfRequest request, bool? download, IPdfRenderer renderer, HttpContext http)
{
    try
    {
        var pdf = await renderer.RenderAsync(request, http.RequestAborted);
        var fileName = download == true ? FileNameFor(request) : null;
        return Results.File(pdf, "application/pdf", fileName);
    }
    catch (PdfRequestValidationException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid request");
    }
    catch (RendererBusyException ex)
    {
        http.Response.Headers.RetryAfter = "2";
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Busy");
    }
    catch (RenderTimeoutException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout, title: "Timeout");
    }
    catch (NavigationFailedException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "Page could not be loaded");
    }
    catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
    {
        return Results.Empty; // client went away
    }
}

static string FileNameFor(PdfRequest request)
{
    if (request.Url is not null && Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
    {
        var last = uri.Segments.LastOrDefault()?.Trim('/');
        if (!string.IsNullOrEmpty(last)) return Path.ChangeExtension(last, ".pdf");
        return uri.Host + ".pdf";
    }
    return "document.pdf";
}

internal sealed class PdfQuery
{
    public string? Url { get; set; }
    public string? HeaderHtml { get; set; }
    public string? FooterHtml { get; set; }
    public string? Format { get; set; }
    public bool? Landscape { get; set; }
    public bool? PrintBackground { get; set; }
    public decimal? Scale { get; set; }
    public string? MarginTop { get; set; }
    public string? MarginBottom { get; set; }
    public string? MarginLeft { get; set; }
    public string? MarginRight { get; set; }
    public string? WaitUntil { get; set; }
    public string? WaitForSelector { get; set; }
    public int? DelayMs { get; set; }
    public string? MediaType { get; set; }
    public int? TimeoutMs { get; set; }
    public bool? Download { get; set; }

    public PdfRequest ToRequest() => new()
    {
        Url = Url,
        HeaderHtml = HeaderHtml,
        FooterHtml = FooterHtml,
        Format = Format,
        Landscape = Landscape,
        PrintBackground = PrintBackground,
        Scale = Scale,
        MarginTop = MarginTop,
        MarginBottom = MarginBottom,
        MarginLeft = MarginLeft,
        MarginRight = MarginRight,
        WaitUntil = WaitUntil,
        WaitForSelector = WaitForSelector,
        DelayMs = DelayMs,
        MediaType = MediaType,
        TimeoutMs = TimeoutMs,
    };
}

public partial class Program;
