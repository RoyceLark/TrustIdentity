using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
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
        public async Task ValidateTokenDetailedAsync_ReturnsValid_ForTokenSignedWithTrustedKey()
        {
            var client = new Client { ClientId = _options.IssuerUri };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Null(result.ErrorCode);
            Assert.NotNull(result.Principal);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsInvalidSignature_ForTokenSignedWithUntrustedKey()
        {
            var otherConfig = new Mock<IConfiguration>();
            otherConfig.Setup(c => c["JwtSettings:SigningKey"]).Returns("00000000000000000000000000000000");
            var otherService = new TokenService(otherConfig.Object, NullLogger<TokenService>.Instance, _options, null);

            var client = new Client { ClientId = _options.IssuerUri };
            var user = new User { SubjectId = "user1" };
            var token = await otherService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await otherService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsExpired_ForExpiredToken()
        {
            var client = new Client { ClientId = _options.IssuerUri };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            token.IssuedAt = DateTime.UtcNow.AddHours(-2);
            token.ExpiresAt = DateTime.UtcNow.AddHours(-1);
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Expired, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsNotYetValid_ForTokenWithFutureNotBefore()
        {
            var jwt = CreateJwt(
                issuer: _options.IssuerUri,
                audience: _options.IssuerUri,
                notBefore: DateTime.UtcNow.AddHours(1),
                expires: DateTime.UtcNow.AddHours(2),
                algorithm: SecurityAlgorithms.HmacSha256);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.NotYetValid, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsInvalidIssuer_ForUnrecognizedIssuer()
        {
            var jwt = CreateJwt(
                issuer: "https://attacker.example",
                audience: _options.IssuerUri,
                notBefore: DateTime.UtcNow,
                expires: DateTime.UtcNow.AddHours(1),
                algorithm: SecurityAlgorithms.HmacSha256);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidIssuer, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsInvalidAudience_ForUnrecognizedAudience()
        {
            var client = new Client { ClientId = "some-other-client" };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await _tokenService.GenerateJwtAsync(token);

            var result = await _tokenService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAudience, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsInvalidAlgorithm_WhenAlgorithmNotInAllowList()
        {
            var restrictedOptions = new TrustIdentityOptions
            {
                IssuerUri = _options.IssuerUri,
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions { AllowedSigningAlgorithms = new List<string> { SecurityAlgorithms.RsaSha256 } }
            };
            var restrictedService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, restrictedOptions, null);

            var client = new Client { ClientId = _options.IssuerUri };
            var user = new User { SubjectId = "user1" };
            var token = await restrictedService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await restrictedService.GenerateJwtAsync(token); // signed with HS256

            var result = await restrictedService.ValidateTokenDetailedAsync(jwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidAlgorithm, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsMalformed_ForUnparsableToken()
        {
            var result = await _tokenService.ValidateTokenDetailedAsync("not-a-valid-jwt-token");

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.Malformed, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_ReturnsInvalidSignature_ForTamperedToken()
        {
            var client = new Client { ClientId = _options.IssuerUri };
            var user = new User { SubjectId = "user1" };
            var token = await _tokenService.CreateAccessTokenAsync(client, user, new List<string> { "api1" });
            var jwt = await _tokenService.GenerateJwtAsync(token);
            var tamperedJwt = jwt.Substring(0, jwt.Length - 5) + "XXXXX";

            var result = await _tokenService.ValidateTokenDetailedAsync(tamperedJwt);

            Assert.False(result.IsValid);
            Assert.Equal(TokenValidationErrorCode.InvalidSignature, result.ErrorCode);
        }

        [Fact]
        public async Task ValidateTokenDetailedAsync_AcceptsConfiguredAdditionalIssuerAndAudience()
        {
            var policyOptions = new TrustIdentityOptions
            {
                IssuerUri = _options.IssuerUri,
                Authentication = new AuthenticationOptions { AccessTokenLifetime = 3600 },
                Validation = new ValidationOptions
                {
                    ValidIssuers = new List<string> { "https://partner.identity" },
                    ValidAudiences = new List<string> { "https://partner.api" }
                }
            };
            var policyService = new TokenService(_mockConfig.Object, NullLogger<TokenService>.Instance, policyOptions, null);

            var jwt = CreateJwt(
                issuer: "https://partner.identity",
                audience: "https://partner.api",
                notBefore: DateTime.UtcNow,
                expires: DateTime.UtcNow.AddHours(1),
                algorithm: SecurityAlgorithms.HmacSha256);

            var result = await policyService.ValidateTokenDetailedAsync(jwt);

            Assert.True(result.IsValid);
            Assert.Null(result.ErrorCode);
        }

        private string CreateJwt(string issuer, string audience, DateTime notBefore, DateTime expires, string algorithm)
        {
            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("12345678901234567890123456789012"));
            var credentials = new SigningCredentials(key, algorithm);
            var claims = new List<Claim> { new Claim(JwtRegisteredClaimNames.Sub, "user1") };

            var jwtToken = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                notBefore: notBefore,
                expires: expires,
                signingCredentials: credentials);

            return handler.WriteToken(jwtToken);
        }
    }
}
