extern alias OpenAiApp;

using OpenAiSettingsViewModel = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiSettingsViewModel;
using Sunder.Package.Agent.Provider.TestSupport;
using Sunder.Package.Agent.TestSupport;
using OpenAiApp::Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Callbacks;
using Xunit;

namespace Sunder.Package.Agent.Provider.OpenAI.Tests;

using OpenAiAuthOperationResult = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiAuthOperationResult;
using Account = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiChatGptAccountOption;
using Display = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiSettingsDisplay;
using IManagementService = OpenAiApp::Sunder.Generated.Packages.Younics_Ai_Agent_Provider_Openai_Services.IManagementService;

public sealed class OpenAiSettingsViewModelTests
{
    [Fact]
    public async Task AuthMode_DefaultsToCodexConnectedAndPersistsSelection()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        using var viewModel = new OpenAiSettingsViewModel(
            context,
            new StubOwnerManagementClient(new OpenAiAuthOperationResult(false, false, null)));

        Assert.True(viewModel.IsSubscription);
        Assert.Equal("openai/gpt-5.6-luna", viewModel.SelectedUtilityModel?.ModelId);
        await viewModel.ChooseBillingCommand.ExecuteAsync(OpenAiAuthMode.ApiKey);
        Assert.Null(await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
        Assert.Contains("Save an API key", viewModel.BillingHint);
        viewModel.ApiKeySettings.EnteredCredential = "test-key";
        await viewModel.ApiKeySettings.SaveCredentialCommand.ExecuteAsync(null);

        Assert.Equal(OpenAiAuthMode.ApiKey, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
        Assert.Null(viewModel.BillingMessage);
    }

    [Fact]
    public async Task UnsuccessfulBillingSwitchPreservesTheBackgroundModelEdit()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        using var viewModel = new OpenAiSettingsViewModel(context,
            new StubOwnerManagementClient(new OpenAiAuthOperationResult(false, false, null)));
        await viewModel.InitializeAsync();

        var edit = viewModel.UtilityModels.First(option => option != viewModel.SelectedUtilityModel);
        viewModel.SelectedUtilityModel = edit;
        await viewModel.ChooseBillingCommand.ExecuteAsync(OpenAiAuthMode.CodexConnected);

        Assert.Contains("still uses your API key", viewModel.BillingHint);
        Assert.Equal(OpenAiAuthMode.ApiKey, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
        Assert.Equal(edit, viewModel.SelectedUtilityModel);
        Assert.Equal(edit.ModelId, await context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey));
    }

    [Fact]
    public async Task SavedAndCheckedStatus_DistinguishUnknownTransientAndSignInRequired()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        Account row = new("work", "Work", true, true, NeedsCheck: true);
        var saved = new OpenAiAuthOperationResult(true, true, null, ActiveClientId: row.ClientId, Accounts: [row]);
        var management = new StubOwnerManagementClient(saved);
        using var viewModel = new OpenAiSettingsViewModel(context, management);
        await new Display([row], row.ClientId, null, null).SaveAsync(context, default);
        await viewModel.InitializeAsync();
        Assert.Equal("Not checked", Assert.Single(viewModel.Accounts).Status);
        management.Check = _ => ValueTask.FromResult(saved with { ErrorMessage = "temporarily unavailable", IsConnected = false });
        await viewModel.RefreshStatusCommand.ExecuteAsync(null);
        Assert.Equal("Check unavailable", Assert.Single(viewModel.Accounts).Status);
        Assert.False(viewModel.Accounts[0].NeedsSignIn);
        Assert.Null(viewModel.ModelWarning);
        management.Check = _ => ValueTask.FromResult(saved with { Accounts = [row with { CanUsePlan = false, HasSession = false }] });
        await viewModel.RefreshStatusCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(viewModel.Accounts).NeedsSignIn);
        Assert.Empty(viewModel.EligibleAccounts);
    }

    [Fact]
    public async Task ConfirmedMissingUtilityModelKeepsTheSavedChoiceAndAnUnavailableCheckDoesNotReportItMissing()
    {
        var context = new ProviderTestPackageContext("younics.ai.agent.provider.openai");
        const string chosen = "openai/gpt-6-luna";
        Account account = new("work", "Work", true, true);
        var status = new OpenAiAuthOperationResult(true, true, null, ActiveClientId: account.ClientId, Accounts: [account]);
        var management = new StubOwnerManagementClient(status);
        using var model = new OpenAiSettingsViewModel(context, management);
        await model.InitializeAsync();
        Assert.Null(model.ModelWarning);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<OpenAiAuthOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        management.Check = _ => { started.SetResult(); return new(release.Task); };
        var check = model.RefreshStatusCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        model.SelectedUtilityModel = model.UtilityModels.Single(m => m.ModelId == chosen);
        release.SetResult(status with { PlanModels = [new("openai/gpt-5.6-luna", "GPT-5.6 Luna")] });
        await check;
        Assert.NotNull(model.ModelWarning);
        Assert.Equal(chosen, model.SelectedUtilityModel?.ModelId);
        management.Check = _ => ValueTask.FromResult(status with { ErrorMessage = "Check unavailable" });
        await model.RefreshStatusCommand.ExecuteAsync(null);
        Assert.Null(model.ModelWarning);
        Assert.Equal(chosen, await context.Settings.GetStoredValueAsync(OpenAiProviderConfiguration.UtilityModelKey));
    }

    [Fact]
    public async Task Authorize_IsGatedByModeCallbackAvailabilityAndActiveOperation()
    {
        var unavailableCallbacks = new FakePackageCallbackClient { IsAvailable = false };
        var unavailableContext = Context(unavailableCallbacks);
        using var unavailable = CreateViewModel(unavailableContext, unavailableCallbacks);

        Assert.False(unavailable.CanAuthorize);
        Assert.False(unavailable.AuthorizeCommand.CanExecute(null));
        Assert.False(unavailable.AddAccountCommand.CanExecute(null));
        unavailable.AddAccountCommand.Execute(null);
        Assert.False(unavailable.IsAdding);
        Assert.Equal(0, unavailableCallbacks.StartCount);

        var callbacks = new FakePackageCallbackClient();
        var context = Context(callbacks);
        using var apiKeyMode = CreateViewModel(context, callbacks);
        await apiKeyMode.ChooseBillingCommand.ExecuteAsync(OpenAiAuthMode.ApiKey);

        Assert.False(apiKeyMode.CanAuthorize);
        Assert.False(apiKeyMode.AuthorizeCommand.CanExecute(null));
    }

    [Fact]
    public async Task AddingAnAccountSendsItsAppNameAndPreservesApiKeyBillingUntilExplicitSelection()
    {
        var callbacks = new FakePackageCallbackClient();
        var context = Context(callbacks);
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        string? modeAtStart = null;
        callbacks.StartOperation = async cancellationToken =>
        {
            modeAtStart = await context.Settings.GetStoredValueAsync(
                OpenAiAuthMode.ConfigurationKey,
                cancellationToken);
            return CallbackStatus(PackageCallbackSessionState.Pending);
        };
        callbacks.Enqueue(CallbackStatus(PackageCallbackSessionState.Completed));
        var added = new Account("new", "Work", true, true);
        var management = new StubOwnerManagementClient(new(false, false, null, Accounts: [added]));
        using var viewModel = CreateViewModel(context, callbacks, management);
        await viewModel.InitializeAsync();
        await viewModel.ChooseBillingCommand.ExecuteAsync(OpenAiAuthMode.CodexConnected);
        viewModel.AddAccountCommand.Execute(null);
        viewModel.AppName = " My workstation ";
        await viewModel.AuthorizeCommand.ExecuteAsync(null);

        Assert.Equal(OpenAiAuthMode.ApiKey, modeAtStart);
        Assert.Equal(OpenAiAuthMode.ApiKey, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
        Assert.Equal("127.0.0.1", callbacks.StartedParameters!["sunder.callbackHost"]);
        Assert.Equal("My workstation", callbacks.StartedParameters["agentName"]);
        Assert.False(callbacks.StartedParameters.ContainsKey("clientId"));
        Assert.Equal(PackageCallbackHandlerIds.Authentication, callbacks.StartedHandlerId);
        Assert.Equal(1, callbacks.OpenCount);
        Assert.Null(viewModel.SelectedAccount);
        viewModel.SelectedAccount = Assert.Single(viewModel.EligibleAccounts);
        Assert.Equal(added, viewModel.SelectedAccount);
        Assert.Equal(OpenAiAuthMode.CodexConnected, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
    }

    [Fact]
    public async Task Authorize_SuppressesDuplicateStartsWhileOperationIsActive()
    {
        var callbacks = new FakePackageCallbackClient();
        var context = Context(callbacks);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        callbacks.StartOperation = async cancellationToken =>
        {
            started.TrySetResult();
            // Direct ExecuteAsync cancels the previous token even if CanExecute is false.
            // Hold the first start open until we have exercised the busy guard.
            await release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return CallbackStatus(PackageCallbackSessionState.Completed);
        };
        using var viewModel = CreateViewModel(
            context,
            callbacks,
            new StubOwnerManagementClient(new OpenAiAuthOperationResult(true, true, DateTimeOffset.UtcNow.AddHours(1))));

        var command = viewModel.AuthorizeCommand;
        Assert.True(command.CanExecute(null));
        var first = command.ExecuteAsync(null);
        var duplicate = Task.CompletedTask;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(command.CanExecute(null));
            Assert.False(command.CanExecute(new Account("target", "Target")));
            Assert.True(viewModel.AuthorizeCancelCommand.CanExecute(null));

            duplicate = command.ExecuteAsync(null);
            Assert.False(first.IsCompleted);
            Assert.False(viewModel.CanAuthorize);
            Assert.Equal(1, callbacks.StartCount);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(1, callbacks.StartCount);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task Authorize_AllowsReauthorizationAfterCompletion()
    {
        var callbacks = new FakePackageCallbackClient
        {
            StartOperation = _ => ValueTask.FromResult(CallbackStatus(PackageCallbackSessionState.Pending)),
        };
        callbacks.Enqueue(
            CallbackStatus(PackageCallbackSessionState.Completed),
            CallbackStatus(PackageCallbackSessionState.Completed));
        var context = Context(callbacks);
        using var viewModel = CreateViewModel(
            context,
            callbacks,
            new StubOwnerManagementClient(new OpenAiAuthOperationResult(true, true, DateTimeOffset.UtcNow.AddHours(1))));

        await viewModel.AuthorizeCommand.ExecuteAsync(null);
        Assert.True(viewModel.AuthorizeCommand.CanExecute(null));
        Assert.Equal("Continue to ChatGPT", viewModel.AuthorizationButtonLabel);
        await viewModel.AuthorizeCommand.ExecuteAsync(new Account("target", "Target"));
        Assert.Equal("target", callbacks.StartedParameters!["clientId"]);
        Assert.False(callbacks.StartedParameters.ContainsKey("agentName"));

        Assert.Equal(2, callbacks.StartCount);
        Assert.Equal(2, callbacks.OpenCount);
    }

    [Fact]
    public async Task Authorize_PresentsActionableCallbackFailure()
    {
        var callbacks = new FakePackageCallbackClient();
        callbacks.Enqueue(
            CallbackStatus(PackageCallbackSessionState.Pending),
            CallbackStatus(PackageCallbackSessionState.Failed, "OpenAI denied the request."));
        var context = Context(callbacks);
        await context.Settings.SetValueAsync(OpenAiAuthMode.ConfigurationKey, OpenAiAuthMode.ApiKey);
        using var viewModel = CreateViewModel(context, callbacks);

        await viewModel.AuthorizeCommand.ExecuteAsync(null);

        Assert.Contains("OpenAI denied", viewModel.BillingMessage, StringComparison.Ordinal);
        Assert.Equal(OpenAiAuthMode.ApiKey, await context.Settings.GetStoredValueAsync(OpenAiAuthMode.ConfigurationKey));
    }

    [Fact]
    public async Task Dispose_CancelsOwnedAuthorizationPolling()
    {
        var callbacks = new FakePackageCallbackClient();
        callbacks.Enqueue(CallbackStatus(PackageCallbackSessionState.Pending));
        var context = Context(callbacks);
        var delayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new PackageCallbackFlowRunner(
            callbacks,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(50),
            async (_, cancellationToken) =>
            {
                delayStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult();
                    throw;
                }
            });
        var viewModel = CreateViewModel(context, callbacks, callbackFlow: runner);

        var authorization = viewModel.AuthorizeCommand.ExecuteAsync(null);
        await delayStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.Dispose();
        await authorization;

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, callbacks.StartCount);
        Assert.Equal(1, callbacks.OpenCount);
    }

    [Fact]
    public async Task ExpectedFailure_ReconciliationPublishesBoundStateThroughDispatcher()
    {
        var callbacks = new FakePackageCallbackClient();
        var context = Context(callbacks);
        Account account = new("home", "Home", true, true);
        var management = new StubOwnerManagementClient(new(true, true, null, ActiveClientId: "home", Accounts: [account]))
        {
            Check = _ => ValueTask.FromException<OpenAiAuthOperationResult>(new IOException("asynchronous failure")),
        };
        var dispatcher = new TrackingPresentationDispatcher();
        using var viewModel = new OpenAiSettingsViewModel(
            context,
            management,
            new PackageCallbackFlowRunner(callbacks),
            PresentationOperationObserver.CreateUnreported("OpenAI settings test"),
            dispatcher);
        var offDispatcherNotifications = 0;
        viewModel.PropertyChanged += (_, _) =>
        {
            if (!dispatcher.IsDispatching)
            {
                Interlocked.Increment(ref offDispatcherNotifications);
            }
        };

        await viewModel.RefreshStatusCommand.ExecuteAsync(null);

        Assert.True(management.InvocationCount > 0);
        Assert.Equal(0, Volatile.Read(ref offDispatcherNotifications));
        Assert.Equal("Check unavailable", Assert.Single(viewModel.Accounts).Status);
    }

    [Fact]
    public async Task SlowDiscoveryCannotReplaceNewPayerModelOrAppNameDraft()
    {
        var context = Context(new FakePackageCallbackClient());
        Account first = new("first", "Work", true, true), second = new("second", "Home", true, true);
        var saved = new OpenAiAuthOperationResult(true, true, null, ActiveClientId: first.ClientId, Accounts: [first, second]);
        var management = new StubOwnerManagementClient(saved);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<OpenAiAuthOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        management.Check = _ => { started.TrySetResult(); return new(release.Task); };
        using var viewModel = new OpenAiSettingsViewModel(context, management);
        await viewModel.InitializeAsync();
        var refresh = viewModel.RefreshStatusCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(viewModel.IsBusy);
        viewModel.AddAccountCommand.Execute(null);
        viewModel.AppName = "Draft in progress";
        viewModel.SelectedUtilityModel = viewModel.UtilityModels.Single(m => m.ModelId == "openai/gpt-6-luna");
        management.Check = _ => ValueTask.FromResult(management.Saved);
        viewModel.SelectedAccount = second;
        release.SetResult(saved with { PlanModels = [] });
        await refresh;

        Assert.Equal(second, viewModel.SelectedAccount);
        Assert.Equal("openai/gpt-6-luna", viewModel.SelectedUtilityModel?.ModelId);
        Assert.Null(viewModel.ModelWarning);
        Assert.True(viewModel.IsAdding);
        Assert.Equal("Draft in progress", viewModel.AppName);
        using var reopened = new OpenAiSettingsViewModel(context, management);
        await reopened.InitializeAsync();
        Assert.Equal(second, reopened.SelectedAccount);
        Assert.Equal(viewModel.SelectedUtilityModel, reopened.SelectedUtilityModel);
        Assert.DoesNotContain("Draft in progress", await context.Storage.State.GetValueAsync(Display.Key));
    }

    private static ProviderTestPackageContext Context(FakePackageCallbackClient callbacks)
        => new("younics.ai.agent.provider.openai", callbacks: callbacks);

    private static OpenAiSettingsViewModel CreateViewModel(
        ProviderTestPackageContext context,
        FakePackageCallbackClient callbacks,
        StubOwnerManagementClient? management = null,
        PackageCallbackFlowRunner? callbackFlow = null)
    {
        management ??= new StubOwnerManagementClient(new OpenAiAuthOperationResult(false, false, null));
        callbackFlow ??= new PackageCallbackFlowRunner(
            callbacks,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(10),
            (_, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        return new OpenAiSettingsViewModel(
            context,
            management,
            callbackFlow,
            PresentationOperationObserver.CreateUnreported("OpenAI settings test"));
    }

    private static PackageCallbackSessionStatus CallbackStatus(
        PackageCallbackSessionState state,
        string message = "Continue in browser.")
        => new(
            "younics.ai.agent.provider.openai",
            PackageCallbackHandlerIds.Authentication,
            "openai-session",
            state,
            message,
            new Uri("https://auth.openai.example/authorize"),
            DateTimeOffset.UtcNow.AddMinutes(5));

    private sealed class StubOwnerManagementClient(OpenAiAuthOperationResult response) : IManagementService
    {
        private bool _hasCredential;
        public OpenAiAuthOperationResult Saved { get; private set; } = response;
        public Func<CancellationToken, ValueTask<OpenAiAuthOperationResult>>? Check { get; set; }

        public int InvocationCount { get; private set; }

        public ValueTask<OpenAiAuthOperationResult> GetAuthStatusAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return Check?.Invoke(cancellationToken) ?? ValueTask.FromResult(Saved);
        }

        public ValueTask<OpenAiAuthOperationResult> GetSavedAuthStatusAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Saved);

        public ValueTask<OpenAiAuthOperationResult> SelectAccountAsync(string clientId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Saved = Saved with { ActiveClientId = clientId, IsConnected = true });

        public ValueTask<OpenAiAuthOperationResult> RenameAccountAsync(string clientId, string nickname, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<OpenAiAuthOperationResult> DisconnectAuthAsync(
            string? clientId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(new OpenAiAuthOperationResult(false, false, null));
        }

        public ValueTask<bool> GetCredentialStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(_hasCredential);
        }

        public ValueTask<bool> SetCredentialAsync(
            string credential,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            _hasCredential = true;
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> ClearCredentialAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            _hasCredential = false;
            return ValueTask.FromResult(false);
        }
    }

    private sealed class TrackingPresentationDispatcher : IPresentationDispatcher
    {
        private readonly AsyncLocal<int> _dispatchDepth = new();

        public bool IsDispatching => _dispatchDepth.Value > 0;

        public bool CheckAccess() => IsDispatching;

        public Task InvokeAsync(Action action)
        {
            _dispatchDepth.Value++;
            try
            {
                action();
                return Task.CompletedTask;
            }
            finally
            {
                _dispatchDepth.Value--;
            }
        }
    }
}
