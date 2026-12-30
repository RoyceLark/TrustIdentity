using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Abstractions.Services;
using TrustIdentity.Core.Services;
using Xunit;

namespace TrustIdentity.Core.Tests.Services
{
    public class KeyManagementServiceTests
    {
        private static TrustIdentityOptions CreateOptions(int rotationDays = 90, int rolloverDays = 7)
        {
            return new TrustIdentityOptions
            {
                KeyManagement = new KeyManagementOptions
                {
                    Enabled = true,
                    KeyRotationIntervalDays = rotationDays,
                    KeyRolloverPeriodDays = rolloverDays
                }
            };
        }

        [Fact]
        public async System.Threading.Tasks.Task GetCurrentSigningKeyAsync_OnInitialization_ReturnsAnActiveKey()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time);

            var key = await service.GetCurrentSigningKeyAsync();

            Assert.True(key.IsActive);
            Assert.NotNull(key.RsaKey);
            Assert.NotEmpty(key.KeyId);
        }

        [Fact]
        public async System.Threading.Tasks.Task RotateKeyAsync_ActivatesNewKey_AndDeactivatesPrevious()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time);
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();
            var newKey = await service.GetCurrentSigningKeyAsync();

            Assert.NotEqual(originalKey.KeyId, newKey.KeyId);
            Assert.True(newKey.IsActive);

            var validKeys = (await service.GetAllValidKeysAsync()).ToList();
            Assert.Contains(validKeys, k => k.KeyId == originalKey.KeyId && !k.IsActive);
            Assert.Contains(validKeys, k => k.KeyId == newKey.KeyId && k.IsActive);
        }

        [Fact]
        public async System.Threading.Tasks.Task RotateKeyAsync_PreviousKeyRemainsValid_WithinRolloverPeriod_ThenExpires()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rolloverDays: 7), time);
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();

            // Still inside the rollover window
            time.Advance(TimeSpan.FromDays(6));
            var keysWithinRollover = (await service.GetAllValidKeysAsync()).ToList();
            Assert.Contains(keysWithinRollover, k => k.KeyId == originalKey.KeyId);

            // Past the rollover window
            time.Advance(TimeSpan.FromDays(2));
            var keysAfterRollover = (await service.GetAllValidKeysAsync()).ToList();
            Assert.DoesNotContain(keysAfterRollover, k => k.KeyId == originalKey.KeyId);
        }

        [Fact]
        public async System.Threading.Tasks.Task GetCurrentSigningKeyAsync_AutomaticallyRotates_WhenRotationIntervalElapses()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rotationDays: 1), time);
            var firstKey = await service.GetCurrentSigningKeyAsync();

            // No manual RotateKeyAsync call: elapsing past the configured interval should trigger rotation automatically.
            time.Advance(TimeSpan.FromDays(2));
            var secondKey = await service.GetCurrentSigningKeyAsync();

            Assert.NotEqual(firstKey.KeyId, secondKey.KeyId);
            Assert.True(secondKey.IsActive);
        }

        [Fact]
        public async System.Threading.Tasks.Task GetJwksAsync_ExcludesExpiredKeys()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rolloverDays: 1), time);
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();
            time.Advance(TimeSpan.FromDays(2));

            var jwks = await service.GetJwksAsync();

            Assert.DoesNotContain(originalKey.KeyId, jwks);
        }

        [Fact]
        public async System.Threading.Tasks.Task RotateKeyAsync_LogsKeyLifecycleAuditEvents()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var logger = new TestLogger<KeyManagementService>();
            var service = new KeyManagementService(logger, CreateOptions(), time);

            await service.RotateKeyAsync();

            Assert.Contains(logger.Messages, m => m.Contains("KeyLifecycleEvent") && m.Contains("Deactivated"));
            Assert.Contains(logger.Messages, m => m.Contains("KeyLifecycleEvent") && m.Contains("Activated"));
        }

        [Fact]
        public async System.Threading.Tasks.Task TwoInstancesSharingDistributedCache_SeeTheSameActiveKey_AndSeeRotationFromOtherInstance()
        {
            // Simulates two horizontally-scaled server instances backed by the same distributed cache.
            var sharedCache = new FakeDistributedCache();
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var instanceA = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time, sharedCache);
            var instanceB = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time, sharedCache);

            var keyFromA = await instanceA.GetCurrentSigningKeyAsync();
            var keyFromB = await instanceB.GetCurrentSigningKeyAsync();
            Assert.Equal(keyFromA.KeyId, keyFromB.KeyId);

            // Rotation on instance A must be visible to instance B without a restart.
            await instanceA.RotateKeyAsync();

            var keyFromBAfterRotation = await instanceB.GetCurrentSigningKeyAsync();
            Assert.NotEqual(keyFromA.KeyId, keyFromBAfterRotation.KeyId);

            var validOnB = (await instanceB.GetAllValidKeysAsync()).ToList();
            Assert.Contains(validOnB, k => k.KeyId == keyFromA.KeyId);
        }

        [Fact]
        public async System.Threading.Tasks.Task ConcurrentRotations_AcrossInstances_DoNotLoseKeys()
        {
            // Two instances rotate against the same shared cache at the same time (real thread-pool
            // concurrency, not sequential awaits), proving the optimistic-concurrency retry in
            // MutateAsync/TrySaveKeysAsync never lets one instance's committed key silently vanish
            // because another instance's write raced past it.
            var sharedCache = new FakeDistributedCache();
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var instanceA = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time, sharedCache);
            var instanceB = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time, sharedCache);

            var initialKey = await instanceA.GetCurrentSigningKeyAsync();

            const int rotationsPerInstance = 8;
            var tasks = new List<System.Threading.Tasks.Task>();
            for (var i = 0; i < rotationsPerInstance; i++)
            {
                tasks.Add(System.Threading.Tasks.Task.Run(() => instanceA.RotateKeyAsync()));
                tasks.Add(System.Threading.Tasks.Task.Run(() => instanceB.RotateKeyAsync()));
            }
            await System.Threading.Tasks.Task.WhenAll(tasks);

            var validKeys = (await instanceA.GetAllValidKeysAsync()).ToList();

            // Every rotation must be durably recorded: one new key per RotateKeyAsync call, plus
            // the original key, all still within their rollover window (no time has elapsed) and
            // none overwritten/dropped by a racing concurrent writer.
            Assert.Equal(1 + (rotationsPerInstance * 2), validKeys.Count);
            Assert.Single(validKeys, k => k.IsActive);
            Assert.Contains(validKeys, k => k.KeyId == initialKey.KeyId);
        }

        [Fact]
        public async System.Threading.Tasks.Task RotateKeyAsync_RaisesEventsThroughIEventService_WhenScopeFactoryProvided()
        {
            var recorder = new RecordingEventService();
            var scopeFactory = new FakeServiceScopeFactory(recorder);
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(), time, cache: null, eventScopeFactory: scopeFactory);

            await service.RotateKeyAsync();

            Assert.Contains(recorder.RaisedEvents, e => e.Name == "KeyDeactivated" && e.Category == EventCategory.Token);
            Assert.Contains(recorder.RaisedEvents, e => e.Name == "KeyActivated" && e.Category == EventCategory.Token);
        }

        [Fact]
        public async System.Threading.Tasks.Task GetAllValidKeysAsync_TriggersAutomaticRotation_WithoutCallingGetCurrentSigningKeyAsync()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rotationDays: 1), time);
            var firstKey = await service.GetCurrentSigningKeyAsync();

            // Only validation/discovery-style calls happen after the rotation interval elapses.
            time.Advance(TimeSpan.FromDays(2));
            var validKeys = (await service.GetAllValidKeysAsync()).ToList();

            Assert.Contains(validKeys, k => k.IsActive && k.KeyId != firstKey.KeyId);
        }

        [Fact]
        public async System.Threading.Tasks.Task GetJwksAsync_TriggersAutomaticRotation_WithoutCallingGetCurrentSigningKeyAsync()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rotationDays: 1, rolloverDays: 1), time);
            var firstKey = await service.GetCurrentSigningKeyAsync();

            // Only a JWKS request happens after the rotation interval elapses: rotation must still trigger,
            // and the old key must still be published while within its rollover window.
            time.Advance(TimeSpan.FromDays(2));
            var jwksAfterRotation = await service.GetJwksAsync();
            Assert.Contains(firstKey.KeyId, jwksAfterRotation);

            // Once the rollover window has also elapsed, a further JWKS request must drop the old key.
            time.Advance(TimeSpan.FromDays(2));
            var jwksAfterRollover = await service.GetJwksAsync();
            Assert.DoesNotContain(firstKey.KeyId, jwksAfterRollover);
        }

        [Fact]
        public async System.Threading.Tasks.Task CleanupExpiredKeys_DoesNotDisposeRsaKey_SoAnInFlightValidationHoldingItStillWorks()
        {
            var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
            var service = new KeyManagementService(new TestLogger<KeyManagementService>(), CreateOptions(rolloverDays: 1), time);
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();
            time.Advance(TimeSpan.FromDays(2));
            await service.GetAllValidKeysAsync(); // triggers cleanup, removing the expired key from the store

            // A reference obtained earlier (e.g. by in-flight token validation) must remain usable
            // even though the key has since been removed from the store.
            var signature = originalKey.RsaKey!.SignData(new byte[] { 1, 2, 3 }, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Assert.NotEmpty(signature);
        }

        private sealed class FakeDistributedCache : IDistributedCache
        {
            private readonly ConcurrentDictionary<string, byte[]> _store = new();

            public byte[]? Get(string key) => _store.TryGetValue(key, out var value) ? value : null;

            public System.Threading.Tasks.Task<byte[]?> GetAsync(string key, CancellationToken token = default)
                => System.Threading.Tasks.Task.FromResult(Get(key));

            public void Refresh(string key) { }

            public System.Threading.Tasks.Task RefreshAsync(string key, CancellationToken token = default)
                => System.Threading.Tasks.Task.CompletedTask;

            public void Remove(string key) => _store.TryRemove(key, out _);

            public System.Threading.Tasks.Task RemoveAsync(string key, CancellationToken token = default)
            {
                Remove(key);
                return System.Threading.Tasks.Task.CompletedTask;
            }

            public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _store[key] = value;

            public System.Threading.Tasks.Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
            {
                Set(key, value, options);
                return System.Threading.Tasks.Task.CompletedTask;
            }
        }

        private sealed class RecordingEventService : IEventService
        {
            public List<Event> RaisedEvents { get; } = new();

            public System.Threading.Tasks.Task RaiseAsync(Event evt)
            {
                RaisedEvents.Add(evt);
                return System.Threading.Tasks.Task.CompletedTask;
            }
        }

        private sealed class FakeServiceProvider : IServiceProvider
        {
            private readonly IEventService _eventService;

            public FakeServiceProvider(IEventService eventService) => _eventService = eventService;

            public object? GetService(Type serviceType) => serviceType == typeof(IEventService) ? _eventService : null;
        }

        private sealed class FakeServiceScope : IServiceScope
        {
            public FakeServiceScope(IServiceProvider provider) => ServiceProvider = provider;

            public IServiceProvider ServiceProvider { get; }

            public void Dispose() { }
        }

        private sealed class FakeServiceScopeFactory : IServiceScopeFactory
        {
            private readonly IEventService _eventService;

            public FakeServiceScopeFactory(IEventService eventService) => _eventService = eventService;

            public IServiceScope CreateScope() => new FakeServiceScope(new FakeServiceProvider(_eventService));
        }

        private sealed class ManualTimeProvider : TimeProvider
        {
            private DateTimeOffset _now;

            public ManualTimeProvider(DateTimeOffset start) => _now = start;

            public override DateTimeOffset GetUtcNow() => _now;

            public void Advance(TimeSpan delta) => _now += delta;
        }

        private sealed class TestLogger<T> : ILogger<T>
        {
            public List<string> Messages { get; } = new();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Messages.Add(formatter(state, exception));
            }

            private sealed class NullScope : IDisposable
            {
                public static readonly NullScope Instance = new();
                public void Dispose() { }
            }
        }
    }
}
