using HtmlToPdf.Core;
using PuppeteerSharp.Media;

namespace HtmlToPdf.Tests;

public class PdfOptionsTests
{
    [Fact]
    public void Defaults_to_A4_with_backgrounds_and_no_header_footer()
    {
        var pdf = PdfRenderer.BuildPdfOptions(new PdfRequest { Url = "https://example.com" }, null, null, 10_000);

        Assert.Equal(PaperFormat.A4, pdf.Format);
        Assert.True(pdf.PrintBackground);
        Assert.False(pdf.DisplayHeaderFooter);
        Assert.Equal("10mm", pdf.MarginOptions.Top);
    }

    [Fact]
    public void Footer_only_blanks_the_header_and_reserves_bottom_margin()
    {
        var pdf = PdfRenderer.BuildPdfOptions(new PdfRequest { Url = "https://example.com" }, null, "<span class=\"pageNumber\"></span>", 10_000);

        Assert.True(pdf.DisplayHeaderFooter);
        Assert.Equal("<span></span>", pdf.HeaderTemplate);
        Assert.Contains("pageNumber", pdf.FooterTemplate);
        Assert.Equal("18mm", pdf.MarginOptions.Bottom);
        Assert.Equal("10mm", pdf.MarginOptions.Top);
    }

    [Fact]
    public void Explicit_margins_and_size_win()
    {
        var request = new PdfRequest
        {
            Url = "https://example.com",
            MarginTop = "30mm",
            Width = "100mm",
            Height = "50mm",
            Landscape = true,
        };
        var pdf = PdfRenderer.BuildPdfOptions(request, "<div>h</div>", null, 10_000);

        Assert.Equal("30mm", pdf.MarginOptions.Top);
        Assert.Equal("100mm", pdf.Width);
        Assert.Null(pdf.Format);
        Assert.True(pdf.Landscape);
    }

    [Theory]
    [InlineData("reports.example.com", "*.example.com", true)]
    [InlineData("example.com", "*.example.com", true)]
    [InlineData("evil-example.com", "*.example.com", false)]
    [InlineData("Example.com", "example.com", true)]
    [InlineData("other.com", "example.com", false)]
    public void Host_allow_list(string host, string pattern, bool expected) =>
        Assert.Equal(expected, PdfRenderer.HostMatches(host, pattern));
}
