using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FiapGames.Contracts;
using FiapGames.Platform.Tests.Fixtures;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiapGames.Platform.Tests;

public class PlatformApiIntegrationTests : IDisposable
{
    private readonly PlatformApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Health_and_version_are_public_and_the_admin_surface_is_not()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/version")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/platform/admin/pods")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/platform/version")).StatusCode);
        Assert.False(anonymous.GetAsync("/health").Result.Headers.Contains("Server"));
    }

    [Fact]
    public async Task A_player_is_refused_every_admin_route()
    {
        var player = _factory.ClientFor("Player");

        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/platform/admin/pods")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/platform/version")).StatusCode);
        foreach (var action in new[] { "restart", "stop", "start" })
            Assert.Equal(HttpStatusCode.Forbidden, (await player.PostAsync($"/api/platform/admin/services/users-api/{action}", null)).StatusCode);
        Assert.Empty(_factory.Kubernetes.Requests);
    }

    [Fact]
    public async Task An_admin_lists_the_pods_read_from_the_kubernetes_api()
    {
        var response = await _factory.ClientFor("Admin").GetAsync("/api/platform/admin/pods");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var pods = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, pods.GetArrayLength());
        var users = pods[0];
        Assert.Equal("users-api-abc", users.GetProperty("name").GetString());
        Assert.Equal("users-api", users.GetProperty("application").GetString());
        Assert.Equal("Running", users.GetProperty("phase").GetString());
        Assert.Equal(2, users.GetProperty("restartCount").GetInt32());
        Assert.Equal(1, users.GetProperty("readyContainers").GetInt32());
        Assert.Equal("unknown", pods[1].GetProperty("application").GetString());
        Assert.Equal("Unknown", pods[1].GetProperty("phase").GetString());
        Assert.Contains(_factory.Kubernetes.Requests, r => r.Path == "/api/v1/namespaces/fiap-games/pods");
    }

    [Fact]
    public async Task Version_is_served_to_an_admin()
    {
        var response = await _factory.ClientFor("Admin").GetAsync("/api/platform/version");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.TryGetProperty("sha", out _));
    }

    [Fact]
    public async Task Restart_patches_the_deployment_template_annotation()
    {
        var response = await _factory.ClientFor("Admin").PostAsync("/api/platform/admin/services/orders-api/restart", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var patch = Assert.Single(_factory.Kubernetes.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal("/apis/apps/v1/namespaces/fiap-games/deployments/orders-api", patch.Path);
        Assert.Contains("kubectl.kubernetes.io/restartedAt", patch.Body);
    }

    [Fact]
    public async Task Stop_and_start_scale_the_deployment_to_zero_and_one()
    {
        var admin = _factory.ClientFor("Admin");

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/platform/admin/services/catalog-api/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/platform/admin/services/catalog-api/start", null)).StatusCode);

        var patches = _factory.Kubernetes.Requests.Where(r => r.Method == HttpMethod.Patch).Select(r => r.Body).ToList();
        Assert.Contains("\"replicas\":0", patches[0]);
        Assert.Contains("\"replicas\":1", patches[1]);
    }

    [Fact]
    public async Task Unknown_deployments_and_stopping_platform_api_itself_are_400_and_never_reach_kubernetes()
    {
        var admin = _factory.ClientFor("Admin");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/platform/admin/services/postgres/restart", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/platform/admin/services/platform-api/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/platform/admin/services/rabbitmq/start", null)).StatusCode);
        Assert.Empty(_factory.Kubernetes.Requests);
    }

    [Fact]
    public async Task A_kubernetes_failure_is_a_clean_error_not_a_stack_trace()
    {
        _factory.Kubernetes.PatchStatus = HttpStatusCode.Forbidden;

        var response = await _factory.ClientFor("Admin").PostAsync("/api/platform/admin/services/users-api/restart", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("   at ", body);
        Assert.Contains("\"status\":500", body);
    }

    [Fact]
    public async Task The_session_cookie_authenticates_reads_and_needs_the_csrf_header_for_writes()
    {
        var cookie = $"fiap_session={_factory.Token(Guid.NewGuid(), "Admin")}";

        HttpRequestMessage Request(HttpMethod method, string path, bool csrf)
        {
            var r = new HttpRequestMessage(method, path);
            r.Headers.Add("Cookie", cookie);
            if (csrf) r.Headers.Add("X-Requested-With", "fiap-web");
            return r;
        }

        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/api/platform/admin/pods", false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Request(HttpMethod.Post, "/api/platform/admin/services/users-api/restart", false))).StatusCode);
        Assert.DoesNotContain(_factory.Kubernetes.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Post, "/api/platform/admin/services/users-api/restart", true))).StatusCode);
    }

    [Fact]
    public async Task A_revoked_token_stops_working_after_the_revocation_event_is_consumed()
    {
        var token = _factory.Token(Guid.NewGuid(), "Admin");
        var jti = new JwtSecurityTokenHandler().ReadJwtToken(token).Id;
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/platform/admin/pods")).StatusCode);

        var harness = _factory.Services.GetRequiredService<ITestHarness>();
        await harness.Start();
        await harness.Bus.Publish(new TokenRevokedEvent(jti, DateTime.UtcNow.AddMinutes(10)));
        Assert.True(await harness.Consumed.Any<TokenRevokedEvent>());
        await Task.Delay(200);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/platform/admin/pods")).StatusCode);
    }
}
