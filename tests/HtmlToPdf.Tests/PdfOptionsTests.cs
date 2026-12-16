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

    [Theory]
    [InlineData("20mm", 0.7875)] // Puppeteer uses 3.78 px/mm; kept identical so output does not change
    [InlineData("0.4in", 0.4)]
    [InlineData("1cm", 0.39375)]
    [InlineData("96px", 1.0)]
    [InlineData("48", 0.5)]
    [InlineData("", 0.0)]
    public void Css_lengths_convert_to_inches(string value, double expected) =>
        Assert.Equal(expected, (double)PdfRenderer.ToInches(value), 3);

    [Fact]
    public void Default_wait_is_load_when_javascript_is_off()
    {
        Assert.Equal(PuppeteerSharp.WaitUntilNavigation.Load, PdfRenderer.ParseWaitUntil(null, javaScriptDisabled: true));
        Assert.Equal(PuppeteerSharp.WaitUntilNavigation.Networkidle0, PdfRenderer.ParseWaitUntil(null, javaScriptDisabled: false));
        Assert.Equal(PuppeteerSharp.WaitUntilNavigation.Networkidle0, PdfRenderer.ParseWaitUntil("networkidle0", javaScriptDisabled: true));
    }
}
