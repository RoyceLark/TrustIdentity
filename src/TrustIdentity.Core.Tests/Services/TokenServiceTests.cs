using System;
using System.Collections.Generic;
using System.Security.Claims;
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
        public async Task ValidateTokenAsync_WithRevokedToken_ShouldReturnFalse()
        {
            // Arrange
            var mockRevocationService = new Mock<ITokenRevocationService>();
            mockRevocationService.Setup(r => r.IsRevokedAsync(It.IsAny<string>())).ReturnsAsync(true);

            var tokenService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                _options,
                null,
                mockRevocationService.Object);

            var token = new Token
            {
                Issuer = _options.IssuerUri,
                Audience = _options.IssuerUri, // TokenService validates audience against its own issuer
                SubjectId = "user1",
                Jti = Guid.NewGuid().ToString(),
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await tokenService.GenerateJwtAsync(token);

            // Act
            var isValid = await tokenService.ValidateTokenAsync(jwt);

            // Assert
            Assert.False(isValid);
            mockRevocationService.Verify(r => r.IsRevokedAsync(token.Jti), Times.Once);
        }

        [Fact]
        public async Task ValidateTokenAsync_WithNonRevokedToken_ShouldReturnTrue()
        {
            // Arrange
            var mockRevocationService = new Mock<ITokenRevocationService>();
            mockRevocationService.Setup(r => r.IsRevokedAsync(It.IsAny<string>())).ReturnsAsync(false);

            var tokenService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                _options,
                null,
                mockRevocationService.Object);

            var token = new Token
            {
                Issuer = _options.IssuerUri,
                Audience = _options.IssuerUri, // TokenService validates audience against its own issuer
                SubjectId = "user1",
                Jti = Guid.NewGuid().ToString(),
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await tokenService.GenerateJwtAsync(token);

            // Act
            var isValid = await tokenService.ValidateTokenAsync(jwt);

            // Assert
            Assert.True(isValid);
        }

        [Fact]
        public async Task CreateAccessTokenAsync_ShouldAssignUniqueJti()
        {
            // Arrange
            var client = new Client { ClientId = "client1", AccessTokenLifetime = 3600 };
            var user = new User { SubjectId = "user1" };

            // Act
            var token1 = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var token2 = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });

            // Assert
            Assert.False(string.IsNullOrEmpty(token1.Jti));
            Assert.NotEqual(token1.Jti, token2.Jti);
        }
    }
}
