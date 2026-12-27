using System.Net;

namespace ILD.Tests.Fakes;

/// <summary>Answers every request 404: as the WorkItem Server does, or as a proxy does while that server is down.</summary>
internal sealed class NotFoundHandler(bool ofTheServer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound);
        if (ofTheServer) response.Headers.Add("X-WorkItem-Server", "1");
        return Task.FromResult(response);
    }
}
