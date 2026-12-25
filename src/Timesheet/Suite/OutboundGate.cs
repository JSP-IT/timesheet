namespace Timesheet.Suite;

/// <summary>
/// The one gate of outbound connections. Program.cs puts it into every client of IHttpClientFactory, so that a client
/// added later cannot forget isolated mode. The only other outbound client, the sign-in handler's own, does not exist in
/// isolated mode, because single sign-on is then not registered.
/// </summary>
public sealed class OutboundGate(SuiteSettings suite) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        suite.Isolated
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Isolated mode: outbound connections are off."))
            : base.SendAsync(request, cancellationToken);
}
