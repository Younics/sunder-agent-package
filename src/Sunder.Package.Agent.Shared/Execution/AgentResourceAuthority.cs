using Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using Sunder.Sdk.Logging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent;

internal static class AgentResourceAuthority
{
    // A generated client checks cancellation again after receiving the reply.
    // For grant issuance only, allow a short drain so a concurrent Stop cannot
    // discard handles already issued. Retirement and RPC deadlines still apply.
    // The caller must take ownership of the returned handles before checking Stop.
    internal static async ValueTask<T> AcquireAsync<T>(
        bool mayIssue, CancellationToken caller, Func<CancellationToken, ValueTask<T>> acquire)
    {
        caller.ThrowIfCancellationRequested();
        if (!mayIssue || !caller.CanBeCanceled)
            return await acquire(caller).ConfigureAwait(false);

        using var drain = new CancellationTokenSource();
        using var registration = caller.Register(() => drain.CancelAfter(TimeSpan.FromSeconds(2)));
        caller.ThrowIfCancellationRequested();
        try { return await acquire(drain.Token).ConfigureAwait(false); }
        catch (Exception error) when (caller.IsCancellationRequested && !AgentServiceExceptionPolicy.IsFatal(error))
        {
            caller.ThrowIfCancellationRequested();
            throw;
        }
    }

    // Temporary access belongs to the exact issuing activation. Drain cleanup
    // independently of the caller, without changing the outcome of its operation.
    internal static async ValueTask ReleaseAsync(
        ServiceReference<IExecutionTargetService> issuer,
        IReadOnlyList<string> capabilities,
        IPackageEventLogger? events,
        string? packageId = null)
    {
        if (capabilities.Count == 0 || issuer.RetirementToken.IsCancellationRequested) return;
        try
        {
            await issuer.Service.ReleaseResourceAuthorityAsync(capabilities, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SunderRpcException error) when (error.IsBindingRetired) { }
        catch (OperationCanceledException) when (issuer.RetirementToken.IsCancellationRequested) { }
        catch (Exception error) when (!AgentServiceExceptionPolicy.IsFatal(error))
        {
            if (events is null) return;
            // Target diagnostics may contain capability values. Never forward
            // the exception, its message, or the release request into a log.
            try
            {
                await events.WriteAsync(PackageLogLevel.Warning, "tool.authority.release_failed",
                    "The execution target did not confirm release of temporary resource access.",
                    packageId is null ? null : new Dictionary<string, object?> { ["package.id"] = packageId })
                    .ConfigureAwait(false);
            }
            catch (Exception loggingError) when (!AgentServiceExceptionPolicy.IsFatal(loggingError)) { }
        }
    }
}
