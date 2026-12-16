using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HtmlToPdf.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IPdfRenderer"/> and its shared browser pool.</summary>
    public static IServiceCollection AddHtmlToPdf(this IServiceCollection services, Action<HtmlToPdfOptions>? configure = null)
    {
        var builder = services.AddOptions<HtmlToPdfOptions>();
        if (configure is not null) builder.Configure(configure);

        services.AddHttpClient(TemplateImageInliner.HttpClientName);
        services.AddSingleton<BrowserPool>();
        services.AddSingleton<PooledFetcher>();
        services.AddSingleton<TemplateImageInliner>();
        services.AddSingleton<IPdfRenderer, PdfRenderer>();
        services.AddHostedService<BrowserWarmUpService>();
        return services;
    }
}

/// <summary>Starts the browsers in the background at startup so the first request is fast.</summary>
internal sealed class BrowserWarmUpService(BrowserPool pool, IOptions<HtmlToPdfOptions> options, ILogger<BrowserWarmUpService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WarmUpOnStart) return;
        try
        {
            await pool.WarmUpAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Browser warm-up failed; browsers will be started on the first request");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await pool.DisposeAsync();
    }
}
