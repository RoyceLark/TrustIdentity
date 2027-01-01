using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Abstractions.Services;
using TrustIdentity.Core.Services;
using Xunit;

namespace TrustIdentity.Core.Tests.Services
{
    public class KeyManagementServiceTests
    {
        private readonly Mock<IEventService> _mockEventService = new();

        private KeyManagementService CreateService(TrustIdentityOptions? options = null)
        {
            options ??= new TrustIdentityOptions();

            _mockEventService.Setup(e => e.RaiseAsync(It.IsAny<Event>())).Returns(Task.CompletedTask);

            var mockServiceProvider = new Mock<IServiceProvider>();
            mockServiceProvider.Setup(p => p.GetService(typeof(IEventService))).Returns(_mockEventService.Object);

            var mockScope = new Mock<IServiceScope>();
            mockScope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            mockScopeFactory.Setup(f => f.CreateScope()).Returns(mockScope.Object);

            return new KeyManagementService(NullLogger<KeyManagementService>.Instance, options, mockScopeFactory.Object);
        }

        [Fact]
        public async Task Constructor_InitializesWithOneActiveKey()
        {
            var service = CreateService();

            var keys = await service.GetAllValidKeysAsync();

            Assert.Single(keys);
            Assert.True(keys.First().IsActive);
        }

        [Fact]
        public async Task GetCurrentSigningKeyAsync_ReturnsSameKey_WhenRotationNotDue()
        {
            var service = CreateService();

            var first = await service.GetCurrentSigningKeyAsync();
            var second = await service.GetCurrentSigningKeyAsync();

            Assert.Equal(first.KeyId, second.KeyId);
        }

        [Fact]
        public async Task GetCurrentSigningKeyAsync_AutomaticallyRotates_WhenRotationIntervalElapsed()
        {
            var options = new TrustIdentityOptions
            {
                KeyManagement = new KeyManagementOptions { Enabled = true, RotationIntervalDays = 1, RolloverPeriodDays = 30 }
            };
            var service = CreateService(options);

            var original = await service.GetCurrentSigningKeyAsync();
            original.ActiveFrom = DateTime.UtcNow.AddDays(-2); // simulate the rotation interval having elapsed

            var rotated = await service.GetCurrentSigningKeyAsync();

            Assert.NotEqual(original.KeyId, rotated.KeyId);
            Assert.True(rotated.IsActive);
            Assert.False(original.IsActive);

            _mockEventService.Verify(e => e.RaiseAsync(It.Is<Event>(evt => evt.Name == "KeyRotated")), Times.Once);
        }

        [Fact]
        public async Task RotateKeyAsync_DeactivatesOldKey_AndActivatesNewKey_WithoutThrowing()
        {
            var service = CreateService();
            var original = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();

            var current = await service.GetCurrentSigningKeyAsync();
            Assert.NotEqual(original.KeyId, current.KeyId);
            Assert.True(current.IsActive);
        }

        [Fact]
        public async Task RotateKeyAsync_KeepsOldKeyValid_DuringRolloverPeriod()
        {
            var options = new TrustIdentityOptions
            {
                KeyManagement = new KeyManagementOptions { Enabled = true, RotationIntervalDays = 90, RolloverPeriodDays = 180 }
            };
            var service = CreateService(options);
            var original = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();

            var validKeys = await service.GetAllValidKeysAsync();
            Assert.Contains(validKeys, k => k.KeyId == original.KeyId);
        }

        [Fact]
        public async Task GetAllValidKeysAsync_ExcludesExpiredKeys_AfterCleanup()
        {
            var service = CreateService();
            var original = (await service.GetAllValidKeysAsync()).First();
            original.ExpiresAt = DateTime.UtcNow.AddSeconds(-1); // force expiry

            await service.RotateKeyAsync(); // triggers cleanup of expired keys

            var remaining = await service.GetAllValidKeysAsync();
            Assert.DoesNotContain(remaining, k => k.KeyId == original.KeyId);
        }

        [Fact]
        public void Constructor_RaisesKeyCreatedAuditEvent()
        {
            CreateService();

            _mockEventService.Verify(e => e.RaiseAsync(It.Is<Event>(evt => evt.Name == "KeyCreated")), Times.Once);
        }

        [Fact]
        public async Task CleanupOfExpiredKey_RaisesKeyExpiredAuditEvent()
        {
            var service = CreateService();
            var original = (await service.GetAllValidKeysAsync()).First();
            original.ExpiresAt = DateTime.UtcNow.AddSeconds(-1); // force expiry

            await service.RotateKeyAsync(); // triggers cleanup of expired keys

            _mockEventService.Verify(e => e.RaiseAsync(It.Is<Event>(evt => evt.Name == "KeyExpired" && evt.Message.Contains(original.KeyId))), Times.Once);
        }

        [Fact]
        public async Task RotateKeyAsync_RaisesKeyRotatedAuditEvent()
        {
            var service = CreateService();

            await service.RotateKeyAsync();

            _mockEventService.Verify(e => e.RaiseAsync(It.Is<Event>(evt => evt.Name == "KeyRotated")), Times.Once);
        }

        [Fact]
        public async Task GetJwksAsync_ReturnsJwksContainingActiveKeyId()
        {
            var service = CreateService();
            var current = await service.GetCurrentSigningKeyAsync();

            var jwks = await service.GetJwksAsync();

            Assert.Contains(current.KeyId, jwks);
        }
    }
}
