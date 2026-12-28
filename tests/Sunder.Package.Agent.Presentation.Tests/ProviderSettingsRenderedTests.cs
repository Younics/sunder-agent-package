extern alias AgentApp;
extern alias AnthropicApp;
extern alias BuilderApp;
extern alias DockerApp;
extern alias GeminiApp;
extern alias LMStudioApp;
extern alias OpenAiApp;

using System.Text.Json.Serialization;
using System.Text.Json;
using AgentApp::Sunder.Package.Agent.PackageViews;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BuilderApp::Sunder.Package.Agent.Builder;
using DockerApp::Sunder.Package.Agent.Execution.Docker;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAiApp::Sunder.Package.Agent.Provider.OpenAI;
using OpenAiApp::Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Provider.OpenAI.Tests;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Services;
using Xunit;
using AnthropicSettingsView = AnthropicApp::Sunder.Package.Agent.Provider.Anthropic.AnthropicSettingsView;
using GeminiSettingsView = GeminiApp::Sunder.Package.Agent.Provider.Gemini.GeminiSettingsView;
using IOpenAiManagementService = OpenAiApp::Sunder.Generated.Packages.Younics_Ai_Agent_Provider_Openai_Services.IManagementService;
using LMStudioSettingsView = LMStudioApp::Sunder.Package.Agent.Provider.LMStudio.LMStudioSettingsView;
using OpenAiSettingsView = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiSettingsView;
using OpenAiSettingsViewModel = OpenAiApp::Sunder.Package.Agent.Provider.OpenAI.OpenAiSettingsViewModel;
using static Sunder.Package.Agent.Presentation.Tests.RenderedBuilderFixture;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed partial class ProviderSettingsRenderedTests
{
    [AvaloniaTheory]
    [InlineData("agent")]
    [InlineData("builder")]
    [InlineData("anthropic")]
    [InlineData("gemini")]
    [InlineData("lmstudio")]
    [InlineData("openai")]
    public async Task SettingsView_UiRetirementThenBackgroundContainerDisposalIsIdempotent(string package)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Control>(_ => package switch
        {
            "agent" => new AgentPermissionsView(),
            "builder" => new BuilderSettingsView(),
            "anthropic" => new AnthropicSettingsView(),
            "gemini" => new GeminiSettingsView(),
            "lmstudio" => new LMStudioSettingsView(),
            "openai" => new OpenAiSettingsView(),
            _ => throw new ArgumentOutOfRangeException(nameof(package)),
        });
        await using var provider = services.BuildServiceProvider();
        var view = provider.GetRequiredService<Control>();
        view.DataContext = new object();

        // Legacy Apps can release a DI-created control again off the dispatcher.
        Assert.IsAssignableFrom<IDisposable>(view).Dispose();
        Assert.Null(view.DataContext);
        await Task.Run(async () =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            await provider.DisposeAsync();
        });
    }

    [AvaloniaFact]
    public async Task DockerSettingsView_PreparationHydratesBeforePresentation()
    {
        using var scope = RegressionTestPackageScope.Create();
        var runtime = new BlockingDockerSettingsRuntimeClient();
        var services = new ServiceCollection();
        services.AddSingleton<IPackageContext>(scope.Context);
        services.AddSingleton<IPackageNotificationService>(NullPackageNotificationService.Instance);
        services.AddSingleton<IBackgroundTaskQueue, NoOpBackgroundTaskQueue>();
        services.AddTransient(_ => (DockerExecutionSettingsViewModel)AgentRoleBoundary.Create(
            typeof(DockerExecutionSettingsViewModel), runtime.Service, null, null));
        new DockerApp::Sunder.Generated.Package.AppModule()
            .ConfigureAppServices(services, scope.Context);
        await using var provider = services.BuildServiceProvider();
        var view = provider.GetRequiredService<DockerExecutionSettingsView>();
        var viewModel = Assert.IsType<DockerExecutionSettingsViewModel>(view.DataContext);
        var source = new Border();
        var candidateHost = new ContentControl
        {
            Content = view,
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = new Grid { Children = { source, candidateHost } },
        };
        window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            var lifecycle = Assert.IsAssignableFrom<IPackageViewNavigationPreparationTarget>(viewModel);
            var context = new PackageViewNavigationContext(
                "younics.ai.agent.execution.docker.settings",
                new Dictionary<string, string?>());

            var preparation = lifecycle.PrepareNavigationAsync(context).AsTask();
            await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(preparation.IsCompleted);
            Assert.True(viewModel.IsLoading);
            Assert.False(viewModel.CanMutate);
            Assert.Empty(viewModel.Images);
            Assert.Equal(0, candidateHost.Opacity);
            Assert.False(candidateHost.IsHitTestVisible);

            runtime.Complete(
                "450",
                "/usr/local/bin/docker",
                [
                    new DockerImageDefinition(
                        "ubuntu:24.04",
                        DockerImageStatus.Ready,
                        DateTimeOffset.UtcNow,
                        null),
                ],
                7);

            Assert.True(await preparation.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(viewModel.IsReady);
            Assert.True(viewModel.CanMutate);
            Assert.Equal("450", viewModel.TimeoutSeconds);
            Assert.Equal("/usr/local/bin/docker", viewModel.DockerCliPath);
            Assert.Equal("ubuntu:24.04", Assert.Single(viewModel.Images).ImageReference);
            Assert.Equal(0, candidateHost.Opacity);

            candidateHost.Opacity = 1;
            candidateHost.IsHitTestVisible = true;
            await lifecycle.OnNavigationPresentedAsync(context);

            Assert.Equal(1, candidateHost.Opacity);
            Assert.True(candidateHost.IsHitTestVisible);
            Assert.Equal(1, runtime.InvocationCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SecretFieldStyle_MasksProviderApiKeyInput()
    {
        var view = new OpenAiSettingsView();
        var secretField = new TextBox();
        secretField.Classes.Add("secret-field");
        view.Content = secretField;
        var window = new Window { Content = view };

        window.Show();
        Assert.Equal('*', secretField.PasswordChar);
        window.Close();
    }

    [AvaloniaFact]
    public void OpenAiSettingsView_HasBoundAuthorizeButton()
    {
        using var scope = RegressionTestPackageScope.Create();
        using var viewModel = new OpenAiSettingsViewModel(
            scope.Context,
            new ConnectedOpenAiManagementClient(isConnected: false));
        using var view = new OpenAiSettingsView(viewModel);

        var button = view.FindControl<Button>("AuthorizeButton");

        Assert.NotNull(button);
        Assert.Same(viewModel.AuthorizeCommand, button.Command);
        Assert.Equal("Continue to ChatGPT", button.Content);
    }

    [AvaloniaFact]
    public async Task OpenAiSettingsView_WithoutCallbacksOffersSavedAccountsAndApiKeyBilling()
    {
        using var scope = RegressionTestPackageScope.Create();
        var management = new ConnectedOpenAiManagementClient { Other = new("other", "Other", true, false) };
        using var model = new OpenAiSettingsViewModel(scope.Context, management);
        using var view = new OpenAiSettingsView(model);
        await model.InitializeAsync();
        var window = new Window { Content = view, Width = 360, Height = 680 };
        window.Show();
        try
        {
            await model.RefreshStatusCommand.ExecuteAsync(null);
            window.UpdateLayout();
            Assert.Equal("work", model.SelectedAccount?.ClientId);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.Content is "Add new Account" or "Sign-in required");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Sign-in required");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text?.Contains("Host computer", StringComparison.Ordinal) == true);
            await model.ChooseBillingCommand.ExecuteAsync("api-key");
            window.UpdateLayout();
            Assert.Contains(view.GetVisualDescendants().OfType<TextBox>(),
                input => input.IsEffectivelyVisible && input.Classes.Contains("secret-field"));
        }
        finally { window.Close(); }
    }

    private static OpenAiSettingsViewModel WithSignIn(IPackageContext context, IOpenAiManagementService management)
        => new(context, management, new PackageCallbackFlowRunner(new FakePackageCallbackClient()),
            PresentationOperationObserver.CreateUnreported("OpenAI settings test"));

    [AvaloniaFact]
    public async Task OpenAiSettingsView_PresentsSavedPayerBeforeRuntimeAndKeepsFocusedDraftDuringDiscovery()
    {
        using var scope = RegressionTestPackageScope.Create();
        var management = new ConnectedOpenAiManagementClient { HoldCheck = true };
        await new OpenAiSettingsDisplay([ConnectedOpenAiManagementClient.Work with { NeedsCheck = true }], "work", true, null)
            .SaveAsync(scope.Context, default);
        using var viewModel = WithSignIn(scope.Context, management);
        using var view = new OpenAiSettingsView(viewModel);
        var lifecycle = Assert.IsAssignableFrom<IPackageViewNavigationPreparationTarget>(view.DataContext);
        var navigation = new PackageViewNavigationContext("settings:younics.ai.agent.provider.openai", new Dictionary<string, string?>());
        Assert.True(await lifecycle.PrepareNavigationAsync(navigation));
        Assert.Equal(0, management.InvocationCount);
        Assert.Equal("work", viewModel.SelectedAccount?.ClientId);
        var window = new Window { Width = 375, Height = 650, Content = view };
        window.Show();
        try
        {
            await lifecycle.OnNavigationPresentedAsync(navigation);
            await management.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.UpdateLayout();
            var status = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "Not checked");
            var add = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Add new Account"));
            Assert.True(add.IsEffectivelyVisible && add.IsEffectivelyEnabled);
            add.Command!.Execute(null);
            var field = view.FindControl<TextBox>("AppNameField")!;
            Assert.True(field.Focus());
            field.Text = "My workstation";
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(viewModel.UtilityModels)) finished.TrySetResult();
            };
            management.Release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("My workstation", viewModel.AppName);
            Assert.True(field.IsKeyboardFocusWithin);
            Assert.Equal("Connected", status.Text);
            Assert.True(status.IsAttachedToVisualTree());
            Assert.Equal("work", viewModel.SelectedAccount?.ClientId);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBox>(), b => b.Classes.Contains("secret-field") && b.IsEffectivelyVisible);
            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First();
            foreach (var width in new[] { 320, 375, 540, 860 })
            {
                window.Width = width;
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
                Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
                Assert.True(field.IsKeyboardFocusWithin);
                Assert.Equal("My workstation", field.Text);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OpenAiSettingsView_EmptyThenHydratedRowsKeepAuthorizationAndRemovalTargeted()
    {
        using var scope = RegressionTestPackageScope.Create();
        var missingConsent = new OpenAiChatGptAccountOption("other", "Other · alex@example.test", true, false);
        var management = new ConnectedOpenAiManagementClient { Other = missingConsent };
        using var model = WithSignIn(scope.Context, management);
        using var view = new OpenAiSettingsView(model);
        await model.InitializeAsync();
        var window = new Window { Content = view, Width = 375, Height = 650 };
        window.Show();
        try
        {
            IEnumerable<Button> Buttons(string caption) => view.GetVisualDescendants().OfType<Button>()
                .Where(b => Equals(b.Content, caption) && b.IsEffectivelyVisible);
            Assert.Single(Buttons("Add new Account"));
            Assert.Empty(Buttons("×"));
            Assert.Empty(Buttons("Sign-in required"));
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "Account for chat");
            Assert.Equal(0, management.InvocationCount);

            await model.RefreshStatusCommand.ExecuteAsync(null);
            window.UpdateLayout();
            var signIn = Assert.Single(Buttons("Sign-in required"));
            Assert.Same(model.AuthorizeCommand, signIn.Command);
            Assert.Equal(missingConsent, signIn.CommandParameter);
            var remove = Assert.Single(Buttons("×"), b => Equals(b.CommandParameter, missingConsent));
            Assert.Same(model.RequestRemovalCommand, remove.Command);
            remove.Command!.Execute(remove.CommandParameter);
            Assert.Equal(missingConsent, model.Removal);
            Assert.Null(management.RemovedClientId);
            Assert.Single(Buttons("Disconnect"));
            await model.DisconnectCommand.ExecuteAsync(null);
            window.UpdateLayout();
            Assert.Equal("other", management.RemovedClientId);
            Assert.Equal("work", model.SelectedAccount?.ClientId);
            Assert.Single(Buttons("×"));
            Assert.Empty(Buttons("Disconnect"));
        }
        finally { window.Close(); }
    }

    private sealed class ConnectedOpenAiManagementClient(bool isConnected = true)
        : IOpenAiManagementService
    {
        public static readonly OpenAiChatGptAccountOption Work = new("work", "Work · alex@example.test", true, true);
        public OpenAiChatGptAccountOption? Other { get; set; }
        public string? RemovedClientId { get; private set; }
        public bool HoldCheck { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int InvocationCount { get; private set; }

        public async ValueTask<OpenAiAuthOperationResult> GetAuthStatusAsync(
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            Started.TrySetResult();
            if (HoldCheck) await Release.Task.WaitAsync(cancellationToken);
            return (await GetSavedAuthStatusAsync(cancellationToken)) with
            { PlanModels = [new("openai/gpt-5.6-luna", "GPT-5.6 Luna")] };
        }

        public ValueTask<OpenAiAuthOperationResult> GetSavedAuthStatusAsync(CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            var work = Work with { NeedsCheck = HoldCheck && !Release.Task.IsCompleted };
            return ValueTask.FromResult(new OpenAiAuthOperationResult(isConnected, isConnected, null,
                ActiveClientId: isConnected ? work.ClientId : null, Accounts: Other is { } other ? [work, other] : isConnected ? [work] : []));
        }
        public ValueTask<OpenAiAuthOperationResult> SelectAccountAsync(string clientId, CancellationToken cancellationToken = default)
            => GetSavedAuthStatusAsync(cancellationToken);
        public ValueTask<OpenAiAuthOperationResult> RenameAccountAsync(string clientId, string nickname, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<OpenAiAuthOperationResult> DisconnectAuthAsync(
            string? clientId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            RemovedClientId = clientId;
            if (Other?.ClientId == clientId) Other = null;
            return ValueTask.FromResult(new OpenAiAuthOperationResult(false, false, null));
        }

        public ValueTask<bool> GetCredentialStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(false);
        }

        public ValueTask<bool> SetCredentialAsync(
            string credential,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> ClearCredentialAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(false);
        }
    }

    private sealed class BlockingDockerSettingsRuntimeClient
    {
        private int _invocationCount;
        private readonly TaskCompletionSource _responseReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _timeoutSeconds;
        private string? _dockerCliPath;
        private IReadOnlyList<DockerImageDefinition>? _images;
        private long _catalogRevision;

        public BlockingDockerSettingsRuntimeClient()
        {
            var service = (DockerPresentationServiceProxy)System.Reflection.DispatchProxy.Create(
                typeof(DockerExecutionSettingsViewModel).Assembly.GetType(
                    "Sunder.Generated.Packages.Younics_Ai_Agent_Execution_Docker_Services.IPresentationService", true)!,
                typeof(DockerPresentationServiceProxy));
            service.Runtime = this;
            Service = service;
        }

        public int InvocationCount => Volatile.Read(ref _invocationCount);
        public object Service { get; }

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(
            string timeoutSeconds,
            string dockerCliPath,
            IReadOnlyList<DockerImageDefinition> images,
            long catalogRevision)
        {
            _timeoutSeconds = timeoutSeconds;
            _dockerCliPath = dockerCliPath;
            _images = images;
            _catalogRevision = catalogRevision;
            _responseReady.TrySetResult();
        }

        public async ValueTask<SunderContent> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _invocationCount);
            Started.TrySetResult();
            await _responseReady.Task.WaitAsync(cancellationToken);
            var response = new DockerExecutionOperationResponse(
                _timeoutSeconds,
                _dockerCliPath,
                _images,
                CatalogRevision: _catalogRevision);
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                PropertyNameCaseInsensitive = false,
                Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
            };
            return SunderContent.FromBytes(JsonSerializer.SerializeToUtf8Bytes(response, json), "application/json", "docker-catalog.json");
        }

        private class DockerPresentationServiceProxy : System.Reflection.DispatchProxy
        {
            internal BlockingDockerSettingsRuntimeClient Runtime { get; set; } = null!;

            protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? arguments)
            {
                ArgumentNullException.ThrowIfNull(targetMethod);
                if (targetMethod.Name == "WatchImagesAsync") return AsyncEnumerable.Empty<Guid>();
                if (targetMethod.Name == "GetSettingsAsync")
                {
                    var cancellationToken = arguments?.OfType<CancellationToken>().SingleOrDefault() ?? default;
                    return Runtime.GetSettingsAsync(cancellationToken);
                }

                throw new NotSupportedException($"Unexpected Docker presentation method '{targetMethod.Name}'.");
            }
        }
    }
}
