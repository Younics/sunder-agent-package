using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Runtime;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    private AgentPendingQuestion? _displayedQuestion;
    public string? QuestionPrompt => _displayedQuestion?.Prompt;
    public IReadOnlyList<string> QuestionOptions => _displayedQuestion?.Options ?? [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnswerQuestionCommand))]
    private string _answerDraft = string.Empty;

    private void RefreshQuestion()
    {
        var question = SelectedSession is { } selected
            ? _snapshotSessions.GetValueOrDefault(selected.SessionId)?.PendingQuestion : null;
        if (_displayedQuestion?.QuestionId == question?.QuestionId) return;
        _displayedQuestion = question;
        AnswerDraft = string.Empty;
        OnPropertyChanged(nameof(QuestionPrompt));
        OnPropertyChanged(nameof(QuestionOptions));
        AnswerQuestionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ChooseAnswer(string option)
    {
        if (QuestionOptions.Contains(option, StringComparer.Ordinal)) AnswerDraft = option;
    }

    private bool CanAnswerQuestion() => _displayedQuestion is not null && !string.IsNullOrWhiteSpace(AnswerDraft);

    [RelayCommand(CanExecute = nameof(CanAnswerQuestion))]
    private Task AnswerQuestionAsync()
    {
        if (_runCoordinator is not IAgentQuestionGateway gateway || _displayedQuestion is not { } question) return Task.CompletedTask;
        var answer = AnswerDraft;
        return RunOperationAsync(AnswerQuestionOperation, async token =>
        {
            await gateway.AnswerQuestionAsync(question, answer, token).ConfigureAwait(false);
            await ReconcileChatSnapshotAsync(token).ConfigureAwait(false);
        }, token => ReconcileChatSnapshotAsync(token), _lifetimeCancellation.Token);
    }
}
