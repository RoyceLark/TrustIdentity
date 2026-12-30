using System.Collections.Generic;
using System.Threading.Tasks;
using TrustIdentity.Abstractions.Models;
namespace TrustIdentity.Abstractions.Services;

/// <summary>
/// Service for creating and validating tokens (Access tokens, ID tokens, Refresh tokens)
/// </summary>
public interface ITokenService
{
    /// <summary>
    /// Creates an access token for the specified client and user
    /// </summary>
    /// <param name="client">The client requesting the token</param>
    /// <param name="user">The user for whom the token is being created</param>
    /// <param name="scopes">The requested scopes</param>
    /// <param name="dpopJkt">Optional DPoP JWK thumbprint for token binding</param>
    /// <returns>A token object</returns>
    Task<Token> CreateAccessTokenAsync(Client client, User user, IEnumerable<string> scopes, string? dpopJkt = null);
    
    /// <summary>
    /// Creates a refresh token for the specified client and user
    /// </summary>
    /// <param name="client">The client requesting the token</param>
    /// <param name="user">The user</param>
    /// <returns>A token object representing the refresh token</returns>
    Task<Token> CreateRefreshTokenAsync(Client client, User user);
    
    /// <summary>
    /// Generates a JWT string from a token object
    /// </summary>
    /// <param name="token">The token object</param>
    /// <returns>A signed JWT string</returns>
    Task<string> GenerateJwtAsync(Token token);
    
    /// <summary>
    /// Validates a token string
    /// </summary>
    /// <param name="token">The token string</param>
    /// <returns>True if valid; otherwise false</returns>
    Task<bool> ValidateTokenAsync(string token);

    /// <summary>
    /// Validates a token and returns its claims
    /// </summary>
    Task<TokenValidationResultDetailed> ValidateTokenDetailedAsync(string token);
}

/// <summary>
/// Result of token validation with details
/// </summary>
public class TokenValidationResultDetailed
{
    /// <summary>Whether the token is valid</summary>
    public bool IsValid { get; set; }
    /// <summary>Error message if invalid</summary>
    public string? Error { get; set; }
    /// <summary>Structured error code describing why validation failed; None when IsValid is true</summary>
    public TokenValidationErrorCode ErrorCode { get; set; } = TokenValidationErrorCode.None;
    /// <summary>The claims if valid</summary>
    public System.Security.Claims.ClaimsPrincipal? Principal { get; set; }
}

/// <summary>
/// Structured reason codes for JWT validation failures
/// </summary>
public enum TokenValidationErrorCode
{
    /// <summary>No error; the token is valid</summary>
    None,
    /// <summary>The token could not be parsed (malformed or tampered)</summary>
    Malformed,
    /// <summary>The token's signature did not validate against the trusted signing key</summary>
    InvalidSignature,
    /// <summary>The token's signing algorithm is not in the configured allow-list</summary>
    InvalidAlgorithm,
    /// <summary>The token's issuer is not trusted</summary>
    InvalidIssuer,
    /// <summary>The token's audience does not match any configured valid audience</summary>
    InvalidAudience,
    /// <summary>The token has expired</summary>
    Expired,
    /// <summary>The token is not yet valid (used before its "nbf" claim)</summary>
    NotYetValid,
    /// <summary>An unexpected error occurred during validation</summary>
    Unknown
}