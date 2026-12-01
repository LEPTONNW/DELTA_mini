using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DELTA_mini;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ChatMessage> _messages = [];
    private readonly ResourceTelemetry _telemetry = new();
    private readonly DispatcherTimer _systemTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private readonly DispatcherTimer _gpuTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(5)
    };
    private readonly CancellationTokenSource _monitorLifetime = new();
    private bool _updatingGpu;

    // Capture this on the UI thread when starting work for the current chat.
    public Guid ConversationId { get; private set; } = Guid.NewGuid();

    public MainWindow()
    {
        InitializeComponent();
        Conversation.ItemsSource = _messages;
        QueuedChatMessages.ItemsSource = _chatQueue;
        foreach (var model in BuiltInModels.All)
            ModelComboBox.Items.Add(model);
        ContextUsageBar.Maximum = LocalModelServer.ContextTokens;
        SetContextUsage(0);
        _speculativeDecodingTipTimer.Tick += (_, _) => CloseSpeculativeDecodingTip();
        ServingGpuComboBox.ItemsSource = new[] { AutomaticGpu };
        ServingGpuComboBox.SelectedItem = AutomaticGpu;
        RefreshDraftChoices();
        UpdateServerControls();
        Loaded += Window_Loaded;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        AppendLog("DELTA mini 시작");
        try
        {
            Directory.CreateDirectory(BuiltInModels.Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog($"models 폴더 준비 실패 · {ex.Message}");
        }
        RefreshSystemTelemetry();
        _systemTimer.Tick += (_, _) => RefreshSystemTelemetry();
        _gpuTimer.Tick += async (_, _) => await RefreshGpuTelemetryAsync();
        _systemTimer.Start();
        _gpuTimer.Start();
        await Task.WhenAll(RefreshGpuTelemetryAsync(), RefreshEngineStatusAsync(), RefreshServingGpuChoicesAsync(), OfferAppUpdateAsync());
    }

    protected override void OnClosed(EventArgs e)
    {
        _server?.Dispose();
        _server = null;
        _systemTimer.Stop();
        _gpuTimer.Stop();
        CloseSpeculativeDecodingTip();
        _monitorLifetime.Cancel();
        _monitorLifetime.Dispose();
        base.OnClosed(e);
    }

    private async Task RefreshEngineStatusAsync()
    {
        var cancellationToken = _monitorLifetime.Token;
        try
        {
            var engine = await StrataRuntime.CheckAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            StrataStatusText.Text = $"{engine.Name} · {engine.Status}";
            StrataStatusText.ToolTip = engine.Detail;
            StrataStatusText.Foreground = (Brush)FindResource(engine.Ready ? "CyanBrush" : "YellowBrush");
            AppendLog($"{engine.Name} · {engine.Detail}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void RefreshSystemTelemetry()
    {
        if (_telemetry.ReadCpuPercent() is double cpu)
            CpuStatusText.Text = $"{cpu:0.0}%";

        if (ResourceTelemetry.ReadPhysicalMemory() is { } ram)
            RamStatusText.Text = $"{ResourceTelemetry.Gib(ram.Used):0.0} / {ResourceTelemetry.Gib(ram.Total):0.0} GiB";
    }

    private async Task RefreshGpuTelemetryAsync()
    {
        if (_updatingGpu)
            return;

        _updatingGpu = true;
        var cancellationToken = _monitorLifetime.Token;
        try
        {
            var readings = await Task.Run(() => ResourceTelemetry.ReadGpuAsync(cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            GpuTelemetry.ItemsSource = readings;
            GpuStatusText.Text = "GPU 메모리 정보 없음";
            GpuStatusText.Visibility = readings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _updatingGpu = false;
        }
    }

    private void BrowseModelButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ManualModelWindow(this, ModelComboBox.SelectedItem as LocalModel);
        if (dialog.ShowDialog() != true || dialog.Selection is not { } model)
            return;

        var previous = ModelComboBox.Items.OfType<LocalModel>()
            .FirstOrDefault(item => string.Equals(item.FilePath, model.FilePath, StringComparison.OrdinalIgnoreCase));
        if (previous is not null)
            ModelComboBox.Items[ModelComboBox.Items.IndexOf(previous)] = model;
        else
            ModelComboBox.Items.Add(model);
        ModelComboBox.SelectedItem = model;
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelComboBox.SelectedItem is LocalModel model)
        {
            AppendLog($"모델 선택 · {model.FilePath} · {model.Summary}");
            if (model.InklingLaunchOptions.Length > 0)
                AppendLog($"Inkling 실행 옵션 · {model.InklingLaunchOptions}");
        }
        else if (ModelComboBox.SelectedItem is BuiltInModel builtIn)
            AppendLog($"모델 선택 · {builtIn.Name}");

        RefreshDraftChoices();
        UpdateServerControls();
    }

    public Task<bool> AppendAssistantMessageAsync(Guid conversationId, string content,
        IReadOnlyList<ChatImage>? images = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ChatImage[] attachments = images?.ToArray() ?? [];
        return Dispatcher.InvokeAsync(() =>
        {
            if (_monitorLifetime.IsCancellationRequested || conversationId != ConversationId ||
                (attachments.Length == 0 && string.IsNullOrWhiteSpace(content)))
                return false;

            AppendMessage(new ChatMessage(content, DateTime.Now.ToString("HH:mm"), IsAssistant: true, attachments));
            UpdateChatControls();
            AppendLog(attachments.Length == 0 ? "모델 응답을 표시했습니다." : $"응답에 이미지 {attachments.Length}개를 표시했습니다.");
            return true;
        }, DispatcherPriority.Normal, cancellationToken).Task;
    }

    private void AppendMessage(ChatMessage message)
    {
        _messages.Add(message);
        EmptyConversation.Visibility = Visibility.Collapsed;
        NewChatButton.IsEnabled = true;
        ConversationScroll.ScrollToEnd();
    }

    private void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        ConversationId = Guid.NewGuid();
        var request = _chatRequest;
        _chatRequest = null;
        request?.Cancel();
        _chatQueue.Clear();
        _chatCheckpoint = null;
        SetContextUsage(0);
        HideLiveReply();
        ChatStatusText.Text = "";
        _messages.Clear();
        EmptyConversation.Visibility = Visibility.Visible;
        NewChatButton.IsEnabled = false;
        ComposerTextBox.Clear();
        ComposerTextBox.Focus();
        ConversationScroll.ScrollToHome();
        UpdateChatControls();
        AppendLog("새 대화를 열었습니다.");
    }

    private void AppendLog(string message)
    {
        LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        ScrollLogToEnd();
    }

    private void LogTextBox_SizeChanged(object sender, SizeChangedEventArgs e) => ScrollLogToEnd();

    private void ScrollLogToEnd() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, LogTextBox.ScrollToEnd);
}
