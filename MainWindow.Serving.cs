using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DELTA_mini;

public partial class MainWindow
{
    private static readonly ServingGpuChoice AutomaticGpu =
        new(null, "GPU 자동 선택", "서버 시작 시 가용 VRAM이 가장 큰 지원 NVIDIA GPU를 선택합니다.");
    private const int LowVramMiB = 10 * 1024;
    private readonly DispatcherTimer _speculativeDecodingTipTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private LocalModelServer? _server;
    private bool _serverReady;
    private bool _stoppingServer;
    private bool _preparingModel;
    private Task? _servingGpuRefresh;
    private bool _updatingServingGpuChoices;
    private bool _lowVramForSpeculativeDecoding;
    private DraftMode SelectedDraft => DraftComboBox.SelectedValue is DraftMode mode ? mode : DraftMode.Off;

    private void ServingGpuComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingServingGpuChoices)
            return;
        if (e.RemovedItems.OfType<ServingGpuChoice>().Any(gpu => gpu.DefaultDraftOff) ||
            e.AddedItems.OfType<ServingGpuChoice>().Any(gpu => gpu.DefaultDraftOff))
            SelectDefaultDraft();
        UpdateSpeculativeDecodingTip(showOnLowVramSelection: true);
    }

    private void RefreshDraftChoices()
    {
        if (DraftComboBox is null)
            return;

        var model = ModelComboBox.SelectedItem;
        IReadOnlyList<DraftOption> options = model switch
        {
            BuiltInModel builtIn => builtIn.DraftOptions,
            LocalModel local => local.DraftOptions,
            _ => [DraftOption.Off]
        };
        DraftComboBox.ItemsSource = options;
        SelectDefaultDraft();
    }

    private void SelectDefaultDraft()
    {
        if (DraftComboBox?.Items.Count is not > 0 || _server is not null || _preparingModel)
            return;

        DraftMode modelDefault = ModelComboBox.SelectedItem is LocalModel registered ? registered.Draft :
            ((DraftOption)DraftComboBox.Items[0]).Mode;
        DraftComboBox.SelectedValue = ServingGpuComboBox.SelectedItem is ServingGpuChoice { DefaultDraftOff: true }
            ? DraftMode.Off : modelDefault;
    }

    private void DraftComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeculativeDecodingTipText is null)
            return;
        if (SelectedDraft != DraftMode.Off && _lowVramForSpeculativeDecoding && _server is null && !_preparingModel)
            ShowSpeculativeDecodingTip();
        else
            CloseSpeculativeDecodingTip();
    }

    private void UpdateSpeculativeDecodingTip(bool showOnLowVramSelection = false)
    {
        if (SpeculativeDecodingTipText is null)
            return;

        int? totalMiB = _server?.ResolvedGpu?.TotalMiB
            ?? (ServingGpuComboBox.SelectedItem as ServingGpuChoice)?.TotalMiB;
        bool lowVram = totalMiB is > 0 and <= LowVramMiB;
        bool becameLowVram = lowVram && !_lowVramForSpeculativeDecoding;
        _lowVramForSpeculativeDecoding = lowVram;
        string help = lowVram
            ? "VRAM 10GB 이하에서는 추측 디코딩이 느려질 수 있습니다. 응답이 느리면 꺼짐을 선택해 다시 시작하세요."
            : "등록된 모델에서 사용할 수 있는 초안기를 선택합니다. 설정은 서버 시작 시 적용됩니다.";
        SpeculativeDecodingTipText.Text = help;
        AutomationProperties.SetHelpText(DraftComboBox, help);

        if (showOnLowVramSelection && becameLowVram && _server is null && !_preparingModel && SelectedDraft != DraftMode.Off)
            ShowSpeculativeDecodingTip();
        else if (!lowVram || _server is not null || _preparingModel)
            CloseSpeculativeDecodingTip();
    }

    private void ShowSpeculativeDecodingTip()
    {
        _speculativeDecodingTipTimer.Stop();
        SpeculativeDecodingTip.PlacementTarget = DraftComboBox;
        SpeculativeDecodingTip.IsOpen = true;
        _speculativeDecodingTipTimer.Start();
    }

    private void CloseSpeculativeDecodingTip()
    {
        _speculativeDecodingTipTimer.Stop();
        SpeculativeDecodingTip.IsOpen = false;
    }

    private async void ServingGpuComboBox_DropDownOpened(object sender, EventArgs e) =>
        await RefreshServingGpuChoicesAsync();

    private Task RefreshServingGpuChoicesAsync() => _servingGpuRefresh is { IsCompleted: false } pending
        ? pending : _servingGpuRefresh = DetectServingGpusAsync();

    private static ServingGpuChoice DescribeAutomaticGpu(IReadOnlyList<ServingGpu> gpus) =>
        StrataRuntime.SelectAutomaticGpu(gpus) is { } automatic
            ? AutomaticGpu with { TotalMiB = automatic.TotalMiB, MaximumAutomaticTotalMiB = gpus.Max(gpu => gpu.TotalMiB) }
            : AutomaticGpu with { Details = "지원되는 NVIDIA GPU가 감지되지 않았습니다." };

    private async Task DetectServingGpusAsync()
    {
        var token = _monitorLifetime.Token;
        try
        {
            var gpus = await StrataRuntime.ReadServingGpusAsync(token);
            if (token.IsCancellationRequested)
                return;

            var auto = DescribeAutomaticGpu(gpus);
            var options = new List<ServingGpuChoice> { auto };
            options.AddRange(gpus.Select(gpu =>
            {
                string shortName = gpu.Name.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
                                           .Replace(" Laptop GPU", " Laptop", StringComparison.OrdinalIgnoreCase);
                return new ServingGpuChoice(gpu.Uuid, $"GPU {gpu.Index} · {shortName}",
                    $"{gpu.Name} · VRAM {gpu.TotalMiB / 1024d:0.#} GiB", gpu.TotalMiB);
            }));

            var previous = ServingGpuComboBox.SelectedItem as ServingGpuChoice;
            var choice = auto;
            if (previous is { Uuid: not null })
            {
                choice = options.FirstOrDefault(option => string.Equals(option.Uuid, previous.Uuid, StringComparison.OrdinalIgnoreCase))
                         ?? previous with { Available = false, TotalMiB = null, Details = "선택한 GPU가 현재 감지되지 않았습니다." };
                if (!choice.Available)
                    options.Add(choice);
            }

            if (!options.SequenceEqual(ServingGpuComboBox.Items.OfType<ServingGpuChoice>()))
            {
                _updatingServingGpuChoices = true;
                try
                {
                    ServingGpuComboBox.ItemsSource = options;
                    ServingGpuComboBox.SelectedItem = choice;
                }
                finally
                {
                    _updatingServingGpuChoices = false;
                }
            }

            if ((previous?.DefaultDraftOff ?? false) != choice.DefaultDraftOff)
                SelectDefaultDraft();
            UpdateSpeculativeDecodingTip(showOnLowVramSelection: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                   Win32Exception or JsonException)
        {
            if (!token.IsCancellationRequested)
                AppendLog($"서빙 GPU 목록 확인 실패 · {ex.Message}");
        }
    }

    private async void ServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stoppingServer || _preparingModel)
            return;
        if (_server is { } running)
        {
            _stoppingServer = true;
            _serverReady = false;
            UpdateServerControls();
            running.Dispose();
            if (running.Exit is { } exit)
                await exit;
            _server = null;
            _stoppingServer = false;
            AppendLog("DELTA MINI 서버를 중지했습니다.");
            UpdateServerControls();
            return;
        }
        if (_servingGpuRefresh is { IsCompleted: false } gpuRefresh)
        {
            await gpuRefresh;
            if (_monitorLifetime.IsCancellationRequested || _stoppingServer || _preparingModel || _server is not null)
                return;
        }

        string? selectedGpuUuid = (ServingGpuComboBox.SelectedItem as ServingGpuChoice)?.Uuid;
        DraftMode draft = SelectedDraft;
        var builtIn = ModelComboBox.SelectedItem as BuiltInModel;
        var model = builtIn is null ? ModelComboBox.SelectedItem as LocalModel : await PrepareBuiltInModelAsync(builtIn, draft);
        if (model is null)
            return;

        if (model.WithDraft(draft) is not { } launchModel)
        {
            AppendLog($"서버 시작 실패 · {model.Name}에서 선택한 초안기를 사용할 수 없습니다.");
            return;
        }
        var server = _server = new LocalModelServer(launchModel);
        var token = server.Token;
        UpdateServerControls();
        AppendLog($"서버 시작 · {builtIn?.Name ?? model.Name} · {launchModel.DraftLabel}");
        try
        {
            await server.StartAsync(selectedGpuUuid, line =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_server, server))
                        AppendLog(line);
                });
            });
            if (token.IsCancellationRequested || !ReferenceEquals(_server, server))
                return;
            _serverReady = true;
            AppendLog($"OpenAI API 준비 완료 · {server.ApiAddress.AbsoluteUri}");
            UpdateServerControls();
            int exitCode = await server.Exit!;
            if (ReferenceEquals(_server, server) && !_stoppingServer)
            {
                AppendLog($"DELTA MINI 서버가 종료되었습니다 (코드 {exitCode}).");
                ResetServer(server);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                   Win32Exception or TimeoutException or JsonException)
        {
            if (!ReferenceEquals(_server, server) || _stoppingServer)
                return;
            AppendLog($"서버 시작 실패 · {ex.Message}");
            ResetServer(server);
        }
    }

    private async Task<LocalModel?> PrepareBuiltInModelAsync(BuiltInModel model, DraftMode draft)
    {
        var token = _monitorLifetime.Token;
        _preparingModel = true;
        UpdateServerControls();
        try
        {
            var assets = model.AssetsFor(draft);
            if (assets.Any(asset => !asset.IsInstalled(BuiltInModels.Directory)))
            {
                var dialog = new ModelDownloadWindow(this, model.Name, assets, token);
                if (dialog.ShowDialog() != true)
                {
                    if (!token.IsCancellationRequested)
                        AppendLog($"모델 다운로드 취소 · {model.Name}");
                    return null;
                }
                AppendLog($"모델 다운로드 완료 · {model.Name}");
            }

            return await Task.Run(() => ModelInspection.Open(model.FilePath, token).Select(DraftChoice.Auto, null, null), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ModelInspection.IsReadError(ex))
        {
            if (!token.IsCancellationRequested)
                AppendLog($"모델 준비 실패 · {ex.Message}");
            return null;
        }
        finally
        {
            _preparingModel = false;
            if (!token.IsCancellationRequested)
                UpdateServerControls();
        }
    }

    private void ResetServer(LocalModelServer server)
    {
        server.Dispose();
        _server = null;
        _serverReady = false;
        UpdateServerControls();
    }

    private void BrowserButton_Click(object sender, RoutedEventArgs e)
    {
        if (_serverReady)
            OpenBrowser(LocalModelServer.Address.AbsoluteUri);
    }

    private async void HermesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!HermesButton.IsEnabled)
            return;
        var token = _monitorLifetime.Token;
        try
        {
            string? launcher = HermesEndpoint.FindLauncher();
            if (launcher is null)
            {
                if (OpenBrowser(HermesEndpoint.InstallPage))
                    AppendLog("Hermes 실행 파일을 찾지 못해 공식 설치 페이지를 열었습니다.");
                return;
            }
            if (!_serverReady || _server is not { } server)
            {
                AppendLog("Hermes 등록 · 모델 서버를 먼저 시작하세요.");
                return;
            }
            if (!server.OpenAiAliasReady)
            {
                AppendLog($"Hermes 등록 실패 · {LocalModelServer.OpenAiAddress.AbsoluteUri}에 연결할 수 없습니다.");
                return;
            }

            HermesButton.IsEnabled = false;
            AppendLog($"Hermes 등록 중 · {server.ModelId}");
            await HermesEndpoint.RegisterAsync(launcher, server.ModelId, server.Model.VisionEnabled, token);
            if (!token.IsCancellationRequested)
            {
                AppendLog($"Hermes 등록 완료 · DELTA MINI · {LocalModelServer.OpenAiAddress.AbsoluteUri}");
                AppendLog($"Hermes 모델 선택 · /model custom:{HermesEndpoint.Provider}:{server.ModelId}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or
                                   JsonException or InvalidOperationException or TimeoutException)
        {
            if (!token.IsCancellationRequested)
                AppendLog($"Hermes 등록 실패 · {ex.Message}");
        }
        finally
        {
            if (!token.IsCancellationRequested)
                HermesButton.IsEnabled = true;
        }
    }

    private bool OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Win32Exception ex)
        {
            AppendLog($"브라우저 열기 실패 · {ex.Message}");
            return false;
        }
    }

    private void UpdateServerControls()
    {
        if (ServerButton is null)
            return;
        bool active = _server is not null;
        ServerButton.Content = _preparingModel ? "모델 준비 중…" :
            _stoppingServer ? "중지 중…" : active ? (_serverReady ? "서버 중지" : "시작 취소") : "서버 시작";
        if (active && !_serverReady && !_stoppingServer)
        {
            ServerButton.SetResourceReference(BackgroundProperty, "RedBrush");
            ServerButton.SetResourceReference(BorderBrushProperty, "RedBrush");
        }
        else
        {
            ServerButton.ClearValue(BackgroundProperty);
            ServerButton.ClearValue(BorderBrushProperty);
        }
        bool canConfigure = !active && !_preparingModel;
        ServerButton.IsEnabled = !_stoppingServer && !_preparingModel &&
            (active || ModelComboBox.SelectedItem is LocalModel or BuiltInModel);
        BrowseModelButton.IsEnabled = ModelComboBox.IsEnabled = canConfigure;
        ServingGpuComboBox.IsEnabled = canConfigure;
        DraftComboBox.IsEnabled = canConfigure && DraftComboBox.Items.Count > 1;
        UpdateSpeculativeDecodingTip();
        BrowserButton.IsEnabled = _serverReady;
        OpenAiEndpointText.Text = _serverReady && _server is { } server ? server.ApiAddress.AbsoluteUri : "OpenAI API 대기 중";
        ServerIndicator.Fill = (Brush)FindResource(_serverReady ? "CyanBrush" : active || _preparingModel ? "YellowBrush" : "RedBrush");
        ServerStatusText.Text = _preparingModel ? "모델 준비 중" : _stoppingServer ? "서버 중지 중" :
            _serverReady ? $"127.0.0.1:{LocalModelServer.Port}" : active ? "모델 로딩 중" : "모델 미연결";
        UpdateChatControls();
    }

    private sealed record ServingGpuChoice(string? Uuid, string Name, string Details, int? TotalMiB = null,
        bool Available = true, int? MaximumAutomaticTotalMiB = null)
    {
        public bool DefaultDraftOff => (MaximumAutomaticTotalMiB ?? TotalMiB) is > 0 and <= LowVramMiB;
        public string Label => Available ? Name : $"{Name} · 사용 불가";
    }
}
