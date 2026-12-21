using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

/// <summary>What a confirmation token is bound to: the exact request and the caller's session.</summary>
internal sealed record ApiConfirmationBinding(string Method, string Path, string BodyHash, string Session) {
    internal static ApiConfirmationBinding For(string method, string endpoint, JsonNode? body, string? session) {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(endpoint);
        var parts = endpoint.Split('?', 2);
        var path = ApiCatalogBuilder.NormalizePath(parts[0]).ToLowerInvariant();
        var query = parts.Length > 1
            ? string.Join('&', parts[1].Split('&', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal))
            : "";
        var bodyHash = body is null ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        return new(method.ToUpperInvariant(), query.Length == 0 ? path : path + "?" + query, bodyHash, session ?? "");
    }

    internal byte[] Digest() =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
            new[] { Method, Path, BodyHash, Session }.Select(p => p.Length.ToString(CultureInfo.InvariantCulture) + ":" + p))));
}

internal enum ApiConfirmationResult {
    Valid,
    Malformed,
    Expired,
    Mismatch,
    Replayed
}

/// <summary>Records redeemed token nonces so each token runs at most once.</summary>
internal interface IApiConfirmationReplayStore {
    Task<bool> TryConsumeAsync(string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken);
}

internal sealed class MemoryApiConfirmationReplayStore(TimeProvider clock) : IApiConfirmationReplayStore {
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    public Task<bool> TryConsumeAsync(string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        foreach (var expired in _used.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) {
            _used.TryRemove(expired, out _);
        }
        return Task.FromResult(_used.TryAdd(nonce, expiresAt));
    }
}

/// <summary>Shares redeemed nonces across replicas so a token can't run once per replica.</summary>
internal sealed class RedisApiConfirmationReplayStore(IConnectionMultiplexer redis, TimeProvider clock) : IApiConfirmationReplayStore {
    private const string KeyPrefix = "halopsa-mcp:api-confirm:";

    public async Task<bool> TryConsumeAsync(string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken) {
        var ttl = expiresAt - clock.GetUtcNow();
        if (ttl <= TimeSpan.Zero) {
            return false;
        }
        return await redis.GetDatabase().StringSetAsync(KeyPrefix + nonce, "1", ttl, When.NotExists).ConfigureAwait(false);
    }
}

/// <summary>
/// Short-lived, single-use tokens for two-step writes. The payload is protected with DataProtection, so any
/// replica sharing the key ring can verify it; nothing is stored until a token is redeemed.
/// </summary>
internal sealed class ApiConfirmationTokens {
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const string Purpose = "HaloPsaMcp.RawApi.Confirmation.v1";

    private readonly IDataProtector _protector;
    private readonly IApiConfirmationReplayStore _replay;
    private readonly TimeProvider _clock;

    internal ApiConfirmationTokens(IDataProtectionProvider dataProtection, IApiConfirmationReplayStore replay, TimeProvider clock) {
        ArgumentNullException.ThrowIfNull(dataProtection);
        _protector = dataProtection.CreateProtector(Purpose);
        _replay = replay;
        _clock = clock;
    }

    internal (string Token, DateTimeOffset ExpiresAt) Issue(ApiConfirmationBinding binding) {
        ArgumentNullException.ThrowIfNull(binding);
        var expiresAt = _clock.GetUtcNow().Add(Lifetime);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new TokenPayload {
            Nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            ExpiresAt = expiresAt.ToUnixTimeMilliseconds(),
            Binding = Convert.ToHexStringLower(binding.Digest())
        });
        return (Base64Url.EncodeToString(_protector.Protect(payload)), expiresAt);
    }

    internal async Task<ApiConfirmationResult> RedeemAsync(string token, ApiConfirmationBinding binding, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(binding);
        if (Read(token) is not { } payload) {
            return ApiConfirmationResult.Malformed;
        }
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(payload.ExpiresAt);
        if (_clock.GetUtcNow() >= expiresAt) {
            return ApiConfirmationResult.Expired;
        }
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(payload.Binding),
                Encoding.ASCII.GetBytes(Convert.ToHexStringLower(binding.Digest())))) {
            return ApiConfirmationResult.Mismatch;
        }
        return await _replay.TryConsumeAsync(payload.Nonce, expiresAt, cancellationToken).ConfigureAwait(false)
            ? ApiConfirmationResult.Valid
            : ApiConfirmationResult.Replayed;
    }

    private TokenPayload? Read(string token) {
        if (string.IsNullOrWhiteSpace(token)) {
            return null;
        }
        try {
            var payload = JsonSerializer.Deserialize<TokenPayload>(_protector.Unprotect(Base64Url.DecodeFromChars(token.Trim())));
            return payload is { Nonce.Length: > 0, Binding.Length: > 0 } ? payload : null;
        } catch (FormatException) {
            return null;
        } catch (CryptographicException) {
            return null;
        } catch (JsonException) {
            return null;
        }
    }

    private sealed class TokenPayload {
        public string Nonce { get; init; } = "";
        public long ExpiresAt { get; init; }
        public string Binding { get; init; } = "";
    }
}

internal enum ApiConfirmationState {
    Approved,
    Pending,
    Rejected
}

internal sealed record ApiConfirmationOutcome(ApiConfirmationState State, string? Token = null, DateTimeOffset? ExpiresAt = null, string? Reason = null);

/// <summary>A write the policy says needs confirmation, with what the caller sent to confirm it.</summary>
internal sealed record ApiPendingWrite(
    ApiOperation Operation, ApiRiskTier Tier, ApiConfirmationBinding Binding, bool? Confirm, string? ConfirmationToken);

/// <summary>Decides whether a write that needs confirmation may run now.</summary>
internal interface IApiWriteConfirmer {
    Task<ApiConfirmationOutcome> ConfirmAsync(ApiPendingWrite write, CancellationToken cancellationToken);
}

/// <summary>Two-step confirmation: the first call gets a dry run and a token, the repeated call with the token runs.</summary>
internal sealed class TokenApiWriteConfirmer(ApiConfirmationTokens tokens) : IApiWriteConfirmer {
    public Task<ApiConfirmationOutcome> ConfirmAsync(ApiPendingWrite write, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(write);
        return ConfirmAsync(write.Binding, write.Confirm, write.ConfirmationToken, cancellationToken);
    }

    internal async Task<ApiConfirmationOutcome> ConfirmAsync(
        ApiConfirmationBinding binding, bool? confirm, string? confirmationToken, CancellationToken cancellationToken) {
        if (confirm == false || string.IsNullOrWhiteSpace(confirmationToken)) {
            var (token, expiresAt) = tokens.Issue(binding);
            return new(ApiConfirmationState.Pending, token, expiresAt);
        }
        if (confirm != true) {
            return new(ApiConfirmationState.Rejected, Reason: "confirmation_token was given without confirm=true; set confirm=true to execute");
        }
        return await tokens.RedeemAsync(confirmationToken, binding, cancellationToken).ConfigureAwait(false) switch {
            ApiConfirmationResult.Valid => new(ApiConfirmationState.Approved),
            ApiConfirmationResult.Expired => Rejected("the confirmation token has expired"),
            ApiConfirmationResult.Mismatch => Rejected(
                "the confirmation token was issued for a different request or session (method, path, body and session must match the dry run)"),
            ApiConfirmationResult.Replayed => Rejected("the confirmation token has already been used"),
            _ => Rejected("the confirmation token is invalid")
        };
    }

    private static ApiConfirmationOutcome Rejected(string reason) =>
        new(ApiConfirmationState.Rejected, Reason: reason + "; call again without it to get a new dry run and token");
}
