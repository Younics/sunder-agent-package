extern alias AgentApp;

using AgentApp::Sunder.Package.Agent.PackageViews;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Contracts;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Tests;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;
using Sunder.Sdk.Rpc;
using Xunit;
using AgentChatSelectionStateService = AgentApp::Sunder.Package.Agent.Services.AgentChatSelectionStateService;
using AgentToolPresentationService = AgentApp::Sunder.Package.Agent.Services.AgentToolPresentationService;
using SelectedUpload = AgentApp::Sunder.Package.Agent.Contracts.Models.AgentAttachmentUploadRequest;
using static Sunder.Package.Agent.Presentation.Tests.RenderedChatFixture;
using static Sunder.Package.Agent.Presentation.Tests.RenderedViewComposition;
using static Sunder.Package.Agent.Presentation.Tests.RenderedViewWaits;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class AgentChatCommandFailureTests
{
    [AvaloniaFact]
    public async Task AgentChatViewModel_SendCommandContainsExpectedProviderFailure()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var provider = new ReadyChatProvider();
        services.ExtensionCatalog.AddProvider(RegressionTestBindings.ChatProviders, provider);
        var profile = await profileService.CreateProfileAsync("Fault containment profile");
        profileService.SaveProfile(
            profile.ProfileId,
            profile.DisplayName,
            profile.Description,
            profile.Instructions,
            provider.Descriptor.ProviderId,
            "test-model",
            embeddingProviderId: null,
            embeddingModelId: null);
        var workspace = services.WorkspaceService.CreateWorkspace("Fault containment workspace");
        var session = services.SessionService.CreateSession(
            "Fault containment session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var notifications = new RecordingNotificationService();
        using var view = RegressionTestAppViews.ChatView(
            profileService,
            services.WorkspaceService,
            services.SessionService,
            NoOpPermissionGateway.Instance,
            ProviderFaultingRunGateway.Instance,
            new AgentChatSelectionStateService(scope.Context),
            new AgentToolPresentationService(),
            new AgentExecutionTargetWarmupService(
                services.WorkspaceService,
                services.TargetService),
            null!,
            new AgentAttachmentService(scope.Context),
            notifications,
            scope.Context);
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext(
                "younics.ai.agent.chat",
                new Dictionary<string, string?>()));
            var viewModel = Assert.IsType<AgentChatViewModel>(view.DataContext);
            viewModel.SelectedSession = viewModel.Sessions.Single(item => item.SessionId == session.SessionId);
            viewModel.DraftMessage = "message that the provider rejects";

            viewModel.SendMessageCommand.Execute(null);
            await WaitUntilAsync(() => notifications.Requests.Count == 1);
            await WaitUntilAsync(() => viewModel.SendMessageCommand.CanExecute(null));

            var notification = Assert.Single(notifications.Requests);
            Assert.Equal("Operation not completed", notification.Title);
            Assert.Contains("message could not be sent", notification.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("message that the provider rejects", viewModel.DraftMessage);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentChatView_PasteAndDropFailuresAreContainedByNamedOperations(bool supportsAttachments)
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profileService = services.ProfileService;
        var profile = await profileService.CreateProfileAsync("Attachment fault profile");
        var workspace = services.WorkspaceService.CreateWorkspace("Attachment fault workspace");
        var session = services.SessionService.CreateSession(
            "Attachment fault session",
            profileId: profile.ProfileId,
            workspaceId: workspace.WorkspaceId);
        var notifications = new RecordingNotificationService();
        using var view = RegressionTestAppViews.ChatView(
            profileService,
            services.WorkspaceService,
            services.SessionService,
            NoOpPermissionGateway.Instance,
            NoOpRunGateway.Instance,
            new AgentChatSelectionStateService(scope.Context),
            new AgentToolPresentationService(),
            new AgentExecutionTargetWarmupService(
                services.WorkspaceService,
                services.TargetService),
            null!,
            new ProviderFaultingAttachmentGateway(supportsAttachments),
            notifications,
            scope.Context);
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            await view.OnNavigatedToAsync(new PackageViewNavigationContext(
                "younics.ai.agent.chat",
                new Dictionary<string, string?>()));
            var viewModel = Assert.IsType<AgentChatViewModel>(view.DataContext);
            viewModel.SelectedSession = viewModel.Sessions.Single(item => item.SessionId == session.SessionId);

            Assert.Equal(supportsAttachments, viewModel.SupportsAttachments);
            var picker = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("composer-action") && button.Content is "+");
            Assert.Equal(supportsAttachments, picker.IsVisible);
            if (!supportsAttachments)
            {
                viewModel.DraftMessage = "Keep this draft";
                await viewModel.AddAttachmentPathsAsync(["dropped.txt"]);
                await viewModel.AddAttachmentUploadsAsync([new("pasted.png", "image/png", [1])]);
                var image = new AgentTranscriptAttachmentViewModel(new(Guid.NewGuid(), "image.png", "image/png",
                    AgentApp::Sunder.Package.Agent.Contracts.Models.AgentAttachmentKind.Image, 1, new string('a', 64), "", false, false));
                Assert.True(image.IsPreviewable);
                await viewModel.OpenTranscriptAttachmentPreviewCommand.ExecuteAsync(image);
                Assert.False(viewModel.IsAttachmentPreviewVisible);
                Assert.Empty(notifications.Requests);
                Assert.Equal("Keep this draft", viewModel.DraftMessage);
            }
            else
            {
                view.SubmitPastedAttachmentPaths(["pasted.txt"]);
                view.SubmitDroppedAttachmentPaths(["dropped.txt"]);
                await WaitUntilAsync(() => notifications.Requests.Count == 2);

                Assert.Contains(
                    notifications.Requests,
                    request => request.Message.Contains("clipboard content", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(
                    notifications.Requests,
                    request => request.Message.Contains("dropped files", StringComparison.OrdinalIgnoreCase));
            }
            Assert.Empty(viewModel.PendingAttachments);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SelectedFiles_StopAtCapacityAndIgnoreLateReadsAfterLeavingTheSession()
    {
        using var scope = RegressionTestPackageScope.Create();
        var services = CreateAgentServices(scope);
        using var profiles = services.ProfileService;
        var profile = await profiles.CreateProfileAsync("Files");
        var workspace = services.WorkspaceService.CreateWorkspace("Files");
        foreach (var name in new[] { "First", "Second" })
            services.SessionService.CreateSession(name, profileId: profile.ProfileId, workspaceId: workspace.WorkspaceId);
        using var view = CreateAgentChatView(scope, services, profiles);
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            using var navigation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await view.OnNavigatedToAsync(new PackageViewNavigationContext(
                "younics.ai.agent.chat", new Dictionary<string, string?>()), navigation.Token);
            await VerifyFileSelectionAsync(Assert.IsType<AgentChatViewModel>(view.DataContext));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task VerifyFileSelectionAsync(AgentChatViewModel model)
    {
        var first = Assert.IsType<AgentSessionListItemViewModel>(model.SelectedSession);
        var second = model.Sessions.First(s => s.SessionId != first.SessionId);
        var reads = 0;
        Task<SelectedUpload> Read(int index, CancellationToken token)
        {
            reads++;
            return Task.FromResult(new SelectedUpload($"{index}.txt", "text/plain", [65]));
        }

        await model.AddFilesAsync(Enumerable.Range(0, 12), Read, default);
        Assert.Equal(10, reads);
        Assert.Equal(10, model.PendingAttachments.Count);
        model.PendingAttachments.Clear();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            model.AddFilesAsync([0], (int index, CancellationToken token) =>
            {
                stop.Cancel();
                return Read(index, token);
            }, stop.Token));
        Assert.Empty(model.PendingAttachments);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = model.AddFilesAsync(new[] { 1, 2 }, async (index, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return await Read(index, token);
        }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.SelectedSession = second;
        model.SelectedSession = first;
        release.SetResult();
        await pending;
        Assert.Equal(12, reads);
        Assert.Empty(model.PendingAttachments);
    }

    private sealed class ProviderFaultingRunGateway : IAgentRunGateway, IAgentCorrelatedRunGateway
    {
        public static ProviderFaultingRunGateway Instance { get; } = new();

        public Task<AgentRunCheckpointRecord> QueueUserMessageAsync(Guid sessionId, string profileId, string userMessage,
            string workspaceId, IReadOnlyList<AgentAttachmentUploadRequest> attachments, Guid userTurnId,
            CancellationToken cancellationToken = default) => Task.FromException<AgentRunCheckpointRecord>(ProviderFailure());

        public Task<AgentRunCheckpointRecord> RollbackAndQueueUserMessageAsync(Guid sessionId, Guid rollbackAnchorTurnId,
            string profileId, string userMessage, string workspaceId, IReadOnlyList<AgentAttachmentUploadRequest> attachments,
            Guid userTurnId, CancellationToken cancellationToken = default) => Task.FromException<AgentRunCheckpointRecord>(ProviderFailure());

        public Task<AgentRunCheckpointRecord> QueueUserMessageAsync(
            Guid sessionId,
            string profileId,
            string userMessage,
            string workspaceId,
            IReadOnlyList<AgentAttachmentUploadRequest> attachments,
            CancellationToken cancellationToken = default)
            => Task.FromException<AgentRunCheckpointRecord>(ProviderFailure());

        public Task<AgentRunCheckpointRecord> RollbackAndQueueUserMessageAsync(
            Guid sessionId,
            Guid rollbackAnchorTurnId,
            string profileId,
            string userMessage,
            string workspaceId,
            IReadOnlyList<AgentAttachmentUploadRequest> attachments,
            CancellationToken cancellationToken = default)
            => Task.FromException<AgentRunCheckpointRecord>(ProviderFailure());

        public Task<AgentRunCheckpointRecord?> StopAsync(
            Guid sessionId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<AgentRunCheckpointRecord?>(null);

        public Task<AgentRunCheckpointRecord?> ApprovePendingPermissionAsync(
            Guid sessionId,
            string requestId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<AgentRunCheckpointRecord?>(null);

        public Task<AgentRunCheckpointRecord?> DenyPendingPermissionAsync(
            Guid sessionId,
            string requestId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<AgentRunCheckpointRecord?>(null);
    }

    private sealed class ProviderFaultingAttachmentGateway(bool supported) : IAgentAttachmentGateway
    {
        public bool SupportsAttachments => supported;

        public Task<AgentAttachmentUploadRequest> LoadUploadRequestFromFileAsync(
            string path,
            CancellationToken cancellationToken = default)
            => Task.FromException<AgentAttachmentUploadRequest>(ProviderFailure());

        public AgentAttachmentInfo InspectUpload(AgentAttachmentUploadRequest upload)
            => throw new NotSupportedException();

        public Task<byte[]> ReadAttachmentBytesAsync(
            AgentAttachmentMetadata metadata,
            CancellationToken cancellationToken = default)
            => Task.FromException<byte[]>(ProviderFailure());
    }

    private sealed class ReadyChatProvider : IAgentChatProvider
    {
        public AgentProviderDescriptor Descriptor { get; } = new(
            "fault-containment-provider",
            "Fault Containment Provider",
            [],
            SupportsStreaming: true,
            SupportsInterruptibleRuns: true);

        public ValueTask<IReadOnlyList<AgentModelDescriptor>> GetAvailableModelsAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentModelDescriptor>>(
                [new AgentModelDescriptor("test-model", "Test Model", 16_000, 2_000)]);

        public ValueTask<AgentProviderReadiness> GetReadinessAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AgentProviderReadiness(
                Descriptor.ProviderId,
                AgentProviderReadinessStatus.Ready,
                "Ready."));

        public ValueTask<AgentProviderRunCapabilities> GetRunCapabilitiesAsync(
            string? modelId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IChatClient> CreateChatClientAsync(
            AgentChatClientContext context,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingNotificationService : IPackageNotificationService
    {
        private readonly object _syncRoot = new();
        private readonly List<PackageNotificationRequest> _requests = [];

        public IReadOnlyList<PackageNotificationRequest> Requests
        {
            get
            {
                lock (_syncRoot)
                {
                    return _requests.ToArray();
                }
            }
        }

        public ValueTask PublishAsync(
            PackageNotificationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                _requests.Add(request);
            }

            return ValueTask.CompletedTask;
        }
    }

    private static SunderRpcException ProviderFailure()
        => new(new SunderRpcError(
            SunderRpcErrorKind.ProviderFaulted,
            "test.provider-faulted",
            "Injected provider failure."));
}
