using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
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
        private const string SigningKey = "12345678901234567890123456789012"; // 32 chars

        private readonly TokenService _tokenService;
        private readonly Mock<IConfiguration> _mockConfig;
        private readonly TrustIdentityOptions _options;

        public TokenServiceTests()
        {
            _mockConfig = new Mock<IConfiguration>();
            _mockConfig.Setup(c => c["JwtSettings:SigningKey"]).Returns(SigningKey);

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

        /// <summary>Builds a raw JWT string signed with the test signing key, bypassing TokenService defaults for test control.</summary>
        private static string BuildJwt(
            string issuer = "https://test.identity",
            string audience = "https://test.identity",
            DateTime? notBefore = null,
            DateTime? expires = null,
            string algorithm = SecurityAlgorithms.HmacSha256,
            string? key = null)
        {
            var now = DateTime.UtcNow;
            var credentials = new SigningCredentials(
                new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(key ?? SigningKey)),
                algorithm);

            var jwt = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: new[] { new Claim(JwtRegisteredClaimNames.Sub, "user1") },
                notBefore: notBefore ?? now.AddMinutes(-1),
                expires: expires ?? now.AddHours(1),
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(jwt);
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
        public async Task ValidateTokenDetailedAsync_ShouldAcceptValidToken()
        {
            var jwt = BuildJwt();

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.None, result.ErrorCode);
            Assert.NotNull(result.Principal);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectTamperedSignature()
        {
            var jwt = BuildJwt();
            var parts = jwt.Split('.');
            var tampered = $"{parts[0]}.{parts[1]}.{parts[2]}AAAA";

            var result = await _tokenService.ValidateTokenDetailedAsync(tampered);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectExpiredToken()
        {
            var jwt = BuildJwt(notBefore: DateTime.UtcNow.AddHours(-2), expires: DateTime.UtcNow.AddHours(-1));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectInvalidIssuer()
        {
            var jwt = BuildJwt(issuer: "https://attacker.identity");

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidIssuer, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectInvalidAudience()
        {
            var jwt = BuildJwt(audience: "https://some-other-client");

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
        public async Task ValidateTokenDetailedAsync_ShouldRejectToken_WhenAlgorithmNotInAllowedPolicy()
        {
            // Policy only permits HS384, but the token below is correctly signed with HS256 using the service's own key
            var restrictedOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                JwtValidation = new JwtValidationOptions
                {
                    AllowedSigningAlgorithms = new List<string> { SecurityAlgorithms.HmacSha384 }
                }
            };
            var restrictedService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                restrictedOptions,
                null);

            var jwt = BuildJwt();

            var result = await restrictedService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.NotEqual(TokenValidationErrorCode.None, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenAsync_ShouldReturnFalse_ForInvalidToken()
        {
            var isValid = await _tokenService.ValidateTokenAsync("not-a-jwt");

            Assert.False(isValid);
        }
    }
}
