using System;
using System.Collections.Generic;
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
        public async Task ValidateTokenDetailedAsync_ShouldSucceed_ForValidToken()
        {
            // Arrange
            var client = new Client { ClientId = "https://test.identity" };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await _tokenService.GenerateJwtAsync(token);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.True(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.None, result.ErrorCode);
            Assert.NotNull(result.Principal);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectExpiredToken_WithExpiredErrorCode()
        {
            // Arrange
            var client = new Client { ClientId = "https://test.identity" };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            token.IssuedAt = DateTime.UtcNow.AddHours(-2);
            token.ExpiresAt = DateTime.UtcNow.AddHours(-1);
            var jwt = await _tokenService.GenerateJwtAsync(token);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectTamperedToken_WithInvalidSignatureErrorCode()
        {
            // Arrange
            var client = new Client { ClientId = "https://test.identity" };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await _tokenService.GenerateJwtAsync(token);
            var tamperedJwt = jwt.Substring(0, jwt.Length - 5) + "XXXXX";

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(tamperedJwt);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectMalformedToken_WithMalformedErrorCode()
        {
            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync("not.a.valid.jwt.token");

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Malformed, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectUntrustedIssuer_WithInvalidIssuerErrorCode()
        {
            // Arrange
            var token = new Token
            {
                Issuer = "https://untrusted.issuer",
                Audience = "https://test.identity",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await _tokenService.GenerateJwtAsync(token);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidIssuer, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectUnexpectedAudience_WithInvalidAudienceErrorCode()
        {
            // Arrange
            var token = new Token
            {
                Issuer = "https://test.identity",
                Audience = "https://unexpected.audience",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await _tokenService.GenerateJwtAsync(token);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAudience, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldHonorConfiguredValidIssuersAndAudiences()
        {
            // Arrange
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions
                {
                    ValidIssuers = { "https://partner.issuer" },
                    ValidAudiences = { "https://partner.audience" }
                }
            };
            var service = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null);

            var token = new Token
            {
                Issuer = "https://partner.issuer",
                Audience = "https://partner.audience",
                SubjectId = "user1",
                ClientId = "client1",
                Scopes = new List<string> { "api1" },
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var jwt = await service.GenerateJwtAsync(token);

            // Act
            var result = await service.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.True(result.IsValid);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectDisallowedAlgorithm_WithInvalidAlgorithmErrorCode()
        {
            // Arrange
            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions
                {
                    AllowedSigningAlgorithms = new List<string> { "HS384" } // token is signed with HS256
                }
            };
            var service = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null);

            var client = new Client { ClientId = "https://test.identity" };
            var user = new User { SubjectId = "user1" };
            var token = await service.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await service.GenerateJwtAsync(token);

            // Act
            var result = await service.ValidateTokenDetailedAsync(jwt);

            // Assert: the token's HS256 header is checked against the allow-list before
            // signature validation, so the rejection is deterministically algorithm-related.
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAlgorithm, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectNoneAlgorithmToken_WithInvalidAlgorithmErrorCode()
        {
            // Arrange: build an unsigned JWT with header alg "none" directly, bypassing GenerateJwtAsync
            // (which always signs), to exercise the classic "alg: none" attack the criteria call out.
            var header = System.Text.Json.JsonSerializer.Serialize(new { alg = "none", typ = "JWT" });
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                iss = "https://test.identity",
                aud = "https://test.identity",
                sub = "user1",
                exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                nbf = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            string Base64UrlEncode(string s) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var noneAlgToken = $"{Base64UrlEncode(header)}.{Base64UrlEncode(payload)}.";

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(noneAlgToken);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAlgorithm, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectNotYetValidToken_WithNotYetValidErrorCode()
        {
            // Arrange: nbf far enough in the future to exceed the default 300s clock skew
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("12345678901234567890123456789012"));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var jwtToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: "https://test.identity",
                audience: "https://test.identity",
                notBefore: DateTime.UtcNow.AddMinutes(10),
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials);
            var jwt = handler.WriteToken(jwtToken);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.NotYetValid, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldHonorConfiguredClockSkew()
        {
            // Arrange: nbf 2 minutes in the future
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("12345678901234567890123456789012"));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var jwtToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: "https://test.identity",
                audience: "https://test.identity",
                notBefore: DateTime.UtcNow.AddMinutes(2),
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials);
            var jwt = handler.WriteToken(jwtToken);

            var strictOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions { ClockSkewSeconds = 30 }
            };
            var strictService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, strictOptions, null);

            var lenientOptions = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions { ClockSkewSeconds = 300 }
            };
            var lenientService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, lenientOptions, null);

            // Act
            var strictResult = await strictService.ValidateTokenDetailedAsync(jwt);
            var lenientResult = await lenientService.ValidateTokenDetailedAsync(jwt);

            // Assert: the same token is rejected under a short configured clock skew but
            // accepted under a longer one, proving ClockSkewSeconds is honored.
            Assert.False(strictResult.IsValid);
            Assert.Equal(TokenValidationErrorCode.NotYetValid, strictResult.ErrorCode);
            Assert.True(lenientResult.IsValid);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldRejectTokenWithoutExpiration_WhenRequireExpirationTimeIsTrue()
        {
            // Arrange: a token with no "exp" claim at all
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("12345678901234567890123456789012"));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var jwtToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: "https://test.identity",
                audience: "https://test.identity",
                notBefore: DateTime.UtcNow,
                expires: null,
                signingCredentials: credentials);
            var jwt = handler.WriteToken(jwtToken);

            // Act
            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            // Assert: default policy requires an expiration claim
            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ShouldAcceptTokenWithoutExpiration_WhenRequireExpirationTimeIsFalse()
        {
            // Arrange
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("12345678901234567890123456789012"));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var jwtToken = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: "https://test.identity",
                audience: "https://test.identity",
                notBefore: DateTime.UtcNow,
                expires: null,
                signingCredentials: credentials);
            var jwt = handler.WriteToken(jwtToken);

            var options = new TrustIdentityOptions
            {
                IssuerUri = "https://test.identity",
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions { RequireExpirationTime = false }
            };
            var service = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, options, null);

            // Act
            var result = await service.ValidateTokenDetailedAsync(jwt);

            // Assert
            Assert.True(result.IsValid);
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
    }
}
