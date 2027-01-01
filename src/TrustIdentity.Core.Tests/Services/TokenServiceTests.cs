using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Abstractions.Models;
using TrustIdentity.Abstractions.Services;
using TrustIdentity.Core.Services;
using Xunit;

namespace TrustIdentity.Core.Tests.Services
{
    public class TokenServiceTests
    {
        private readonly TokenService _tokenService;
        private readonly Mock<IConfiguration> _mockConfig;
        private readonly TrustIdentityOptions _options;

        public TokenServiceTests()
        {
            _mockConfig = new Mock<IConfiguration>();
            _mockConfig.Setup(c => c["JwtSettings:SigningKey"]).Returns("12345678901234567890123456789012"); // 32 chars

            _options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions
                {
                    AccessTokenLifetime = 3600
                }
            };

            _tokenService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                _options,
                null // Use symmetric key
            );
        }

        [Fact]
        public async Task CreateAccessTokenAsync_ShouldCreateTokenWithCorrectProperties()
        {
            // Arrange
            var client = new Client { ClientId = "client1", AccessTokenLifetime = 3600 };
            var user = new User { SubjectId = "user1" };
            var scopes = new List<string> { "api1" };

            // Act
            var token = await _tokenService.CreateAccessTokenAsync(client, user, scopes);

            // Assert
            Assert.NotNull(token);
            Assert.Equal("client1", token.Audience);
            Assert.Equal("user1", token.SubjectId);
            Assert.Equal("https://test.identity", token.Issuer);
            Assert.Equal(3600, (token.ExpiresAt - token.IssuedAt).TotalSeconds, 1);
        }

        [Fact]
        public async Task GenerateJwtAsync_ShouldReturnString()
        {
             // Arrange
            var token = new Token 
            {
                Issuer = "https://test.identity",
                Audience = "client1",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };

            // Act
            var jwt = await _tokenService.GenerateJwtAsync(token);

            // Assert
            Assert.NotNull(jwt);
            Assert.NotEmpty(jwt);
            Assert.Contains(".", jwt); // JWT format
        }

        private static KeyManagementService CreateKeyManagementService(TrustIdentityOptions options)
        {
            var mockServiceProvider = new Mock<IServiceProvider>();
            mockServiceProvider.Setup(p => p.GetService(typeof(IEventService))).Returns(new Mock<IEventService>().Object);

            var mockScope = new Mock<IServiceScope>();
            mockScope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            mockScopeFactory.Setup(f => f.CreateScope()).Returns(mockScope.Object);

            return new KeyManagementService(NullLogger<KeyManagementService>.Instance, options, mockScopeFactory.Object);
        }

        [Fact]
        public async Task GenerateJwtAsync_WhenKeyManagementEnabled_SignsWithActiveKeyIdAsKidHeader()
        {
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                KeyManagement = new KeyManagementOptions { Enabled = true, RotationIntervalDays = 90, RolloverPeriodDays = 180 }
            };
            var keyManagementService = CreateKeyManagementService(options);
            var tokenService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, keyManagementService);

            var activeKey = await keyManagementService.GetCurrentSigningKeyAsync();
            var token = new Token
            {
                Issuer = options.IssuerUri,
                Audience = "client1",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };

            var jwt = await tokenService.GenerateJwtAsync(token);

            var handler = new JwtSecurityTokenHandler();
            var parsed = handler.ReadJwtToken(jwt);
            Assert.Equal(activeKey.KeyId, parsed.Header.Kid);
        }

        [Fact]
        public async Task ValidateTokenAsync_WhenKeyManagementEnabled_AcceptsTokenSignedWithPreviouslyActiveKey_DuringRollover()
        {
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                KeyManagement = new KeyManagementOptions { Enabled = true, RotationIntervalDays = 90, RolloverPeriodDays = 180 }
            };
            var keyManagementService = CreateKeyManagementService(options);
            var tokenService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, keyManagementService);

            var token = new Token
            {
                Issuer = options.IssuerUri,
                Audience = options.IssuerUri,
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await tokenService.GenerateJwtAsync(token);

            // Rotate away from the key that signed the token above - it must remain verifiable during the rollover period
            await keyManagementService.RotateKeyAsync();

            var isValid = await tokenService.ValidateTokenAsync(jwt);

            Assert.True(isValid);
        }

        [Fact]
        public async Task ValidateTokenAsync_WhenKeyManagementEnabled_RejectsTokenSignedWithExpiredRemovedKey()
        {
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                KeyManagement = new KeyManagementOptions { Enabled = true, RotationIntervalDays = 90, RolloverPeriodDays = 180 }
            };
            var keyManagementService = CreateKeyManagementService(options);
            var tokenService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, keyManagementService);

            var token = new Token
            {
                Issuer = options.IssuerUri,
                Audience = options.IssuerUri,
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await tokenService.GenerateJwtAsync(token);

            // Force the signing key past its retention policy and let cleanup remove it
            var signingKey = await keyManagementService.GetCurrentSigningKeyAsync();
            signingKey.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await keyManagementService.RotateKeyAsync();

            var isValid = await tokenService.ValidateTokenAsync(jwt);

            Assert.False(isValid);
        }
    }
}
