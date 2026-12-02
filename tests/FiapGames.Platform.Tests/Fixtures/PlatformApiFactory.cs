using System.Net.Http.Headers;
using System.Security.Cryptography;
using FiapGames.Platform.Api.Consumers;
using FiapGames.Shared.Infrastructure.Auth;
using FiapGames.Shared.Infrastructure.Settings;
using k8s;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace FiapGames.Platform.Tests.Fixtures;

/// <summary>
/// The real platform-api (Program.cs, endpoints, authentication) in memory. RabbitMQ is replaced by MassTransit's in-memory
/// harness and the Kubernetes API by <see cref="FakeKubernetesApi"/> behind a real k8s client.
/// </summary>
public sealed class PlatformApiFactory : WebApplicationFactory<Program>
{
    private readonly string _privatePem;
    private readonly string _publicPem;

    public FakeKubernetesApi Kubernetes { get; } = new();

    public PlatformApiFactory()
    {
        using var rsa = RSA.Create(2048);
        _privatePem = rsa.ExportPkcs8PrivateKeyPem();
        _publicPem = rsa.ExportSubjectPublicKeyInfoPem();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Jwt:PublicKeyPem", _publicPem);
        builder.UseSetting("Jwt:PrivateKeyPem", _privatePem);
        builder.UseSetting("Jwt:Issuer", "FiapGames");
        builder.UseSetting("Jwt:Audience", "FiapGames.Client");
        builder.UseSetting("Swagger:Enabled", "true");

        builder.ConfigureTestServices(services =>
        {
            var mt = services.Where(d =>
                (d.ServiceType.Assembly.GetName().Name?.StartsWith("MassTransit", StringComparison.Ordinal) ?? false)
                || (d.ImplementationType?.Assembly.GetName().Name?.StartsWith("MassTransit", StringComparison.Ordinal) ?? false)).ToList();
            foreach (var descriptor in mt)
                services.Remove(descriptor);
            services.AddMassTransitTestHarness(x => x.AddConsumer<TokenRevokedConsumer>());

            services.RemoveAll<IKubernetes>();
            services.AddSingleton(_ => Kubernetes.Client());
        });
    }

    public string Token(Guid userId, string role = "Player", string? jtiOut = null)
    {
        var settings = Options.Create(new JwtSettings
        {
            PrivateKeyPem = _privatePem, PublicKeyPem = _publicPem, Issuer = "FiapGames", Audience = "FiapGames.Client", ExpiryMinutes = 30
        });
        return new JwtTokenService(settings).GenerateToken(userId, $"{userId:N}@test.local", role);
    }

    public HttpClient ClientFor(string role)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(Guid.NewGuid(), role));
        return client;
    }
}
