using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>
/// Agent service surface used by the setup wizard. Every write goes through
/// the agent (no direct config writes); the desktop AgentSession delegates to
/// the same gated methods used by the settings pages (viewer/pinned checks,
/// deadline-bounded RPCs, generic errors that never surface credentials).
/// </summary>
internal interface ISetupWizardSession
{
    bool IsPinned { get; }
    bool CanLogin { get; }
    Task<Wire.GetCloudProvidersResponse> ReadCloudProvidersAsync(CancellationToken token);
    Task<Wire.GetCloudProfilesResponse> ReadCloudProfilesAsync(CancellationToken token);
    Task<Wire.GetConfigResponse> ReadConfigAsync(CancellationToken token);
    Task<Wire.ListRuntimeModelsResponse> ReadRuntimeCatalogAsync(CancellationToken token);
    Task<Wire.UpdateRoutingAssignmentsResponse> UpdateRoutingAsync(Wire.RoutingAssignments assignments, CancellationToken token);
    Task<Wire.UpsertCloudProfileResponse> SaveCloudProfileAsync(Wire.CloudProfileInfo profile, bool createOnly, CancellationToken token);
    Task<bool> ActivateCloudProfileAsync(string name, CancellationToken token);
    Task<bool> SetProfileKeyAsync(string name, string key, CancellationToken token);
    Task<Wire.UpdateConfigResponse> UpdateConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token);
    Task<bool> EnrollDownloadAsync(string runtime, string modelId, CancellationToken token);
    Task<bool> RuntimeReadyAsync(string runtime, CancellationToken token);
    IAsyncEnumerable<LoginStep> LoginAsync(bool claude, string profile, bool setActive, CancellationToken token);
    Task<bool> SubmitLoginCodeAsync(string loginId, string code, CancellationToken token);
}

public sealed partial class AgentSession : ISetupWizardSession
{
    private async Task<T> WithDeadlineAsync<T>(Func<DateTime, CancellationToken, Task<T>> call, TimeSpan budget, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        return await call(DateTime.UtcNow.Add(budget), linked.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    async Task<Wire.GetCloudProvidersResponse> ISetupWizardSession.ReadCloudProvidersAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Cloud providers are unavailable in viewer mode.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            using var call = client.GetCloudProvidersAsync(new(), deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    async Task<Wire.GetCloudProfilesResponse> ISetupWizardSession.ReadCloudProfilesAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Cloud profiles are unavailable in viewer mode.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            using var call = client.GetCloudProfilesAsync(new(), deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    async Task<Wire.GetConfigResponse> ISetupWizardSession.ReadConfigAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Configuration is unavailable in viewer mode.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            using var call = client.GetConfigAsync(new(), deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    async Task<Wire.ListRuntimeModelsResponse> ISetupWizardSession.ReadRuntimeCatalogAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Runtime models are unavailable in viewer mode.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            using var call = client.ListRuntimeModelsAsync(new(), deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    async Task<Wire.UpdateRoutingAssignmentsResponse> ISetupWizardSession.UpdateRoutingAsync(Wire.RoutingAssignments assignments, CancellationToken token)
    {
        if (viewer || IsPinned) throw new InvalidOperationException("Routing updates are unavailable for this session.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            using var call = client.UpdateRoutingAssignmentsAsync(new() { Assignments = assignments }, deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    async Task<Wire.UpsertCloudProfileResponse> ISetupWizardSession.SaveCloudProfileAsync(Wire.CloudProfileInfo profile, bool createOnly, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Cloud profile updates are unavailable in viewer mode.");
        return await WithDeadlineAsync(async (deadline, ct) =>
        {
            var request = new Wire.UpsertCloudProfileRequest
            {
                Name = profile.Name,
                Flavor = profile.Flavor,
                Backend = profile.Backend,
                BaseUrl = profile.BaseUrl,
                Route = profile.Route,
                ModelChoices = profile.ModelChoices,
                Provider = profile.Provider,
                Region = profile.Region,
                AwsProfile = profile.AwsProfile,
                CreateOnly = createOnly,
            };
            using var call = client.UpsertCloudProfileAsync(request, deadline: deadline, cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
    }

    Task<bool> ISetupWizardSession.ActivateCloudProfileAsync(string name, CancellationToken token) =>
        ((ICloudActivation)this).ActivateAsync(name, token);

    async Task<bool> ISetupWizardSession.SetProfileKeyAsync(string name, string key, CancellationToken token)
    {
        await SetCloudProfileKeyAsync(name, key, token).ConfigureAwait(false);
        return true;
    }

    // Setup applies several writes in sequence and can switch runtimes. Refuse the first write on a
    // pinned host so that setup cannot stop with only some changes saved.
    Task<Wire.UpdateConfigResponse> ISetupWizardSession.UpdateConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token) =>
        IsPinned ? throw new InvalidOperationException("Setup changes are unavailable for this session.")
            : ((IGeneralConfigSession)this).UpdateGeneralConfigAsync(patch, token);

    Task<bool> ISetupWizardSession.EnrollDownloadAsync(string runtime, string modelId, CancellationToken token) =>
        ((IModelTransfer)this).TransferAsync(ModelAction.Download, new Wire.RuntimeModel { Runtime = runtime, Id = modelId }, token);

    Task<bool> ISetupWizardSession.RuntimeReadyAsync(string runtime, CancellationToken token) =>
        ((IRuntimeProbe)this).ReadyAsync(runtime, token);

    IAsyncEnumerable<LoginStep> ISetupWizardSession.LoginAsync(bool claude, string profile, bool setActive, CancellationToken token) =>
        ((ICloudLoginSession)this).LoginAsync(claude, profile, setActive, token);

    Task<bool> ISetupWizardSession.SubmitLoginCodeAsync(string loginId, string code, CancellationToken token) =>
        ((ICloudLoginSession)this).SubmitCodeAsync(loginId, code, token);

    bool ISetupWizardSession.IsPinned => pin != null;

    bool ISetupWizardSession.CanLogin => ((ICloudLoginSession)this).CanLogin;
}
