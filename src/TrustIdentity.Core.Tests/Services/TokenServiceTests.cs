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
                },
                Validation = new ValidationOptions
                {
                    ValidIssuers = new List<string> { "https://test.identity" },
                    ValidAudiences = new List<string> { "client1" },
                    AllowedSigningAlgorithms = new List<string> { "HS256" },
                    ClockSkewSeconds = 0,
                    RequireExpirationTime = true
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

        private static JwtSecurityToken CreateRawToken(
            string issuer = "https://test.identity",
            string audience = "client1",
            string signingKey = "12345678901234567890123456789012",
            string algorithm = SecurityAlgorithms.HmacSha256,
            DateTime? notBefore = null,
            DateTime? expires = null)
        {
            var now = DateTime.UtcNow;
            var key = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(signingKey));
            var credentials = new SigningCredentials(key, algorithm);
            return new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: new[] { new Claim(JwtRegisteredClaimNames.Sub, "user1") },
                notBefore: notBefore ?? now.AddSeconds(-10),
                expires: expires ?? now.AddHours(1),
                signingCredentials: credentials);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ValidToken_IsAccepted()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(CreateRawToken());

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.None, result.ErrorCode);
            Assert.NotNull(result.Principal);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_TamperedSignature_IsRejected()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(
                CreateRawToken(signingKey: "99999999999999999999999999999999"));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ExpiredToken_IsRejected()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(
                CreateRawToken(
                    notBefore: DateTime.UtcNow.AddHours(-2),
                    expires: DateTime.UtcNow.AddMinutes(-5)));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_NotYetValidToken_IsRejected()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(
                CreateRawToken(
                    notBefore: DateTime.UtcNow.AddHours(1),
                    expires: DateTime.UtcNow.AddHours(2)));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.NotYetValid, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_WrongIssuer_IsRejected()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(
                CreateRawToken(issuer: "https://untrusted.issuer"));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidIssuer, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_WrongAudience_IsRejected()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(
                CreateRawToken(audience: "unknown-client"));

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAudience, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_NoneAlgorithm_IsRejected()
        {
            // Classic "alg: none" attack: an unsigned token with no signing credentials.
            var now = DateTime.UtcNow;
            var unsignedToken = new JwtSecurityToken(
                issuer: "https://test.identity",
                audience: "client1",
                claims: new[] { new Claim(JwtRegisteredClaimNames.Sub, "user1") },
                notBefore: now.AddSeconds(-10),
                expires: now.AddHours(1));
            var jwt = new JwtSecurityTokenHandler().WriteToken(unsignedToken);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.DisallowedAlgorithm, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_AlgorithmNotInAllowList_IsRejected()
        {
            // The token is correctly signed with HS256 using the service's own key, but the
            // service's policy only allows HS512 - the algorithm allow-list must still reject it.
            var restrictedOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions
                {
                    ValidIssuers = new List<string> { "https://test.identity" },
                    ValidAudiences = new List<string> { "client1" },
                    AllowedSigningAlgorithms = new List<string> { SecurityAlgorithms.HmacSha512 },
                    ClockSkewSeconds = 0,
                    RequireExpirationTime = true
                }
            };
            var restrictedService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                restrictedOptions,
                null);

            var jwt = new JwtSecurityTokenHandler().WriteToken(CreateRawToken());

            var result = await restrictedService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.DisallowedAlgorithm, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_MalformedToken_IsRejected()
        {
            var result = await _tokenService.ValidateTokenDetailedAsync("not-a-jwt-token");

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Malformed, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenAsync_ValidToken_ReturnsTrue()
        {
            var jwt = new JwtSecurityTokenHandler().WriteToken(CreateRawToken());

            var isValid = await _tokenService.ValidateTokenAsync(jwt);

            Assert.True(isValid);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_DefaultAudiencePolicy_AcceptsRealClientAudience()
        {
            // With no ValidAudiences configured, a real token - whose audience is the client ID,
            // not the issuer URI (see CreateAccessTokenAsync) - must still be accepted.
            var defaultOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions
                {
                    ValidIssuers = new List<string> { "https://test.identity" },
                    AllowedSigningAlgorithms = new List<string> { "HS256" },
                    ClockSkewSeconds = 0,
                    RequireExpirationTime = true
                }
            };
            var defaultService = new TokenService(
                _mockConfig.Object,
                NullLogger<TokenService>.Instance,
                defaultOptions,
                null);

            var client = new Client { ClientId = "some-real-client", AccessTokenLifetime = 3600 };
            var user = new User { SubjectId = "user1" };
            var token = await defaultService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await defaultService.GenerateJwtAsync(token);

            var result = await defaultService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.None, result.ErrorCode);
        }
    }
}
