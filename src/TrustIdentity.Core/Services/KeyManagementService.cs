using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustIdentity.Abstractions.Configuration;
using TrustIdentity.Abstractions.Services;

namespace TrustIdentity.Core.Services;

/// <summary>
/// Automatic key management and rotation service.
/// When an <see cref="IDistributedCache"/> is configured (e.g. Redis/SQL Server in a
/// horizontally-scaled deployment), the signing key set is persisted there so every
/// instance shares the same active key and rotations are visible to all instances
/// immediately. Without one configured, keys are kept in-process only (single-instance use).
/// </summary>
public class KeyManagementService : IKeyManagementService
{
    private const string CacheKey = "trustidentity:keymanagement:signingkeys";
    private const string LockCacheKey = "trustidentity:keymanagement:signingkeys:lock";
    private static readonly TimeSpan LockLeaseDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LockSettleDelay = TimeSpan.FromMilliseconds(25);
    private const int LockMaxAttempts = 60;

    private readonly ILogger<KeyManagementService> _logger;
    private readonly TrustIdentityOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IDistributedCache? _cache;
    private readonly IServiceScopeFactory? _eventScopeFactory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<SigningKey> _localKeys = new();

    /// <summary>
    /// Initializes a new instance of KeyManagementService
    /// </summary>
    public KeyManagementService(
        ILogger<KeyManagementService> logger,
        TrustIdentityOptions options,
        TimeProvider? timeProvider = null,
        IDistributedCache? cache = null,
        IServiceScopeFactory? eventScopeFactory = null)
    {
        _logger = logger;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cache = cache;
        _eventScopeFactory = eventScopeFactory;

        // Initialize with a key if none exist. Runs on a pool thread so synchronous
        // construction doesn't deadlock a captured sync-context (e.g. ASP.NET Core request).
        Task.Run(async () => await EnsureInitializedAsync()).Wait();
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    private async Task EnsureInitializedAsync()
    {
        var keys = await LoadKeysAsync();
        if (keys.Any())
        {
            return;
        }

        var (_, events) = await MutateUnderLockAsync<object?>((ks, evts) =>
        {
            if (!ks.Any())
            {
                var key = GenerateNewKey();
                ks.Add(key);
                evts.Add(("KeyActivated", $"KeyLifecycleEvent: Action=Activated KeyId={key.KeyId} Reason=Initialized"));
            }
            return null;
        });

        await RaiseLifecycleEventsAsync(events);
    }

    /// <summary>
    /// Gets the current active signing key, rotating automatically if the active key's age
    /// has reached the configured rotation interval.
    /// </summary>
    public async Task<SigningKey> GetCurrentSigningKeyAsync()
    {
        await EnsureFreshAsync();
        var keys = await LoadKeysAsync();
        return keys.First(k => k.IsActive);
    }

    /// <summary>
    /// Gets all valid signing keys (for token validation). Also checks whether the
    /// configured rotation interval has elapsed, so validation-only and discovery
    /// traffic keep rotation moving forward even without new tokens being issued.
    /// </summary>
    public async Task<IEnumerable<SigningKey>> GetAllValidKeysAsync()
    {
        await EnsureFreshAsync();
        var keys = await LoadKeysAsync();
        return keys.Where(k => k.ExpiresAt > UtcNow).ToList();
    }

    /// <summary>
    /// Rotates the signing key
    /// </summary>
    public async Task RotateKeyAsync()
    {
        var (_, events) = await MutateUnderLockAsync((keys, evts) =>
        {
            RotateKeyInternal(keys, evts);
            return true;
        });

        await RaiseLifecycleEventsAsync(events);
    }

    /// <summary>
    /// Gets the JWKS (JSON Web Key Set) for discovery
    /// </summary>
    public async Task<string> GetJwksAsync()
    {
        await EnsureFreshAsync();
        var keys = await LoadKeysAsync();

        var validKeys = keys.Where(k => k.ExpiresAt > UtcNow).ToList();
        var jwksDocument = new
        {
            keys = validKeys.Select(k => new
            {
                kty = "RSA",
                use = "sig",
                kid = k.KeyId,
                alg = k.Algorithm,
                n = k.RsaKey != null ? Convert.ToBase64String(k.RsaKey.ExportParameters(false).Modulus!) : null,
                e = k.RsaKey != null ? Convert.ToBase64String(k.RsaKey.ExportParameters(false).Exponent!) : null
            }).ToArray()
        };

        return JsonSerializer.Serialize(jwksDocument);
    }

    /// <summary>
    /// Cheap, lock-free check of whether rotation or cleanup is due. Read-heavy callers
    /// (token validation, discovery, JWKS under normal conditions) take this fast path on
    /// every call instead of paying for the distributed lock below, which is only needed
    /// while an actual write (rotation/cleanup) is in flight.
    /// </summary>
    private async Task EnsureFreshAsync()
    {
        var keys = await LoadKeysAsync();
        var activeKey = keys.FirstOrDefault(k => k.IsActive);

        var rotationDue = activeKey == null ||
            UtcNow - activeKey.ActiveFrom >= TimeSpan.FromDays(_options.KeyManagement.KeyRotationIntervalDays);
        var cleanupDue = keys.Any(k => k.ExpiresAt <= UtcNow);

        if (!rotationDue && !cleanupDue)
        {
            return;
        }

        var (_, events) = await MutateUnderLockAsync((ks, evts) =>
        {
            EnsureRotationIfDue(ks, evts);
            CleanupExpiredKeys(ks, evts);
            return true;
        });

        await RaiseLifecycleEventsAsync(events);
    }

    /// <summary>
    /// Loads the latest key set, applies <paramref name="mutation"/> to it and persists the
    /// result, then returns the mutation's result together with any lifecycle events it
    /// recorded.
    /// </summary>
    /// <remarks>
    /// <see cref="IDistributedCache"/> exposes no atomic compare-and-swap primitive, so when a
    /// distributed cache is configured this acquires a short-lived lease-based lock (write a
    /// unique token, wait for it to settle, then verify it is still ours) before reading,
    /// mutating and writing the shared key set, and releases it afterwards. This guarantees
    /// only one instance mutates the shared state at a time, so a losing writer can never have
    /// its already-committed key silently overwritten by another instance's concurrent write.
    /// Without a distributed cache, the per-instance <see cref="_lock"/> alone already gives
    /// full mutual exclusion, since there is only one process to coordinate.
    /// </remarks>
    private async Task<(T Result, List<(string Name, string Message)> Events)> MutateUnderLockAsync<T>(
        Func<List<SigningKey>, List<(string Name, string Message)>, T> mutation)
    {
        await _lock.WaitAsync();
        try
        {
            string? lockToken = null;
            try
            {
                if (_cache != null)
                {
                    lockToken = await AcquireDistributedLockAsync();
                }

                var keys = await LoadKeysAsync();
                var events = new List<(string Name, string Message)>();
                var result = mutation(keys, events);
                await SaveKeysAsync(keys);
                return (result, events);
            }
            finally
            {
                if (lockToken != null)
                {
                    await ReleaseDistributedLockAsync(lockToken);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Acquires a lease-based distributed lock over the signing-key set: writes a unique
    /// token, waits <see cref="LockSettleDelay"/> for any concurrent acquirer's write to land,
    /// then re-reads the lock to confirm this token is still the one stored. If another
    /// instance's token won the race, retries with backoff. The lease has a short absolute
    /// expiration so a crashed holder can never block rotation indefinitely.
    /// </summary>
    private async Task<string> AcquireDistributedLockAsync()
    {
        var cache = _cache!;

        for (var attempt = 1; attempt <= LockMaxAttempts; attempt++)
        {
            var existingJson = await cache.GetStringAsync(LockCacheKey);
            if (!string.IsNullOrEmpty(existingJson))
            {
                var existingLock = JsonSerializer.Deserialize<LockDto>(existingJson);
                if (existingLock != null && existingLock.ExpiresAtUtc > DateTime.UtcNow)
                {
                    // Someone else currently holds a live lease.
                    await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 15) * attempt));
                    continue;
                }
            }

            var token = Guid.NewGuid().ToString("N");
            var lockDto = new LockDto { Token = token, ExpiresAtUtc = DateTime.UtcNow.Add(LockLeaseDuration) };
            await cache.SetStringAsync(LockCacheKey, JsonSerializer.Serialize(lockDto),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = LockLeaseDuration });

            await Task.Delay(LockSettleDelay);

            var verifyJson = await cache.GetStringAsync(LockCacheKey);
            var verifyLock = string.IsNullOrEmpty(verifyJson) ? null : JsonSerializer.Deserialize<LockDto>(verifyJson);
            if (verifyLock?.Token == token)
            {
                return token;
            }

            // Another instance's acquisition attempt overwrote ours before it settled: retry.
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 15) * attempt));
        }

        throw new InvalidOperationException(
            "Unable to acquire the signing-key management lock after repeated contention from other instances.");
    }

    private async Task ReleaseDistributedLockAsync(string token)
    {
        var cache = _cache!;
        var currentJson = await cache.GetStringAsync(LockCacheKey);
        var currentLock = string.IsNullOrEmpty(currentJson) ? null : JsonSerializer.Deserialize<LockDto>(currentJson);

        // Only clear the lock if it is still ours: if our lease already expired and another
        // instance has since acquired it, clearing it here would release their lock early.
        if (currentLock?.Token == token)
        {
            await cache.RemoveAsync(LockCacheKey);
        }
    }

    /// <summary>
    /// Activates an initial key if none is active, or rotates if the active key's age has
    /// reached the configured rotation interval. Must be called while holding the signing-key
    /// lock (see <see cref="MutateUnderLockAsync{T}"/>).
    /// </summary>
    private void EnsureRotationIfDue(List<SigningKey> keys, List<(string Name, string Message)> events)
    {
        var activeKey = keys.FirstOrDefault(k => k.IsActive);

        if (activeKey == null)
        {
            var newKey = GenerateNewKey();
            keys.Add(newKey);
            events.Add(("KeyActivated", $"KeyLifecycleEvent: Action=Activated KeyId={newKey.KeyId} Reason=NoActiveKeyFound"));
        }
        else if (UtcNow - activeKey.ActiveFrom >= TimeSpan.FromDays(_options.KeyManagement.KeyRotationIntervalDays))
        {
            RotateKeyInternal(keys, events);
        }
    }

    /// <summary>
    /// Deactivates the current active key (starting its rollover window) and activates a new key.
    /// Must be called while holding the signing-key lock (see <see cref="MutateUnderLockAsync{T}"/>).
    /// </summary>
    private SigningKey RotateKeyInternal(List<SigningKey> keys, List<(string Name, string Message)> events)
    {
        var currentKey = keys.FirstOrDefault(k => k.IsActive);
        if (currentKey != null)
        {
            currentKey.IsActive = false;
            // Previously issued tokens remain verifiable until the configured rollover period elapses.
            currentKey.ExpiresAt = UtcNow.AddDays(_options.KeyManagement.KeyRolloverPeriodDays);
            events.Add(("KeyDeactivated", $"KeyLifecycleEvent: Action=Deactivated KeyId={currentKey.KeyId} RolloverUntil={currentKey.ExpiresAt:O}"));
        }

        var newKey = GenerateNewKey();
        keys.Add(newKey);
        events.Add(("KeyActivated", $"KeyLifecycleEvent: Action=Activated KeyId={newKey.KeyId}"));

        CleanupExpiredKeys(keys, events);

        return newKey;
    }

    /// <summary>
    /// Generates a new signing key
    /// </summary>
    private SigningKey GenerateNewKey()
    {
        var rsa = RSA.Create(2048);
        var keyId = Guid.NewGuid().ToString("N");
        var now = UtcNow;

        return new SigningKey
        {
            KeyId = keyId,
            RsaKey = rsa,
            CreatedAt = now,
            ActiveFrom = now,
            ExpiresAt = now.AddDays(_options.KeyManagement.KeyRotationIntervalDays + _options.KeyManagement.KeyRolloverPeriodDays),
            IsActive = true,
            Algorithm = "RS256"
        };
    }

    /// <summary>
    /// Removes expired keys from storage. Must be called while holding the signing-key lock
    /// (see <see cref="MutateUnderLockAsync{T}"/>). Does not dispose the removed key's RSA
    /// instance: callers elsewhere (e.g. in-flight token validation holding a previously-fetched
    /// <see cref="SigningKey"/>) may still be using it, and disposing it here would risk an
    /// ObjectDisposedException mid-validation.
    /// </summary>
    private void CleanupExpiredKeys(List<SigningKey> keys, List<(string Name, string Message)> events)
    {
        var now = UtcNow;
        var expiredKeys = keys.Where(k => k.ExpiresAt <= now).ToList();

        foreach (var key in expiredKeys)
        {
            keys.Remove(key);
            events.Add(("KeyExpired", $"KeyLifecycleEvent: Action=Expired KeyId={key.KeyId} Removed"));
        }
    }

    /// <summary>
    /// Logs each lifecycle event and, when an <see cref="IServiceScopeFactory"/> is available,
    /// raises it through the codebase's scoped <see cref="IEventService"/> audit pipeline too.
    /// A short-lived scope is created per event rather than resolving the scoped service
    /// directly, since this service is registered as a singleton.
    /// </summary>
    private async Task RaiseLifecycleEventsAsync(List<(string Name, string Message)> events)
    {
        foreach (var (name, message) in events)
        {
            _logger.LogInformation("{Message}", message);

            if (_eventScopeFactory == null)
            {
                continue;
            }

            using var scope = _eventScopeFactory.CreateScope();
            var eventService = scope.ServiceProvider.GetService<IEventService>();
            if (eventService == null)
            {
                continue;
            }

            await eventService.RaiseAsync(new Event
            {
                Name = name,
                Category = EventCategory.Token,
                EventType = EventType.Information,
                Message = message
            });
        }
    }

    /// <summary>
    /// Reads the current key set from the distributed cache (shared across instances), or
    /// from the in-process fallback list when no <see cref="IDistributedCache"/> is configured.
    /// </summary>
    private async Task<List<SigningKey>> LoadKeysAsync()
    {
        if (_cache == null)
        {
            return _localKeys;
        }

        var json = await _cache.GetStringAsync(CacheKey);
        if (string.IsNullOrEmpty(json))
        {
            return new List<SigningKey>();
        }

        var dtos = JsonSerializer.Deserialize<List<SigningKeyDto>>(json) ?? new List<SigningKeyDto>();
        return dtos.Select(FromDto).ToList();
    }

    /// <summary>
    /// Persists the current key set to the distributed cache, or to the in-process fallback
    /// list when no <see cref="IDistributedCache"/> is configured. Must be called while
    /// holding the signing-key lock (see <see cref="MutateUnderLockAsync{T}"/>) whenever a
    /// distributed cache is configured.
    /// </summary>
    private async Task SaveKeysAsync(List<SigningKey> keys)
    {
        if (_cache == null)
        {
            _localKeys = keys;
            return;
        }

        var dtos = keys.Select(ToDto).ToList();
        var json = JsonSerializer.Serialize(dtos);

        // Retain the entry for as long as the longest-lived key it can contain remains valid.
        var ttl = TimeSpan.FromDays(_options.KeyManagement.KeyRotationIntervalDays + _options.KeyManagement.KeyRolloverPeriodDays + 1);
        await _cache.SetStringAsync(CacheKey, json, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl });
    }

    private static SigningKeyDto ToDto(SigningKey key) => new()
    {
        KeyId = key.KeyId,
        PrivateKeyBase64 = key.RsaKey != null ? Convert.ToBase64String(key.RsaKey.ExportPkcs8PrivateKey()) : null,
        CreatedAt = key.CreatedAt,
        ActiveFrom = key.ActiveFrom,
        ExpiresAt = key.ExpiresAt,
        IsActive = key.IsActive,
        Algorithm = key.Algorithm
    };

    private static SigningKey FromDto(SigningKeyDto dto)
    {
        RSA? rsa = null;
        if (!string.IsNullOrEmpty(dto.PrivateKeyBase64))
        {
            rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(dto.PrivateKeyBase64), out _);
        }

        return new SigningKey
        {
            KeyId = dto.KeyId,
            RsaKey = rsa,
            CreatedAt = dto.CreatedAt,
            ActiveFrom = dto.ActiveFrom,
            ExpiresAt = dto.ExpiresAt,
            IsActive = dto.IsActive,
            Algorithm = dto.Algorithm
        };
    }

    /// <summary>
    /// Serializable representation of a <see cref="SigningKey"/> for storage in a shared
    /// distributed cache, where the RSA key material can't be stored directly.
    /// </summary>
    private sealed class SigningKeyDto
    {
        public string KeyId { get; set; } = string.Empty;
        public string? PrivateKeyBase64 { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ActiveFrom { get; set; }
        public DateTime ExpiresAt { get; set; }
        public bool IsActive { get; set; }
        public string Algorithm { get; set; } = "RS256";
    }

    /// <summary>
    /// Lease record for the distributed lock: a unique token plus an absolute expiry so a
    /// crashed holder's lease is reclaimable instead of blocking rotation forever.
    /// </summary>
    private sealed class LockDto
    {
        public string Token { get; set; } = string.Empty;
        public DateTime ExpiresAtUtc { get; set; }
    }
}
