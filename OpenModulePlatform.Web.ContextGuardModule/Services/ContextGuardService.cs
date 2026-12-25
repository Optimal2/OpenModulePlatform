using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Web.ContextGuardModule.Models;
using OpenModulePlatform.Web.ContextGuardModule.Options;
using OpenModulePlatform.Web.ContextGuardModule.Stores;

namespace OpenModulePlatform.Web.ContextGuardModule.Services;

public sealed class ContextGuardService(
    IHandoffStore handoffStore,
    IContextStore contextStore,
    IOptionsMonitor<ContextGuardOptions> options,
    ILogger<ContextGuardService> logger)
{
    /// <summary>
    /// Name of the form field that carries the caller-presented end secret.
    /// It is read from the raw form fields so it never has to be allow-listed
    /// for target delivery, and its value is never logged.
    /// </summary>
    public const string EndSecretFieldName = "endSecret";

    public ContextGuardOptions OptionsSnapshot => options.CurrentValue;

    public static EndRequestStatus CheckEndAllowed(
        ContextGuardProfileOptions profile,
        string correlationValue,
        string? presentedSecret)
    {
        if (!profile.EndEnabled)
        {
            return EndRequestStatus.EndDisabled;
        }

        if (correlationValue.Length < profile.MinCorrelationLength)
        {
            return EndRequestStatus.CorrelationTooShort;
        }

        if (!string.IsNullOrEmpty(profile.EndSecret))
        {
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(profile.EndSecret));
            var presented = SHA256.HashData(Encoding.UTF8.GetBytes(presentedSecret ?? string.Empty));
            if (!CryptographicOperations.FixedTimeEquals(expected, presented))
            {
                return EndRequestStatus.InvalidSecret;
            }
        }

        return EndRequestStatus.Allowed;
    }

    public HandoffCreateResult Receive(
        string profileKey,
        IReadOnlyList<ContextGuardField> allowedFields,
        int droppedFieldCount)
    {
        var profile = GetProfile(profileKey);
        var correlation = GetCorrelation(profile, allowedFields);
        var result = handoffStore.Create(
            profileKey,
            HashCorrelation(profileKey, correlation),
            allowedFields,
            droppedFieldCount,
            TimeSpan.FromSeconds(options.CurrentValue.HandoffTtlSeconds),
            options.CurrentValue.MaxPendingHandoffs,
            options.CurrentValue.MaxHandoffTombstones);

        if (result.Status == HandoffCreateStatus.CapacityExceeded)
        {
            logger.LogWarning(
                "Context Guard rejected hand-off because the pending store is full. ProfileKey={ProfileKey}, DroppedFieldCount={DroppedFieldCount}",
                GetLogSafeProfileKey(profileKey),
                droppedFieldCount);
        }
        else
        {
            logger.LogInformation(
                "Context Guard accepted hand-off. ProfileKey={ProfileKey}, FieldCount={FieldCount}, DroppedFieldCount={DroppedFieldCount}",
                GetLogSafeProfileKey(profileKey),
                allowedFields.Count,
                droppedFieldCount);
        }

        return result;
    }

    public RedeemResult Redeem(string key, int userId, string clientId)
    {
        var redemption = handoffStore.Redeem(key, options.CurrentValue.MaxHandoffTombstones);
        if (redemption.Status != HandoffRedemptionStatus.Success || redemption.Payload is null)
        {
            logger.LogInformation(
                "Context Guard hand-off redemption failed. OmpUserId={OmpUserId}, Outcome={Outcome}",
                userId,
                redemption.Status);
            return new RedeemResult(redemption.Status, null);
        }

        var current = options.CurrentValue;
        var payload = redemption.Payload;
        var context = contextStore.Create(
            userId,
            clientId,
            payload.ProfileKey,
            payload.CorrelationHash,
            current.Scope,
            TimeSpan.FromSeconds(current.HeartbeatTimeoutSeconds));
        logger.LogInformation(
            "Context Guard redeemed hand-off and created context. ProfileKey={ProfileKey}, ContextId={ContextId}, OmpUserId={OmpUserId}, FieldCount={FieldCount}",
            payload.ProfileKey,
            context.ContextId,
            userId,
            payload.Fields.Count);
        return new RedeemResult(HandoffRedemptionStatus.Success, new RedeemedContext(context, payload.Fields));
    }

    public ContextStateResult Heartbeat(Guid contextId, int userId)
    {
        var result = contextStore.Heartbeat(
            contextId,
            userId,
            TimeSpan.FromSeconds(options.CurrentValue.HeartbeatTimeoutSeconds));
        if (result.State != ContextLifecycle.Current)
        {
            logger.LogInformation(
                "Context Guard heartbeat refused. ContextId={ContextId}, OmpUserId={OmpUserId}, Outcome={Outcome}",
                contextId,
                userId,
                result.State);
        }

        return result;
    }

    public ContextStateResult GetState(Guid contextId, int userId)
        => contextStore.GetState(
            contextId,
            userId,
            TimeSpan.FromSeconds(options.CurrentValue.HeartbeatTimeoutSeconds));

    public void LogInvalidEndSecret(string profileKey)
    {
        // The presented and configured secrets are never logged; only the outcome is.
        logger.LogWarning(
            "Context Guard refused an end call with an invalid secret. ProfileKey={ProfileKey}",
            GetLogSafeProfileKey(profileKey));
    }

    public int End(string profileKey, string correlationValue)
    {
        var hash = HashCorrelation(profileKey, correlationValue);
        var pendingCount = handoffStore.EndByCorrelation(profileKey, hash, options.CurrentValue.MaxHandoffTombstones);
        var contextCount = contextStore.EndByCorrelation(profileKey, hash);
        logger.LogInformation(
            "Context Guard processed end call. ProfileKey={ProfileKey}, PendingEndedCount={PendingEndedCount}, ContextEndedCount={ContextEndedCount}",
            GetLogSafeProfileKey(profileKey),
            pendingCount,
            contextCount);
        return pendingCount + contextCount;
    }

    public ContextGuardProfileOptions GetProfile(string profileKey)
        => options.CurrentValue.Profiles[profileKey];

    public bool TryGetProfile(string profileKey, out ContextGuardProfileOptions? profile)
    {
        var found = options.CurrentValue.Profiles.TryGetValue(profileKey, out var configured);
        if (!found)
        {
            var logProfileKey = GetLogSafeProfileKey(profileKey);
            logger.LogWarning(
                "Context Guard rejected an unknown profile. ProfileKey={ProfileKey}, ProfileKeyLength={ProfileKeyLength}",
                logProfileKey,
                profileKey.Length);
        }

        profile = configured;
        return found;
    }

    public static string GetCorrelation(
        ContextGuardProfileOptions profile,
        IReadOnlyList<ContextGuardField> fields)
        => fields.LastOrDefault(field => string.Equals(
            field.Name,
            profile.CorrelationFieldName,
            StringComparison.Ordinal))?.Value ?? string.Empty;

    private static string GetLogSafeProfileKey(string profileKey)
    {
        // Keep explicit replacements for CodeQL even though validation already rejects line breaks.
        return ContextGuardOptionsValidator.IsValidProfileKey(profileKey)
            ? profileKey.Replace("\r", string.Empty).Replace("\n", string.Empty)
            : "<invalid>";
    }

    // Profile keys are case-insensitive everywhere else, so their casing must not affect the hash.
    private static string HashCorrelation(string profileKey, string correlationValue)
        => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(profileKey.ToUpperInvariant() + "\n" + correlationValue)));
}

public sealed record RedeemedContext(GuardContext Context, IReadOnlyList<ContextGuardField> Fields);

public sealed record RedeemResult(HandoffRedemptionStatus Status, RedeemedContext? Redeemed);

public enum EndRequestStatus
{
    Allowed,
    EndDisabled,
    CorrelationTooShort,
    InvalidSecret
}
