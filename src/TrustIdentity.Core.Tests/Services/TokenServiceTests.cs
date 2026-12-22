using System;
using System.Collections.Generic;
using System.Linq;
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

        private async Task<string> CreateValidJwtAsync()
        {
            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "https://test.identity",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };

            return await _tokenService.GenerateJwtAsync(token);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldAcceptWellFormedTokenMatchingPolicy()
        {
            var jwt = await CreateValidJwtAsync();

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.None, result.ErrorCode);
            Assert.NotNull(result.Principal);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectTamperedSignature()
        {
            var jwt = await CreateValidJwtAsync();
            var parts = jwt.Split('.');
            // Flip the signature so it no longer matches the payload
            var tampered = $"{parts[0]}.{parts[1]}.{new string(parts[2].Reverse().ToArray())}";

            var result = await _tokenService.ValidateTokenDetailedAsync(tampered);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectExpiredToken()
        {
            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "https://test.identity",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow.AddHours(-2),
                ExpiresAt = DateTime.UtcNow.AddHours(-1)
            };
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectInvalidIssuer()
        {
            var otherIssuerOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://other.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 }
            };
            var otherIssuerService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, otherIssuerOptions, null);

            var token = new Token
            {
                Issuer = "https://other.identity",
                Audience = "https://test.identity", // matches the validating service's expected audience
                SubjectId = "user1",
                ClientId = "client1",
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await otherIssuerService.GenerateJwtAsync(token);

            // Validated against the original service, whose configured issuer is "https://test.identity"
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidIssuer, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectInvalidAudience()
        {
            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "some-other-audience",
                SubjectId = "user1",
                ClientId = "client1",
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAudience, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectMalformedToken()
        {
            var result = await _tokenService.ValidateTokenDetailedAsync("not-a-jwt");

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Malformed, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldHonorConfiguredValidAudiencesPolicy()
        {
            _options.TokenValidation.ValidAudiences = new List<string> { "custom-audience" };

            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "custom-audience",
                SubjectId = "user1",
                ClientId = "client1",
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
        }
    }
}
