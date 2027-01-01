using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using TrustIdentity.Abstractions.Models;
using TrustIdentity.AspNetCore.Extensions;
using Xunit;

namespace TrustIdentity.IntegrationTests
{
    public class JwksEndpointTests : IDisposable
    {
        private readonly TestServer _server;
        private readonly HttpClient _client;

        public JwksEndpointTests()
        {
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddTrustIdentity(options =>
                    {
                        options.IssuerUri = "https://localhost";
                        options.KeyManagement.Enabled = true;
                        options.KeyManagement.RotationIntervalDays = 90;
                        options.KeyManagement.RolloverPeriodDays = 180;
                    })
                    .AddInMemoryClients(new System.Collections.Generic.List<Client>())
                    .AddInMemoryApiResources(new System.Collections.Generic.List<ApiResource>())
                    .AddInMemoryApiScopes(new System.Collections.Generic.List<ApiScope>())
                    .AddInMemoryIdentityResources(new System.Collections.Generic.List<IdentityResource>());

                    services.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        TrustIdentity.AspNetCore.Endpoints.TrustIdentityEndpoints.MapEndpoints(endpoints);
                    });
                });

            _server = new TestServer(builder);
            _client = _server.CreateClient();
        }

        [Fact]
        public async Task GetJwks_WhenKeyManagementEnabled_ReturnsManagedSigningKey()
        {
            var keyManagementService = _server.Services.GetRequiredService<TrustIdentity.Abstractions.Services.IKeyManagementService>();
            var activeKey = await keyManagementService.GetCurrentSigningKeyAsync();

            var response = await _client.GetAsync("/.well-known/jwks");
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            Assert.Contains(activeKey.KeyId, json);
            Assert.Contains("\"kty\":\"RSA\"", json);
        }

        [Fact]
        public async Task GetJwks_WhenKeyManagementEnabled_EncodesModulusAndExponentAsBase64Url()
        {
            var keyManagementService = _server.Services.GetRequiredService<TrustIdentity.Abstractions.Services.IKeyManagementService>();
            var activeKey = await keyManagementService.GetCurrentSigningKeyAsync();
            var parameters = activeKey.RsaKey!.ExportParameters(false);

            var response = await _client.GetAsync("/.well-known/jwks");
            response.EnsureSuccessStatusCode();

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var managedKey = document.RootElement.GetProperty("keys").EnumerateArray()
                .First(k => k.GetProperty("kid").GetString() == activeKey.KeyId);

            var decodedModulus = Base64UrlEncoder.DecodeBytes(managedKey.GetProperty("n").GetString());
            var decodedExponent = Base64UrlEncoder.DecodeBytes(managedKey.GetProperty("e").GetString());

            Assert.Equal(parameters.Modulus, decodedModulus);
            Assert.Equal(parameters.Exponent, decodedExponent);
        }

        public void Dispose()
        {
            _server.Dispose();
            _client.Dispose();
        }
    }

    public class JwksEndpointKeyManagementDisabledTests : IDisposable
    {
        private readonly TestServer _server;

        public JwksEndpointKeyManagementDisabledTests()
        {
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddTrustIdentity(options =>
                    {
                        options.IssuerUri = "https://localhost";
                        // KeyManagement left at its default (disabled)
                    })
                    .AddInMemoryClients(new System.Collections.Generic.List<Client>())
                    .AddInMemoryApiResources(new System.Collections.Generic.List<ApiResource>())
                    .AddInMemoryApiScopes(new System.Collections.Generic.List<ApiScope>())
                    .AddInMemoryIdentityResources(new System.Collections.Generic.List<IdentityResource>());

                    services.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        TrustIdentity.AspNetCore.Endpoints.TrustIdentityEndpoints.MapEndpoints(endpoints);
                    });
                });

            _server = new TestServer(builder);
        }

        [Fact]
        public void KeyManagementDisabled_DoesNotRegisterKeyManagementService()
        {
            var keyManagementService = _server.Services.GetService<TrustIdentity.Abstractions.Services.IKeyManagementService>();

            Assert.Null(keyManagementService);
        }

        public void Dispose()
        {
            _server.Dispose();
        }
    }
}
