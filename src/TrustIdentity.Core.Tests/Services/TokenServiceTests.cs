using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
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

        [Fact]
        public void Constructor_ShouldThrow_WhenKeyManagementEnabledButServiceNotProvided()
        {
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                KeyManagement = new KeyManagementOptions { Enabled = true }
            };

            Assert.Throws<InvalidOperationException>(() =>
                new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, null));
        }

        private static SigningKey CreateRsaSigningKey(string keyId, bool isActive = true)
        {
            var now = DateTime.UtcNow;
            return new SigningKey
            {
                KeyId = keyId,
                RsaKey = RSA.Create(2048),
                CreatedAt = now,
                ActiveFrom = now,
                ExpiresAt = now.AddDays(270),
                IsActive = isActive,
                Algorithm = "RS256"
            };
        }

        [Fact]
        public async Task GenerateJwtAsync_ShouldSignWithActiveManagedKey_WhenKeyManagementEnabled()
        {
            // Arrange
            var activeKey = CreateRsaSigningKey("active-key");
            var mockKeyManagement = new Mock<IKeyManagementService>();
            mockKeyManagement.Setup(k => k.GetCurrentSigningKeyAsync()).ReturnsAsync(activeKey);

            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                KeyManagement = new KeyManagementOptions { Enabled = true }
            };

            var tokenService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, mockKeyManagement.Object);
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
            var jwt = await tokenService.GenerateJwtAsync(token);

            // Assert
            var header = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(jwt);
            Assert.Equal("RS256", header.Header.Alg);
            Assert.Equal("active-key", header.Header.Kid);
        }

        [Fact]
        public async Task ValidateTokenAsync_ShouldValidate_TokenSignedByPreviousKey_DuringRolloverPeriod()
        {
            // Arrange: a token signed by a now-rotated-out key must still validate as long as
            // the key manager still reports it via GetAllValidKeysAsync (the rollover period).
            var previousKey = CreateRsaSigningKey("previous-key", isActive: false);
            var currentKey = CreateRsaSigningKey("current-key", isActive: true);

            var mockKeyManagement = new Mock<IKeyManagementService>();
            mockKeyManagement.Setup(k => k.GetCurrentSigningKeyAsync()).ReturnsAsync(previousKey);

            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                KeyManagement = new KeyManagementOptions { Enabled = true }
            };

            var signingService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null, mockKeyManagement.Object);
            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "https://test.identity",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string>(),
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await signingService.GenerateJwtAsync(token);

            // Now simulate rotation having happened: GetAllValidKeysAsync returns both keys (rollover).
            mockKeyManagement.Setup(k => k.GetAllValidKeysAsync()).ReturnsAsync(new[] { previousKey, currentKey });
            var isValidDuringRollover = await signingService.ValidateTokenAsync(jwt);

            // Now simulate the previous key having fully expired and been removed.
            mockKeyManagement.Setup(k => k.GetAllValidKeysAsync()).ReturnsAsync(new[] { currentKey });
            var isValidAfterExpiry = await signingService.ValidateTokenAsync(jwt);

            // Assert
            Assert.True(isValidDuringRollover);
            Assert.False(isValidAfterExpiry);
        }
    }
}
