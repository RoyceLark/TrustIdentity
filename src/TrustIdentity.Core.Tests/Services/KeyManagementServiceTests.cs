using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Core.Services;
using Xunit;

namespace TrustIdentity.Core.Tests.Services
{
    public class KeyManagementServiceTests
    {
        private static KeyManagementService CreateService(int rotationIntervalDays = 90, int rolloverPeriodDays = 180)
        {
            var options = new TrustIdentityOptions
            {
                KeyManagement = new KeyManagementOptions
                {
                    Enabled = true,
                    RotationIntervalDays = rotationIntervalDays,
                    RolloverPeriodDays = rolloverPeriodDays
                }
            };

            return new KeyManagementService(NullLogger<KeyManagementService>.Instance, options);
        }

        [Fact]
        public async Task GetCurrentSigningKeyAsync_ShouldReturnActiveKey_WhenWithinRotationInterval()
        {
            var service = CreateService(rotationIntervalDays: 90, rolloverPeriodDays: 180);

            var key1 = await service.GetCurrentSigningKeyAsync();
            var key2 = await service.GetCurrentSigningKeyAsync();

            Assert.True(key1.IsActive);
            Assert.Equal(key1.KeyId, key2.KeyId);
        }

        [Fact]
        public async Task GetCurrentSigningKeyAsync_ShouldRotateAutomatically_WhenRotationIntervalElapsed()
        {
            // RotationIntervalDays = -1 guarantees the active key's age always exceeds the interval,
            // so rotation happens automatically without RotateKeyAsync ever being called explicitly.
            var service = CreateService(rotationIntervalDays: -1, rolloverPeriodDays: 180);

            var initialKeys = await service.GetAllValidKeysAsync();
            var initialKeyId = initialKeys.Single().KeyId;

            var rotatedKey = await service.GetCurrentSigningKeyAsync();

            Assert.NotEqual(initialKeyId, rotatedKey.KeyId);
            Assert.True(rotatedKey.IsActive);
        }

        [Fact]
        public async Task RotateKeyAsync_ShouldDeactivateOldKey_AndActivateNewKey()
        {
            var service = CreateService();
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();

            var newKey = await service.GetCurrentSigningKeyAsync();
            Assert.NotEqual(originalKey.KeyId, newKey.KeyId);
            Assert.True(newKey.IsActive);
        }

        [Fact]
        public async Task GetAllValidKeysAsync_ShouldStillReturnPreviousKey_DuringRolloverPeriod()
        {
            var service = CreateService(rotationIntervalDays: 90, rolloverPeriodDays: 180);
            var originalKey = await service.GetCurrentSigningKeyAsync();

            await service.RotateKeyAsync();

            var validKeys = (await service.GetAllValidKeysAsync()).ToList();

            // Previously issued tokens signed by the rotated-out key must remain verifiable.
            Assert.Contains(validKeys, k => k.KeyId == originalKey.KeyId);
            Assert.Contains(validKeys, k => k.IsActive);
            Assert.Equal(2, validKeys.Count);
        }

        [Fact]
        public async Task GetAllValidKeysAsync_ShouldExcludeExpiredKeys()
        {
            // RolloverPeriodDays negative enough that ExpiresAt (CreatedAt + rotation + rollover) is already in the past.
            var service = CreateService(rotationIntervalDays: 90, rolloverPeriodDays: -200);

            var validKeys = await service.GetAllValidKeysAsync();

            Assert.Empty(validKeys);
        }

        [Fact]
        public async Task GetJwksAsync_ShouldExcludeExpiredKeys_PerPolicy()
        {
            var service = CreateService(rotationIntervalDays: 90, rolloverPeriodDays: -200);

            var jwks = await service.GetJwksAsync();

            Assert.Contains("\"keys\":[]", jwks.Replace(" ", ""));
        }

        [Fact]
        public async Task GetJwksAsync_ShouldPublishBase64UrlEncodedKeyMaterial()
        {
            var service = CreateService();
            var currentKey = await service.GetCurrentSigningKeyAsync();
            var expectedModulus = currentKey.RsaKey!.ExportParameters(false).Modulus!;
            var expectedExponent = currentKey.RsaKey!.ExportParameters(false).Exponent!;

            var jwks = await service.GetJwksAsync();

            using var doc = System.Text.Json.JsonDocument.Parse(jwks);
            var jwk = doc.RootElement.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("kid").GetString() == currentKey.KeyId);

            Assert.Equal("RSA", jwk.GetProperty("kty").GetString());
            Assert.Equal("sig", jwk.GetProperty("use").GetString());
            Assert.Equal(expectedModulus, Base64UrlEncoder.DecodeBytes(jwk.GetProperty("n").GetString()));
            Assert.Equal(expectedExponent, Base64UrlEncoder.DecodeBytes(jwk.GetProperty("e").GetString()));
        }
    }
}
