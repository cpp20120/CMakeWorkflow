namespace CMakeWorkflow.Tooling.Provisioning;

internal static class ProvisioningExecution
{
    internal static void ValidateAction(ProvisioningAction action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action.Operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.ExpectedInstance);
        if (action.Arguments.IsDefault || action.Inputs.IsDefault || action.Effects.IsDefaultOrEmpty ||
            action.ExclusiveResources.IsDefault || action.ExclusiveResources.Any(string.IsNullOrWhiteSpace) ||
            !Enum.IsDefined(action.Mechanism) || !Enum.IsDefined(action.Permission) ||
            !Enum.IsDefined(action.Recovery) ||
            (action.Mechanism is ProvisioningMechanism.PackageManager or ProvisioningMechanism.SystemInstaller &&
             (action.ExclusiveResources.IsEmpty || action.Recovery != ProvisioningRecovery.InspectOnly)))
        {
            throw new InvalidDataException("The provider planned an invalid installation action.");
        }
    }

    internal static async Task<ProvisioningObservation> InspectAsync(IProvisioningProvider provider,
        ProvisioningCandidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            return ValidateObservation(candidate, await provider.InspectAsync(candidate, cancellationToken));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(ProvisioningState.VerificationFailed, Diagnostic: error.Message);
        }
    }

    internal static async Task<ProvisioningObservation> ApplyAsync(IProvisioningProvider provider,
        ProvisioningCandidate candidate, ProvisioningAction action, CancellationToken cancellationToken)
    {
        if (!provider.Capabilities.HasFlag(ProvisioningCapabilities.Install) || provider.Id != candidate.Provider)
        {
            return new(ProvisioningState.Unsupported,
                Diagnostic: "The selected provider does not support installation.");
        }

        ValidateAction(action);
        cancellationToken.ThrowIfCancellationRequested();
        ProvisioningObservation applied;
        try
        {
            applied = await provider.ApplyAsync(candidate, action, cancellationToken);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ProvisioningState state = action.Recovery == ProvisioningRecovery.InspectOnly
                ? ProvisioningState.UnknownExternalOutcome
                : error is OperationCanceledException
                    ? ProvisioningState.Interrupted
                    : ProvisioningState.Failed;
            return new(state, Diagnostic: error.Message);
        }

        if (applied.State is not (ProvisioningState.Installed or ProvisioningState.AlreadySatisfied))
        {
            return applied;
        }

        ProvisioningObservation verified;
        try
        {
            verified = await provider.VerifyAsync(candidate, action, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new(ProvisioningState.Interrupted,
                Diagnostic: "Installation returned before verification could finish.");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(ProvisioningState.VerificationFailed, Diagnostic: error.Message);
        }

        return verified.Instance is not null &&
               verified.State is ProvisioningState.Installed or ProvisioningState.AlreadySatisfied
            ? ValidateObservation(candidate,
                verified with { State = applied.State, NativeExitCode = applied.NativeExitCode }, action)
            : new(ProvisioningState.VerificationFailed,
                Diagnostic: verified.Diagnostic ?? "The installed instance could not be verified.");
    }

    internal static ProvisioningObservation ValidateObservation(ProvisioningCandidate candidate,
        ProvisioningObservation observation, ProvisioningAction? action = null)
    {
        bool mismatch = observation.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed &&
                        (observation.Instance is not { } instance || instance.Component != candidate.Component ||
                         instance.Provider != candidate.Provider || string.IsNullOrWhiteSpace(instance.Version) ||
                         (candidate.VersionIsExact && !string.Equals(instance.Version, candidate.Version,
                             StringComparison.Ordinal)) ||
                         string.IsNullOrWhiteSpace(instance.InstanceId) || instance.Evidence.IsDefault ||
                         (action is not null && !string.Equals(instance.InstanceId, action.ExpectedInstance,
                             StringComparison.Ordinal)));
        return mismatch
            ? new(ProvisioningState.VerificationFailed,
                Diagnostic: "Provider evidence identifies a different or incomplete installation.")
            : observation;
    }
}