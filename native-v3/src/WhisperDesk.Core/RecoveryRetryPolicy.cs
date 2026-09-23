namespace WhisperDesk.Core;

public enum RecoveryRetryChoice { Original, Cpu }

/// <summary>One explicit local recovery attempt; never mutates saved settings or the recovery descriptor.</summary>
public static class RecoveryRetryPolicy
{
    public static bool IsCpuEligible(RecoveryProviderIdentity identity) =>
        identity is { Kind: "NemoNative", RequestedDevice: >= 0 and <= 32 };

    /// <summary>Pin CPU only after matching the retained model/provider configuration. Provider identity is checked again after resolution.</summary>
    public static bool TryPinConfiguration(RecoveryProviderIdentity expected, RecorderConfiguration current,
        RecoveryRetryChoice choice, out RecorderConfiguration? pinned)
    {
        pinned = null;
        if (expected is null || current is null || current.RequestedDevice is < -1 or > 32 || !Enum.IsDefined(choice) ||
            (choice == RecoveryRetryChoice.Cpu && !IsCpuEligible(expected))) return false;
        var candidate = choice == RecoveryRetryChoice.Cpu ? current with { RequestedDevice = -1 } : current;
        if (!MatchesConfiguration(expected, candidate, expected.ProviderId, choice)) return false;
        pinned = candidate;
        return true;
    }

    public static bool MatchesResolved(RecoveryProviderIdentity expected, ResolvedRecoveryProvider? resolved,
        RecoveryRetryChoice choice)
    {
        if (expected is null || resolved?.Configuration is null || resolved.Provider is null ||
            !Enum.IsDefined(choice) || (choice == RecoveryRetryChoice.Cpu && !IsCpuEligible(expected))) return false;
        var capabilities = resolved.Provider.Capabilities;
        return capabilities.Destination == ProviderDestination.Local &&
            MatchesConfiguration(expected, resolved.Configuration, capabilities.Id, choice);
    }

    private static bool MatchesConfiguration(RecoveryProviderIdentity expected, RecorderConfiguration configuration,
        string providerId, RecoveryRetryChoice choice)
    {
        try
        {
            if (configuration.Validate() is not null) return false;
            var actual = RecoveryProviderIdentity.Create(configuration.Kind, providerId,
                configuration.Hash.ToLowerInvariant(), configuration.ExpectedBytes,
                configuration.RequestedDevice, configuration.RuntimeSelection);
            var target = choice == RecoveryRetryChoice.Cpu
                ? RecoveryProviderIdentity.Create(expected.Kind, expected.ProviderId, expected.ModelSha256,
                    expected.ExpectedModelBytes, -1, expected.RuntimeSelection)
                : expected;
            return actual == target;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }
}
