using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DELTA_mini;

public partial class MainWindow
{
    private readonly ObservableCollection<QueuedChatTurn> _chatQueue = [];
    private CancellationTokenSource? _chatRequest;
    private Guid? _queueConversation;
    private ChatCheckpoint? _chatCheckpoint;
    private int _contextTokens;

    private string SelectedEffort => (ThinkingLevelComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "low";

    private void ComposerTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateChatControls();

    private async void ComposerTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            await SendMessageAsync();
        }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();

    private void StopReplyButton_Click(object sender, RoutedEventArgs e) => _chatRequest?.Cancel();

    private async void ResumeChatQueueButton_Click(object sender, RoutedEventArgs e) => await DrainChatQueueAsync();

    private void RemoveQueuedMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueuedChatTurn turn })
            _chatQueue.Remove(turn);
        UpdateChatControls();
    }

    private async Task SendMessageAsync()
    {
        string text = ComposerTextBox.Text;
        if (!_serverReady || string.IsNullOrWhiteSpace(text))
            return;

        _chatQueue.Add(new QueuedChatTurn(new ChatMessage(text, DateTime.Now.ToString("HH:mm"), IsAssistant: false, []),
            SelectedEffort));
        ComposerTextBox.Clear();
        ComposerTextBox.Focus();
        UpdateChatControls();
        await DrainChatQueueAsync();
    }

    private async Task DrainChatQueueAsync()
    {
        var conversation = ConversationId;
        if (_queueConversation == conversation || _chatRequest is not null || !_serverReady)
            return;

        _queueConversation = conversation;
        try
        {
            while (ConversationId == conversation && _serverReady && _server is { } server && _chatQueue.Count > 0)
            {
                var turn = _chatQueue[0];
                _chatQueue.RemoveAt(0);
                if (!await AnswerChatTurnAsync(server, turn, conversation))
                    break;
            }
        }
        finally
        {
            if (_queueConversation == conversation)
            {
                _queueConversation = null;
                if (!_monitorLifetime.IsCancellationRequested)
                    UpdateChatControls();
            }
        }
    }

    private async Task<bool> AnswerChatTurnAsync(LocalModelServer server, QueuedChatTurn turn, Guid conversation)
    {
        string effort = turn.Effort;
        int originalCount = _contextTokens;
        var checkpoint = _chatCheckpoint;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(server.Token, _monitorLifetime.Token);
        _chatRequest = request;
        var userMessage = turn.Message;
        AppendMessage(userMessage);
        var history = _messages.ToArray();
        ChatStatusText.Text = "";
        ShowLiveReply("문맥 확인 중…");
        UpdateChatControls();
        ConversationScroll.ScrollToEnd();

        var answer = new StringBuilder();
        var reasoning = new StringBuilder();
        var repaint = Stopwatch.StartNew();
        bool completed = false;
        bool IsCurrent() => IsCurrentChatRequest(request, conversation);
        void Log(string line)
        {
            if (IsCurrent())
                AppendLog(line);
        }
        try
        {
            var prompt = ChatContext.BuildPrompt(history, checkpoint);
            int tokens = await LocalChatClient.CountTokensAsync(server.ModelId, prompt, effort, request.Token);
            if (!IsCurrent())
                return false;
            SetContextUsage(tokens);
            if (tokens >= ChatContext.CompactAtTokens &&
                ChatContext.HasHistoryToCompact(history, checkpoint, history.Length - 1))
            {
                ShowLiveReply("문맥 한도에 가까워 이전 대화를 요약 중…");
                var compacted = await ChatContext.CompactAsync(server.ModelId, history, checkpoint,
                    history.Length - 1, effort, tokens, Log, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (!IsCurrent())
                    return false;
                if (compacted is not null)
                {
                    checkpoint = compacted.Checkpoint;
                    prompt = compacted.Prompt;
                    AppendLog($"자동 요약 · {tokens:N0} → {compacted.Tokens:N0} 토큰");
                    tokens = compacted.Tokens;
                    SetContextUsage(tokens);
                }
                else
                    AppendLog($"자동 요약 건너뜀 · 기존 문맥 {tokens:N0}토큰 유지");
            }
            if (tokens >= LocalModelServer.ContextTokens)
                throw new InvalidDataException("현재 입력이 서버 문맥 한도를 채웠습니다. 메시지를 줄여 주세요.");
            LiveReplyLabel.Text = "응답 대기 중…";
            AppendLog($"채팅 프리필 대기 · 입력 {tokens:N0}토큰");
            await foreach (var delta in LocalChatClient.StreamAsync(server.ModelId, prompt, effort, request.Token))
            {
                if (!IsCurrent())
                    return false;
                if (delta.Prefill is { } prefill)
                {
                    AppendLog(prefill.FormatLog("채팅"));
                    continue;
                }
                reasoning.Append(delta.Reasoning);
                answer.Append(delta.Content);
                if (string.IsNullOrEmpty(delta.Content))
                {
                    LiveReplyLabel.Text = "생각 중…";
                    continue;
                }
                LiveReplyLabel.Text = "응답 작성 중…";
                if (LiveReplyBody.Message is null || repaint.ElapsedMilliseconds >= 120)
                {
                    LiveReplyBody.Message = new ChatMessage(answer.ToString(), "", IsAssistant: true, []);
                    ConversationScroll.ScrollToEnd();
                    repaint.Restart();
                }
            }
            request.Token.ThrowIfCancellationRequested();
            if (!IsCurrent())
                return false;
            string finalAnswer = answer.ToString();
            if (string.IsNullOrWhiteSpace(finalAnswer))
                throw new InvalidDataException("모델이 최종 답변을 보내지 않았습니다.");

            AppendMessage(new ChatMessage(finalAnswer, DateTime.Now.ToString("HH:mm"), IsAssistant: true, [])
            {
                Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null
            });
            _chatCheckpoint = checkpoint;
            completed = true;
            AppendLog("채팅 응답을 받았습니다.");
            var nextPrompt = ChatContext.BuildPrompt(_messages, checkpoint);
            int usage = await LocalChatClient.CountTokensAsync(server.ModelId, nextPrompt, effort, request.Token);
            if (IsCurrent())
                SetContextUsage(usage);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (IsCurrent() && !completed)
                ChatStatusText.Text = "응답 생성을 중지했습니다.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (IsCurrent())
            {
                ChatStatusText.Text = ex.Message;
                AppendLog(completed ? $"문맥 사용량 확인 실패 · {ex.Message}" : $"채팅 요청 실패 · {ex.Message}");
            }
        }
        finally
        {
            if (IsCurrent())
            {
                _chatRequest = null;
                HideLiveReply();
                if (!completed)
                {
                    int index = history.Length - 1;
                    if (index < _messages.Count && ReferenceEquals(_messages[index], userMessage))
                        _messages.RemoveAt(index);
                    SetContextUsage(originalCount);
                    if (_chatQueue.Count == 0 && string.IsNullOrWhiteSpace(ComposerTextBox.Text))
                        ComposerTextBox.Text = userMessage.Content;
                    else
                        _chatQueue.Insert(0, turn);
                    EmptyConversation.Visibility = _messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                UpdateChatControls();
            }
        }
        return completed;
    }

    private async void ManualSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_chatRequest is not null || !_serverReady || _server is not { } server ||
            !ChatContext.HasHistoryToCompact(_messages, _chatCheckpoint, _messages.Count))
            return;

        var conversation = ConversationId;
        string effort = SelectedEffort;
        var history = _messages.ToArray();
        var previous = _chatCheckpoint;
        bool resumeNewTurns = _chatQueue.Count == 0;
        bool completed = false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(server.Token, _monitorLifetime.Token);
        _chatRequest = request;
        ChatStatusText.Text = "";
        ShowLiveReply("대화 요약 중…");
        UpdateChatControls();
        void Log(string line)
        {
            if (IsCurrentChatRequest(request, conversation))
                AppendLog(line);
        }
        try
        {
            int before = await LocalChatClient.CountTokensAsync(server.ModelId, ChatContext.BuildPrompt(history, previous),
                effort, request.Token);
            var compacted = await ChatContext.CompactAsync(server.ModelId, history, previous, history.Length,
                effort, before, Log, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!IsCurrentChatRequest(request, conversation))
                return;
            int after = compacted?.Tokens ?? before;
            if (compacted is not null)
                _chatCheckpoint = compacted.Checkpoint;
            completed = true;
            SetContextUsage(after);
            string status = compacted is not null ? $"수동 요약 · {before:N0} → {after:N0} 토큰" :
                $"수동 요약 건너뜀 · 기존 문맥 {before:N0}토큰 유지";
            ChatStatusText.Text = status;
            AppendLog(status);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (IsCurrentChatRequest(request, conversation))
                ChatStatusText.Text = "대화 요약을 중지했습니다.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (IsCurrentChatRequest(request, conversation))
            {
                ChatStatusText.Text = ex.Message;
                AppendLog($"수동 요약 실패 · {ex.Message}");
            }
        }
        finally
        {
            if (IsCurrentChatRequest(request, conversation))
            {
                _chatRequest = null;
                HideLiveReply();
                UpdateChatControls();
            }
        }
        if (completed && resumeNewTurns && ConversationId == conversation && !request.IsCancellationRequested)
            await DrainChatQueueAsync();
    }

    private bool IsCurrentChatRequest(CancellationTokenSource request, Guid conversation) =>
        ReferenceEquals(_chatRequest, request) && ConversationId == conversation && !_monitorLifetime.IsCancellationRequested;

    private void ShowLiveReply(string label)
    {
        LiveReply.Visibility = Visibility.Visible;
        LiveReplyLabel.Text = label;
        LiveReplyBody.Message = null;
        ConversationScroll.ScrollToEnd();
    }

    private void SetContextUsage(int tokens)
    {
        _contextTokens = tokens;
        ContextUsageBar.Value = Math.Min(tokens, LocalModelServer.ContextTokens);
        ContextUsageBar.Foreground = (System.Windows.Media.Brush)FindResource(
            tokens >= ChatContext.CompactAtTokens ? "YellowBrush" : "CyanBrush");
        ContextUsageText.Text = $"{tokens:N0} / {LocalModelServer.ContextTokens:N0} 토큰";
    }

    private void HideLiveReply()
    {
        LiveReply.Visibility = Visibility.Collapsed;
        LiveReplyBody.Message = null;
    }

    private void UpdateChatControls()
    {
        // TextChanged can run before all controls exist.
        if (SendButton is null || StopReplyButton is null || ThinkingLevelComboBox is null ||
            ChatAvailabilityText is null || ManualSummaryButton is null || ChatQueuePanel is null)
            return;
        bool busy = _chatRequest is not null;
        SendButton.IsEnabled = _serverReady && !string.IsNullOrWhiteSpace(ComposerTextBox.Text);
        StopReplyButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ChatQueuePanel.Visibility = _chatQueue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatQueueLabel.Text = $"메시지 대기열 · {_chatQueue.Count}개";
        NewChatButton.IsEnabled = busy || _messages.Count > 0 || _chatQueue.Count > 0;
        ResumeChatQueueButton.Visibility = _serverReady && !busy && _queueConversation != ConversationId
            ? Visibility.Visible : Visibility.Collapsed;
        ManualSummaryButton.IsEnabled = _serverReady && !busy &&
            ChatContext.HasHistoryToCompact(_messages, _chatCheckpoint, _messages.Count);
        ChatAvailabilityText.Visibility = _serverReady ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class QueuedChatTurn(ChatMessage message, string effort)
    {
        public ChatMessage Message { get; } = message;
        public string Effort { get; } = effort;

        public string Preview
        {
            get
            {
                string text = Message.Content.TrimStart();
                int length = Math.Min(text.Length, 120);
                int newline = text.AsSpan(0, length).IndexOfAny('\r', '\n');
                if (newline >= 0)
                    length = newline;
                if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]))
                    length--;
                return text[..length] + (length < text.Length ? "…" : "");
            }
        }
    }
}
