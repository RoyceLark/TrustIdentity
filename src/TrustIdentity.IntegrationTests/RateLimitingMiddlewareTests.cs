using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TrustIdentity.AspNetCore.Middleware;
using Xunit;

namespace TrustIdentity.IntegrationTests;

public class RateLimitingMiddlewareTests
{
    private static TestServer CreateServer(RateLimitingOptions options, IDistributedCache? sharedCache = null)
    {
        var builder = new WebHostBuilder()
            .ConfigureServices(services =>
            {
                if (sharedCache != null)
                {
                    services.AddSingleton(sharedCache);
                }
            })
            .Configure(app =>
            {
                app.UseMiddleware<RateLimitingMiddleware>(options);
                app.Run(async context =>
                {
                    context.Response.StatusCode = 200;
                    await context.Response.WriteAsync("OK");
                });
            });

        return new TestServer(builder);
    }

    private static HttpRequestMessage Request(string path, string clientIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Forwarded-For", clientIp);
        return request;
    }

    [Fact]
    public async Task RequestsWithinLimit_AreNotBlocked_AndRemainingHeaderDecrements()
    {
        var options = new RateLimitingOptions { PermitLimit = 3, Window = TimeSpan.FromMinutes(1), EndpointLimits = new() };
        using var server = CreateServer(options);
        using var client = server.CreateClient();
        var clientIp = "198.51.100.1";

        var response1 = await client.SendAsync(Request("/connect/userinfo", clientIp));
        var response2 = await client.SendAsync(Request("/connect/userinfo", clientIp));

        Assert.Equal(HttpStatusCode.OK, response1.StatusCode);
        Assert.Equal("2", response1.Headers.GetValues("X-RateLimit-Remaining").First());
        Assert.Equal(HttpStatusCode.OK, response2.StatusCode);
        Assert.Equal("1", response2.Headers.GetValues("X-RateLimit-Remaining").First());
    }

    [Fact]
    public async Task ExceedingLimit_Returns429_WithRetryAfterAndJsonBody()
    {
        var options = new RateLimitingOptions { PermitLimit = 1, Window = TimeSpan.FromMinutes(1), EndpointLimits = new() };
        using var server = CreateServer(options);
        using var client = server.CreateClient();
        var clientIp = "198.51.100.2";

        var ok = await client.SendAsync(Request("/connect/userinfo", clientIp));
        var blocked = await client.SendAsync(Request("/connect/userinfo", clientIp));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal((HttpStatusCode)429, blocked.StatusCode);
        Assert.True(blocked.Headers.Contains("Retry-After"));
        var body = await blocked.Content.ReadAsStringAsync();
        Assert.Contains("rate_limit_exceeded", body);
    }

    [Fact]
    public async Task EndpointLimits_AreTrackedIndependently()
    {
        var options = new RateLimitingOptions
        {
            PermitLimit = 100,
            Window = TimeSpan.FromMinutes(1),
            EndpointLimits = new Dictionary<string, int>
            {
                ["/connect/token"] = 1
            }
        };
        using var server = CreateServer(options);
        using var client = server.CreateClient();
        var clientIp = "198.51.100.3";

        var tokenOk = await client.SendAsync(Request("/connect/token", clientIp));
        var tokenBlocked = await client.SendAsync(Request("/connect/token", clientIp));
        var otherOk = await client.SendAsync(Request("/connect/userinfo", clientIp));

        Assert.Equal(HttpStatusCode.OK, tokenOk.StatusCode);
        Assert.Equal((HttpStatusCode)429, tokenBlocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherOk.StatusCode);
    }

    [Fact]
    public async Task ClientLimits_OverrideEndpointLimit_PerClient()
    {
        var options = new RateLimitingOptions
        {
            PermitLimit = 100,
            Window = TimeSpan.FromMinutes(1),
            EndpointLimits = new(),
            ClientLimits = new Dictionary<string, int>
            {
                ["198.51.100.4"] = 1
            }
        };
        using var server = CreateServer(options);
        using var client = server.CreateClient();

        var limitedClientOk = await client.SendAsync(Request("/connect/userinfo", "198.51.100.4"));
        var limitedClientBlocked = await client.SendAsync(Request("/connect/userinfo", "198.51.100.4"));
        var otherClientOk = await client.SendAsync(Request("/connect/userinfo", "198.51.100.5"));

        Assert.Equal(HttpStatusCode.OK, limitedClientOk.StatusCode);
        Assert.Equal((HttpStatusCode)429, limitedClientBlocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherClientOk.StatusCode);
    }

    [Fact]
    public async Task DistributedCache_SharedAcrossTwoMiddlewareInstances_EnforcesCombinedLimit()
    {
        var sharedCache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var options = new RateLimitingOptions { PermitLimit = 2, Window = TimeSpan.FromMinutes(1), EndpointLimits = new() };
        var clientIp = "198.51.100.6";

        using var serverA = CreateServer(options, sharedCache);
        using var serverB = CreateServer(options, sharedCache);
        using var clientA = serverA.CreateClient();
        using var clientB = serverB.CreateClient();

        var r1 = await clientA.SendAsync(Request("/connect/userinfo", clientIp));
        var r2 = await clientB.SendAsync(Request("/connect/userinfo", clientIp));
        var r3 = await clientA.SendAsync(Request("/connect/userinfo", clientIp));

        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Equal((HttpStatusCode)429, r3.StatusCode);
    }

    [Fact]
    public async Task Metrics_RecordAllowedAndBlockedCounters()
    {
        long allowed = 0;
        long blocked = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == RateLimitingMiddleware.Meter)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            if (instrument.Name == "ratelimit.requests.allowed")
            {
                Interlocked.Add(ref allowed, measurement);
            }
            if (instrument.Name == "ratelimit.requests.blocked")
            {
                Interlocked.Add(ref blocked, measurement);
            }
        });
        listener.Start();

        var options = new RateLimitingOptions { PermitLimit = 1, Window = TimeSpan.FromMinutes(1), EndpointLimits = new() };
        using var server = CreateServer(options);
        using var client = server.CreateClient();
        var clientIp = "198.51.100.7";

        await client.SendAsync(Request("/connect/userinfo", clientIp));
        await client.SendAsync(Request("/connect/userinfo", clientIp));

        Assert.Equal(1, Interlocked.Read(ref allowed));
        Assert.Equal(1, Interlocked.Read(ref blocked));
    }
}
