namespace Steamphone.Core;

/// <summary>
/// Android's HTTP handler reports connection failures as WebException or Java exceptions. This turns them into
/// HttpRequestException, as on other platforms, so every caller's offline handling works.
/// </summary>
public sealed class NetworkErrorHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        try { return await base.SendAsync(request, cancellation); }
        catch (Exception ex) when (ex is not (HttpRequestException or OperationCanceledException))
        {
            // Cancelling a request can also surface as a connection failure.
            cancellation.ThrowIfCancellationRequested();
            throw new HttpRequestException(HttpRequestError.ConnectionError, ex.Message, ex);
        }
    }
}
