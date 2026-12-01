using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DELTA_mini;

public partial class ManualModelWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private ModelInspection? _inspection;
    private string? _manualDraft;
    private string? _manualVision;
    private bool _busy;
    private bool _closed;

    internal LocalModel? Selection { get; private set; }
    private DraftChoice Choice => (DraftChoice)Math.Max(0, DraftChoiceBox.SelectedIndex);

    internal ManualModelWindow(MainWindow owner, LocalModel? current)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        DraftChoiceBox.SelectedIndex = (int)(current?.Choice ?? DraftChoice.Auto);
        RefreshFields();
        if (current is not null)
            Loaded += async (_, _) => await ReadMainAsync(current.FilePath, current);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private async void PickMain_Click(object sender, RoutedEventArgs e)
    {
        string? path = Pick("본 모델 파일 선택", "본 모델 (*.gguf;*.strata)|*.gguf;*.strata",
            _inspection?.Path);
        if (path is not null)
            await ReadMainAsync(path, null);
    }

    private async Task ReadMainAsync(string path, LocalModel? current)
    {
        await ReadAsync("본 모델 헤더를 확인하는 중…", token =>
        {
            var inspection = ModelInspection.Open(path, token);
            string? draft = current?.ManualDraftPath;
            string? vision = current?.ManualVisionPath;
            if (draft is not null)
                ModelInspection.ValidateSidecar(draft, inspection.Path,
                    current!.Choice == DraftChoice.MtpFile ? ModelFeatures.Mtp : ModelFeatures.DFlash2, token);
            if (vision is not null)
                ModelInspection.ValidateSidecar(vision, inspection.Path, ModelFeatures.Vision, token);
            return (inspection, draft, vision);
        }, result =>
        {
            _inspection = result.inspection;
            DraftChoiceBox.SelectedIndex = (int)(current?.Choice ?? DraftChoice.Auto);
            _manualDraft = result.draft;
            _manualVision = result.vision;
        });
    }

    private void DraftChoiceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _manualDraft = null;
        if (Confirm is not null)
        {
            DialogStatus.Text = "";
            RefreshFields();
        }
    }

    private async void PickDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_inspection is not { } source || Choice is not (DraftChoice.MtpFile or DraftChoice.DFlash2File))
            return;
        bool mtp = Choice == DraftChoice.MtpFile;
        string? path = Pick(mtp ? "D-Spark/MTP 파일 선택" : "DFlash2 파일 선택", mtp
            ? "D-Spark/MTP 모델 (*.gguf;*.safetensors)|*.gguf;*.safetensors"
            : "DFlash2 모델 (*.safetensors)|*.safetensors",
            _manualDraft ?? source.Path);
        if (path is not null)
            await ReadSidecarAsync(path, source.Path, mtp ? ModelFeatures.Mtp : ModelFeatures.DFlash2,
                selected => _manualDraft = selected);
    }

    private async void PickVision_Click(object sender, RoutedEventArgs e)
    {
        if (_inspection is not { } source)
            return;
        string? path = Pick("비전 파일 선택", "비전 모델 (*.gguf;*.strata)|*.gguf;*.strata",
            _manualVision ?? source.Path);
        if (path is not null)
            await ReadSidecarAsync(path, source.Path, ModelFeatures.Vision, selected => _manualVision = selected);
    }

    private void ClearVision_Click(object sender, RoutedEventArgs e)
    {
        _manualVision = null;
        DialogStatus.Text = "";
        RefreshFields();
    }

    private Task ReadSidecarAsync(string path, string model, ModelFeatures role, Action<string> apply) =>
        ReadAsync("보조 파일 헤더를 확인하는 중…", token =>
        {
            ModelInspection.ValidateSidecar(path, model, role, token);
            return path;
        }, apply);

    private async Task ReadAsync<T>(string message, Func<CancellationToken, T> read, Action<T> apply)
    {
        var token = _lifetime.Token;
        _busy = true;
        DialogStatus.Text = message;
        RefreshFields();
        try
        {
            T result = await Task.Run(() => read(token), token);
            if (!_closed)
            {
                apply(result);
                DialogStatus.Text = "";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ModelInspection.IsReadError(ex))
        {
            if (!_closed)
                DialogStatus.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            if (!_closed)
                RefreshFields();
        }
    }

    private void RefreshFields()
    {
        var candidate = _inspection?.Select(Choice, _manualDraft, _manualVision);
        MainPath.Text = _inspection?.Path ?? "";
        MainPath.ToolTip = MainPath.Text;
        MainStatus.Text = candidate is null ? "GGUF 또는 Strata 파일을 선택하세요."
            : candidate.Info.ManifestUnavailable ? "Strata · 내장 기능을 확인할 매니페스트가 없습니다."
            : $"{candidate.FormatLabel} · {candidate.Info.Architecture}" +
              (candidate.Info.IsInkling && candidate.Info.NeedsUnifiedLoader ? " · 단일 GPU 옵션 --layer-split off" : "");

        bool manualDraft = Choice is DraftChoice.MtpFile or DraftChoice.DFlash2File;
        bool canPickDraft = candidate?.Info.IsInkling == true &&
            (Choice != DraftChoice.MtpFile || candidate.Info.Format == ModelFormat.Gguf);
        bool draftReady = _manualDraft is not null && _manualDraft == candidate?.DraftPath;
        string? draftPath = manualDraft ? _manualDraft : candidate?.DraftPath;
        DraftFileRow.Visibility = manualDraft || draftPath is not null ? Visibility.Visible : Visibility.Collapsed;
        DraftPath.Text = draftPath ?? "";
        DraftPath.ToolTip = DraftPath.Text;
        PickDraft.Visibility = manualDraft ? Visibility.Visible : Visibility.Collapsed;
        DraftStatus.Text = candidate is null ? "본 모델 선택 후 초안 기능을 확인합니다."
            : manualDraft && !candidate.Info.IsInkling ? "별도 초안 파일은 Inkling 본 모델에서 선택할 수 있습니다."
            : manualDraft && !canPickDraft ? "별도 D-Spark/MTP 파일은 Inkling GGUF에서 선택할 수 있습니다."
            : manualDraft && !draftReady ? "별도 초안 파일을 선택하세요."
            : candidate.DraftLabel;
        VisionPath.Text = candidate?.VisionPath ?? "";
        VisionPath.ToolTip = VisionPath.Text;
        VisionStatus.Text = candidate is null ? "본 모델 선택 후 비전 기능을 확인합니다."
            : candidate.VisionLabel;

        PickMain.IsEnabled = !_busy;
        DraftChoiceBox.IsEnabled = _inspection is not null && !_busy;
        PickDraft.IsEnabled = DraftChoiceBox.IsEnabled && canPickDraft;
        PickVision.IsEnabled = DraftChoiceBox.IsEnabled;
        ClearVision.IsEnabled = DraftChoiceBox.IsEnabled && _manualVision is not null;
        Confirm.IsEnabled = DraftChoiceBox.IsEnabled && (!manualDraft || draftReady);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _inspection is null)
            return;
        LocalModel model = _inspection.Select(Choice, _manualDraft, _manualVision);
        if (!File.Exists(model.FilePath) ||
            (Choice is DraftChoice.MtpFile or DraftChoice.DFlash2File && (_manualDraft is null || model.DraftPath != _manualDraft)) ||
            (model.DraftPath is not null && !File.Exists(model.DraftPath)) ||
            (model.VisionPath is not null && !File.Exists(model.VisionPath)))
        {
            DialogStatus.Text = "선택한 모델 파일이 이동되었거나 없습니다. 파일을 다시 지정하세요.";
            return;
        }

        Selection = model;
        DialogResult = true;
    }

    private string? Pick(string title, string filter, string? previous)
    {
        var picker = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
            InitialDirectory = previous is null ? "" : Path.GetDirectoryName(previous) ?? ""
        };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }
}
