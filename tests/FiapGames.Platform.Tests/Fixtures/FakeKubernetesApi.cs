using System.Net;
using System.Text;
using k8s;

namespace FiapGames.Platform.Tests.Fixtures;

/// <summary>
/// A stand-in for the Kubernetes API server: an HttpMessageHandler under a real k8s client, so KubernetesPodReader and
/// KubernetesDeploymentRestarter run their real request/response code. It records every request it receives.
/// </summary>
public sealed class FakeKubernetesApi : DelegatingHandler
{
    public const string PodListJson = """
        {"apiVersion":"v1","kind":"PodList","items":[
          {"metadata":{"name":"users-api-abc","namespace":"fiap-games","labels":{"app":"users-api"}},
           "spec":{"nodeName":"node-1"},
           "status":{"phase":"Running","startTime":"2026-12-02T10:00:00Z",
             "containerStatuses":[{"name":"users-api","ready":true,"restartCount":2,"image":"x","imageID":"y"}]}},
          {"metadata":{"name":"mystery-1","namespace":"fiap-games"}}
        ]}
        """;

    public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

    public HttpStatusCode PatchStatus { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));

        if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/pods"))
            return Json(request, HttpStatusCode.OK, PodListJson);

        if (request.Method == HttpMethod.Patch)
            return Json(request, PatchStatus, """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"x"}}""");

        return Json(request, HttpStatusCode.NotFound, """{"kind":"Status","status":"Failure","code":404}""");
    }

    private static HttpResponseMessage Json(HttpRequestMessage request, HttpStatusCode code, string json) =>
        new(code) { RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public IKubernetes Client() =>
        new Kubernetes(new KubernetesClientConfiguration { Host = "http://kubernetes.test" }, this);
}
