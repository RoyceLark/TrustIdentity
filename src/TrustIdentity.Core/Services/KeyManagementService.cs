using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Abstractions.Services;

namespace TrustIdentity.Core.Services;

/// <summary>
/// Automatic key management and rotation service
/// </summary>
public class KeyManagementService : IKeyManagementService
{
    private readonly ILogger<KeyManagementService> _logger;
    private readonly TrustIdentityOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly List<SigningKey> _keys = new();
    private readonly object _lock = new();

    /// <summary>
    /// Initializes a new instance of KeyManagementService
    /// </summary>
    public KeyManagementService(ILogger<KeyManagementService> logger, TrustIdentityOptions options, IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _options = options;
        _scopeFactory = scopeFactory;

        SigningKey? initialKey = null;
        lock (_lock)
        {
            if (!_keys.Any())
            {
                initialKey = GenerateNewKey();
                _keys.Add(initialKey);
            }
        }

        if (initialKey != null)
        {
            _logger.LogInformation("Initialized key management with key {KeyId}", initialKey.KeyId);
            AuditAsync("KeyCreated", initialKey.KeyId, $"Generated initial signing key {initialKey.KeyId}").GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Gets the current active signing key, automatically rotating it if the configured rotation interval has elapsed
    /// </summary>
    public async Task<SigningKey> GetCurrentSigningKeyAsync()
    {
        SigningKey current;
        SigningKey? rotatedFrom = null;
        bool created = false;
        List<SigningKey> removed;

        lock (_lock)
        {
            var activeKey = _keys.FirstOrDefault(k => k.IsActive && k.ActiveFrom <= DateTime.UtcNow && k.ExpiresAt > DateTime.UtcNow);

            if (activeKey != null && IsRotationDue(activeKey))
            {
                rotatedFrom = activeKey;
                activeKey.IsActive = false;
                current = GenerateNewKey();
                _keys.Add(current);
            }
            else if (activeKey == null)
            {
                current = GenerateNewKey();
                _keys.Add(current);
                created = true;
            }
            else
            {
                current = activeKey;
            }

            removed = CleanupExpiredKeysLocked();
        }

        foreach (var expired in removed)
        {
            _logger.LogInformation("Removed expired key {KeyId}", expired.KeyId);
            await AuditAsync("KeyExpired", expired.KeyId, $"Removed expired signing key {expired.KeyId}");
        }

        if (rotatedFrom != null)
        {
            _logger.LogInformation("Automatically rotated key {OldKeyId} to {NewKeyId} after rotation interval elapsed", rotatedFrom.KeyId, current.KeyId);
            await AuditAsync("KeyRotated", current.KeyId, $"Automatically rotated signing key from {rotatedFrom.KeyId} to {current.KeyId}");
        }
        else if (created)
        {
            _logger.LogWarning("No active key found, generated new key {KeyId}", current.KeyId);
            await AuditAsync("KeyCreated", current.KeyId, $"Generated signing key {current.KeyId}");
        }

        return current;
    }

    /// <summary>
    /// Gets all valid signing keys (for token validation)
    /// </summary>
    public Task<IEnumerable<SigningKey>> GetAllValidKeysAsync()
    {
        lock (_lock)
        {
            var validKeys = _keys.Where(k => k.ExpiresAt > DateTime.UtcNow).ToList();
            return Task.FromResult<IEnumerable<SigningKey>>(validKeys);
        }
    }

    /// <summary>
    /// Explicitly rotates the signing key
    /// </summary>
    public async Task RotateKeyAsync()
    {
        SigningKey? currentKey;
        SigningKey newKey;
        List<SigningKey> removed;

        lock (_lock)
        {
            currentKey = _keys.FirstOrDefault(k => k.IsActive);
            if (currentKey != null)
            {
                currentKey.IsActive = false;
            }

            newKey = GenerateNewKey();
            _keys.Add(newKey);

            removed = CleanupExpiredKeysLocked();
        }

        if (currentKey != null)
        {
            _logger.LogInformation("Deactivated key {KeyId}", currentKey.KeyId);
        }
        _logger.LogInformation("Rotated to new key {KeyId}", newKey.KeyId);

        foreach (var expired in removed)
        {
            _logger.LogInformation("Removed expired key {KeyId}", expired.KeyId);
            await AuditAsync("KeyExpired", expired.KeyId, $"Removed expired signing key {expired.KeyId}");
        }

        await AuditAsync("KeyRotated", newKey.KeyId, currentKey != null
            ? $"Rotated signing key from {currentKey.KeyId} to {newKey.KeyId}"
            : $"Activated initial signing key {newKey.KeyId}");
    }

    /// <summary>
    /// Gets the JWKS (JSON Web Key Set) for discovery
    /// </summary>
    public Task<string> GetJwksAsync()
    {
        lock (_lock)
        {
            var validKeys = _keys.Where(k => k.ExpiresAt > DateTime.UtcNow).ToList();
            var jwks = new
            {
                keys = validKeys.Select(k => new
                {
                    kty = "RSA",
                    use = "sig",
                    kid = k.KeyId,
                    alg = k.Algorithm,
                    n = k.RsaKey != null ? Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(k.RsaKey.ExportParameters(false).Modulus!) : null,
                    e = k.RsaKey != null ? Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(k.RsaKey.ExportParameters(false).Exponent!) : null
                }).ToArray()
            };

            return Task.FromResult(JsonSerializer.Serialize(jwks));
        }
    }

    /// <summary>
    /// Whether the active key has been active for at least the configured rotation interval
    /// </summary>
    private bool IsRotationDue(SigningKey activeKey)
    {
        return DateTime.UtcNow - activeKey.ActiveFrom >= TimeSpan.FromDays(_options.KeyManagement.RotationIntervalDays);
    }

    /// <summary>
    /// Generates a new signing key
    /// </summary>
    private SigningKey GenerateNewKey()
    {
        var rsa = RSA.Create(2048);
        var keyId = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;

        return new SigningKey
        {
            KeyId = keyId,
            RsaKey = rsa,
            CreatedAt = now,
            ActiveFrom = now,
            ExpiresAt = now.AddDays(_options.KeyManagement.RotationIntervalDays + _options.KeyManagement.RolloverPeriodDays),
            IsActive = true,
            Algorithm = "RS256"
        };
    }

    /// <summary>
    /// Removes expired keys from storage. Must be called while holding <see cref="_lock"/>.
    /// </summary>
    private List<SigningKey> CleanupExpiredKeysLocked()
    {
        var now = DateTime.UtcNow;
        var expiredKeys = _keys.Where(k => k.ExpiresAt <= now).ToList();

        foreach (var key in expiredKeys)
        {
            _keys.Remove(key);
            key.RsaKey?.Dispose();
        }

        return expiredKeys;
    }

    /// <summary>
    /// Raises a key lifecycle audit event through the existing IEventService pipeline.
    /// A scope is created because this service is a singleton while IEventService is scoped.
    /// </summary>
    private async Task AuditAsync(string action, string keyId, string message)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var eventService = scope.ServiceProvider.GetRequiredService<IEventService>();
            await eventService.RaiseAsync(new Event
            {
                Name = action,
                Category = EventCategory.Token,
                EventType = EventType.Information,
                Message = message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to raise key lifecycle audit event {Action} for key {KeyId}", action, keyId);
        }
    }
}
