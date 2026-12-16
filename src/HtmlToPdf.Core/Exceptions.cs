namespace HtmlToPdf.Core;

/// <summary>Base class for errors that map to a client-visible problem.</summary>
public abstract class PdfRenderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The request is invalid (HTTP 400).</summary>
public sealed class PdfRequestValidationException(string message) : PdfRenderException(message);

/// <summary>Too many requests are already waiting (HTTP 429).</summary>
public sealed class RendererBusyException(string message) : PdfRenderException(message);

/// <summary>The render did not finish within its time budget (HTTP 504).</summary>
public sealed class RenderTimeoutException(string message, Exception? inner = null) : PdfRenderException(message, inner);

/// <summary>The target page could not be loaded (HTTP 502).</summary>
public sealed class NavigationFailedException(string message, Exception? inner = null) : PdfRenderException(message, inner);
