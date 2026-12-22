using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging.Abstractions;
using TrustIdentity.Core.Services;
using Xunit;

namespace TrustIdentity.Core.Tests.Services
{
    public class TokenRevocationServiceTests
    {
        [Fact]
        public async Task RevokeTokenAsync_ThenIsRevokedAsync_ReturnsTrue()
        {
            // Arrange: simulates a shared distributed cache, as would be visible to every app instance
            var cache = new FakeDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);
            var jti = Guid.NewGuid().ToString();

            // Act
            var revoked = await service.RevokeTokenAsync(jti, DateTime.UtcNow.AddHours(1));
            var isRevoked = await service.IsRevokedAsync(jti);

            // Assert
            Assert.True(revoked);
            Assert.True(isRevoked);
        }

        [Fact]
        public async Task IsRevokedAsync_ForTokenNeverRevoked_ReturnsFalse()
        {
            // Arrange
            var cache = new FakeDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);

            // Act
            var isRevoked = await service.IsRevokedAsync(Guid.NewGuid().ToString());

            // Assert
            Assert.False(isRevoked);
        }

        [Fact]
        public async Task IsRevokedAsync_AfterRevocationRecordExpires_ReturnsFalse()
        {
            // Arrange: expired revocation records must be cleaned up / stop being honored
            var cache = new FakeDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);
            var jti = Guid.NewGuid().ToString();
            await service.RevokeTokenAsync(jti, DateTime.UtcNow.AddMilliseconds(-1));

            // Act
            var isRevoked = await service.IsRevokedAsync(jti);

            // Assert
            Assert.False(isRevoked);
        }

        [Fact]
        public async Task IsRevokedAsync_WhenStoreFails_FailsSecureAndReturnsTrue()
        {
            // Arrange: storage failures must be handled safely - fail closed rather than
            // silently letting a possibly-revoked token through
            var cache = new ThrowingDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);

            // Act
            var isRevoked = await service.IsRevokedAsync(Guid.NewGuid().ToString());

            // Assert
            Assert.True(isRevoked);
        }

        [Fact]
        public async Task RevokeTokenAsync_WhenStoreFails_ReturnsFalseWithoutThrowing()
        {
            // Arrange
            var cache = new ThrowingDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);

            // Act
            var revoked = await service.RevokeTokenAsync(Guid.NewGuid().ToString(), DateTime.UtcNow.AddHours(1));

            // Assert
            Assert.False(revoked);
        }

        [Fact]
        public async Task RevokeUserTokensAsync_ShouldSucceed()
        {
            // Arrange
            var cache = new FakeDistributedCache();
            var service = new TokenRevocationService(cache, NullLogger<TokenRevocationService>.Instance);

            // Act
            var result = await service.RevokeUserTokensAsync("user1");

            // Assert
            Assert.Equal(1, result);
        }

        /// <summary>
        /// Minimal in-memory stand-in for a shared distributed cache (e.g. Redis), honoring
        /// absolute expiration so revocation records behave the same as in production.
        /// </summary>
        private class FakeDistributedCache : IDistributedCache
        {
            private readonly ConcurrentDictionary<string, (byte[] Value, DateTime? AbsoluteExpiration)> _store = new();

            public byte[]? Get(string key) => GetAsync(key).GetAwaiter().GetResult();

            public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
            {
                if (_store.TryGetValue(key, out var entry))
                {
                    if (entry.AbsoluteExpiration is null || entry.AbsoluteExpiration > DateTime.UtcNow)
                    {
                        return Task.FromResult<byte[]?>(entry.Value);
                    }

                    _store.TryRemove(key, out _);
                }

                return Task.FromResult<byte[]?>(null);
            }

            public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
                => SetAsync(key, value, options).GetAwaiter().GetResult();

            public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
            {
                DateTime? absoluteExpiration = options.AbsoluteExpiration?.UtcDateTime
                    ?? (options.AbsoluteExpirationRelativeToNow.HasValue
                        ? DateTime.UtcNow.Add(options.AbsoluteExpirationRelativeToNow.Value)
                        : null);

                _store[key] = (value, absoluteExpiration);
                return Task.CompletedTask;
            }

            public void Refresh(string key) { }
            public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

            public void Remove(string key) => _store.TryRemove(key, out _);
            public Task RemoveAsync(string key, CancellationToken token = default)
            {
                Remove(key);
                return Task.CompletedTask;
            }
        }

        /// <summary>Simulates a distributed cache backend that is unreachable.</summary>
        private class ThrowingDistributedCache : IDistributedCache
        {
            public byte[]? Get(string key) => throw new InvalidOperationException("Cache unavailable");
            public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
                => throw new InvalidOperationException("Cache unavailable");
            public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
                => throw new InvalidOperationException("Cache unavailable");
            public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
                => throw new InvalidOperationException("Cache unavailable");
            public void Refresh(string key) => throw new InvalidOperationException("Cache unavailable");
            public Task RefreshAsync(string key, CancellationToken token = default)
                => throw new InvalidOperationException("Cache unavailable");
            public void Remove(string key) => throw new InvalidOperationException("Cache unavailable");
            public Task RemoveAsync(string key, CancellationToken token = default)
                => throw new InvalidOperationException("Cache unavailable");
        }
    }
}
