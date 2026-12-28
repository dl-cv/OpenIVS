using System;
using System.Collections.Generic;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DLCV.SequenceGraph;
using OpenCvSharp;
using OpenIVS2.Acceptance;
using OpenIVS2.Controls;
using OpenIVS2.Models;
using OpenIVS2.Services;

namespace OpenIVS2
{
    public partial class MainWindow : System.Windows.Window
    {
        private sealed class CameraCardControls
        {
            public InteractiveImageViewer Viewer;
            public TextBlock TitleText;
            public Border StatusBorder;
            public TextBlock StatusText;
            public TextBlock FlowTimeText;
        }

        private readonly FlowTimingTracker _flowTiming = new FlowTimingTracker();
        private readonly bool _acceptanceMode;
        private readonly SettingsService _settingsService = new SettingsService();
        private readonly WindowsStartupService _startupService = new WindowsStartupService();
        private readonly ObservableCollection<string> _logs = new ObservableCollection<string>();
        private readonly Dictionary<string, CameraCardControls> _cameraCards = new Dictionary<string, CameraCardControls>(StringComparer.OrdinalIgnoreCase);
        private readonly ImageSaveService _imageSaveService = new ImageSaveService();
        private readonly ProductionLogService _productionLogService = new ProductionLogService();
        private readonly RuntimeLogService _runtimeLogService = new RuntimeLogService();
        private AppSettings _settings;
        private SequenceHost _host;
        private OpenIvsCameraResourceFactory _cameraFactory;
        private IAiFlowRunner _flowRunner;
        private IModbusClient _modbus;
        private UiDisplaySink _displaySink;
        private CancellationTokenSource _plcCancellation;
        private Task _plcTask;
        private bool _running;
        private bool _openingSettings;
        private bool _closing;
        private bool _closeConfirmed;
        private int _cycleErrorPending;
        private bool? _modbusConnected;
        private int _totalCount;
        private int _okCount;
        private int _ngCount;

        public MainWindow(bool acceptanceMode = false)
        {
            InitializeComponent();
            _acceptanceMode = acceptanceMode;
            _settings = _settingsService.Load();
            _runtimeLogService.Configure(_settings);
            LogList.ItemsSource = _logs;
            BuildCameraGrid();
        }

        internal int TotalCount { get { return _totalCount; } }
        internal int OkCount { get { return _okCount; } }
        internal int NgCount { get { return _ngCount; } }
        internal int CameraCardCount { get { return _cameraCards.Count; } }
        internal int CameraGridRows { get { return CameraGrid.Rows; } }
        internal int CameraGridColumns { get { return CameraGrid.Columns; } }
        internal bool IsRunning { get { return _running; } }
        internal bool SettingsAvailable { get { return SettingsButton.IsEnabled; } }
        internal Brush SettingsButtonBrushForAcceptance { get { return SettingsButton.Background; } }
        internal int MainToolbarButtonCount { get { return MainToolbar.Children.Count; } }
        internal string ProductDisplayName { get { return ProductNameText.Text; } }
        internal bool IsModbusWaiting { get { return _modbusConnected == false; } }
        internal bool BrandLogoKeepsAspectRatio
        {
            get { return double.IsNaN(BrandLogo.Width) && BrandLogo.Height == 44 && BrandLogo.Stretch == Stretch.Uniform; }
        }
        internal string OverallResultHeader { get { return OverallResultHeaderText.Text; } }
        internal int VisibleCameraImageCount { get { return _cameraCards.Values.Count(x => x.Viewer.HasImage); } }
        internal int BufferedCameraImageCount { get { return _displaySink != null ? _displaySink.GetImagesSnapshot().Count : 0; } }
        internal InteractiveImageViewer GetCameraViewerForAcceptance(string slot)
        {
            CameraCardControls card;
            return _cameraCards.TryGetValue(slot, out card) ? card.Viewer : null;
        }
        internal Brush GetCameraStatusBrushForAcceptance(string slot)
        {
            CameraCardControls card;
            return _cameraCards.TryGetValue(slot, out card) ? card.StatusBorder.Background : null;
        }
        internal Brush OverallResultBrushForAcceptance { get { return OverallResultCard.Background; } }
        internal string GetCameraTitleForAcceptance(string slot)
        {
            CameraCardControls card;
            return _cameraCards.TryGetValue(slot, out card) ? card.TitleText.Text : null;
        }
        internal static string FormatCameraState(CameraResourceState state)
        {
            return state == CameraResourceState.Opened ? "READY" : "NOT READY";
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Log("info", "system", "OpenIVS 2026 已启动");
            if (ShouldStartAutomatically(_acceptanceMode))
            {
                SynchronizeStartupRegistration(false);
                try { await StartSystemAsync(); }
                catch (Exception ex) { ShowError("启动失败", ex); }
                return;
            }
            try
            {
                var success = await AcceptanceRunner.RunAsync(this);
                Application.Current.Shutdown(success ? 0 : 1);
            }
            catch (Exception ex)
            {
                Log("error", "acceptance", ex.ToString());
                Application.Current.Shutdown(1);
            }
        }

        private async void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_openingSettings) return;
            _openingSettings = true;
            SettingsButton.IsEnabled = false;
            try
            {
                var window = new SettingsWindow(
                    _settings,
                    () => StartSystemAsync(),
                    () => StopSystemAsync(),
                    () => TriggerCycleAsync("manual"),
                    () => _running,
                    () => _running && !IsTcpPlcMode()) { Owner = this };
                if (window.ShowDialog() == true)
                {
                    var restartAfterSave = _running;
                    if (restartAfterSave) await StopSystemAsync();
                    _settings = window.WorkingSettings;
                    _settingsService.Save(_settings);
                    _runtimeLogService.Configure(_settings);
                    SynchronizeStartupRegistration(true);
                    BuildCameraGrid();
                    Log("info", "settings", "设置已保存");
                    if (restartAfterSave) await StartSystemAsync();
                }
            }
            catch (Exception ex)
            {
                ShowError("应用设置失败", ex);
            }
            finally
            {
                _openingSettings = false;
                SettingsButton.IsEnabled = true;
            }
        }

        internal static bool ShouldStartAutomatically(bool acceptanceMode)
        {
            return !acceptanceMode;
        }

        private void SynchronizeStartupRegistration(bool showError)
        {
            try
            {
                _startupService.SetEnabled(_settings.StartWithWindows);
                Log("info", "startup", _settings.StartWithWindows ? "已启用开机自启动" : "已关闭开机自启动");
            }
            catch (Exception ex)
            {
                Log("error", "startup", "更新开机自启动失败: " + ex.Message);
                if (showError)
                {
                    MessageBox.Show("设置已保存，但更新 Windows 开机自启动失败：" + ex.Message,
                        "开机自启动", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private async void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_closeConfirmed) return;
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            try
            {
                await StopSystemAsync();
            }
            catch (Exception ex)
            {
                Log("error", "system", "关闭软件时释放资源失败: " + ex.Message);
            }
            finally
            {
                _closeConfirmed = true;
                await Dispatcher.BeginInvoke(new Action(Close));
            }
        }

        internal void ApplySettingsForAcceptance(AppSettings settings)
        {
            _settings = settings.Clone();
            BuildCameraGrid();
        }

        internal Task StartForAcceptanceAsync(IAiFlowRunner flowRunner, IModbusClient modbus)
        {
            return StartSystemAsync(flowRunner, modbus);
        }

        internal Task StopForAcceptanceAsync()
        {
            return StopSystemAsync();
        }

        internal void SetAcceptanceLogPath(string path)
        {
            _runtimeLogService.ConfigureFile(path);
        }

        internal List<Dictionary<string, object>> GetLifecycleEvents()
        {
            return _host != null && _host.Executor != null
                ? _host.Executor.GetEventsSnapshot()
                : new List<Dictionary<string, object>>();
        }

        internal void CaptureScreenshot(string path)
        {
            UpdateLayout();
            var width = Math.Max(1, (int)ActualWidth);
            var height = Math.Max(1, (int)ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(this);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            using (var stream = File.Create(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
        }

        private async Task StartSystemAsync(IAiFlowRunner flowRunnerOverride = null, IModbusClient modbusOverride = null)
        {
            if (_running) return;
            ValidateSettings(flowRunnerOverride != null);
            SetBusy(true, "正在加载相机与模型...");
            try
            {
                var missingCameras = await Task.Run(() => CameraStartupCheck.FindMissing(
                    _settings.EnabledCameras(), OpenIvsCameraResourceFactory.EnumerateCameraIds));
                if (missingCameras.Count > 0)
                {
                    foreach (var camera in missingCameras)
                        SetCameraStatus(camera.Slot, "NOT READY", Brushes.Red);
                    CameraIndicator.Fill = Brushes.Red;
                    StatusText.Text = "相机未连接，请检查连接或修改设置后重新启动";
                    var message = "未找到以下相机：" + Environment.NewLine +
                        string.Join(Environment.NewLine, missingCameras.Select(x => x.Name + "（" +
                            (string.IsNullOrWhiteSpace(x.CameraId) ? "未指定ID" : x.CameraId) + "）")) +
                        Environment.NewLine + Environment.NewLine +
                        "本次检测未启动，程序将保持打开。请检查相机连接，或在设置中禁用/更换相机后重新启动检测。";
                    Log("warn", "camera", message);
                    MessageBox.Show(message, "相机未连接", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var graph = SequenceGraphBuilder.Build(_settings);
                SaveRuntimeSequence(graph);
                var deviceIds = _settings.EnabledCameras()
                    .GroupBy(x => x.ModelPath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => x.First().DeviceId, StringComparer.OrdinalIgnoreCase);
                _flowRunner = flowRunnerOverride ?? new DlcvFlowRunner(deviceIds) { ModelCallCompleted = _flowTiming.RecordModelCall };
                _modbus = modbusOverride ?? CreateModbusClient();
                _cameraFactory = new OpenIvsCameraResourceFactory();
                _displaySink = new UiDisplaySink(Dispatcher, UpdateCameraFrame);
                _host = new SequenceHost();
                _host.LoadWithoutStart(graph, _flowRunner, _displaySink, _modbus, LoadImage, Log);
                _host.Executor.CameraFactory = _cameraFactory;
                _host.Executor.ModbusEnabled = true;
                _host.Executor.TriggerCompleted = OnTriggerCompletedAsync;
                _host.Executor.TriggerFailed = OnTriggerFailedAsync;
                _host.Executor.ProgressSink = OnProgress;
                _host.Executor.CameraStateChanged = OnCameraStateChanged;
                _host.Executor.ModbusStateChanged = OnModbusStateChanged;
                _modbusConnected = null;
                if (IsTcpPlcMode())
                {
                    PlcIndicator.Fill = Brushes.DarkOrange;
                    StatusText.Text = "正在连接 Modbus TCP";
                }
                await Task.Run(() => _host.Start());
                _running = true;
                SettingsButton.IsEnabled = true;
                SettingsButton.Background = new SolidColorBrush(Color.FromRgb(96, 125, 139));
                CameraIndicator.Fill = Brushes.Green;
                ModelIndicator.Fill = Brushes.Green;
                StatusText.Text = IsTcpPlcMode() && _modbusConnected != true
                    ? "等待 Modbus TCP 连接"
                    : "系统运行中";
                Log("info", "system", "相机与模型加载完成，系统进入运行状态");
                if (IsTcpPlcMode())
                {
                    PlcIndicator.Fill = _modbusConnected == true ? Brushes.Green : Brushes.DarkOrange;
                    Log("info", "plc", "运行时序已启动 Modbus TCP 后台监听 " + _settings.TcpHost + ":" + _settings.TcpPort +
                        "，拍照寄存器=" + _settings.PhotoRegister);
                }
                else if (_settings.UsePlc) StartPlcPolling();
                else PlcIndicator.Fill = Brushes.Gray;
            }
            catch
            {
                await StopSystemAsync();
                throw;
            }
            finally
            {
                SetBusy(false, null);
            }
        }

        private void SaveRuntimeSequence(SequenceGraphDocument graph)
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime_sequence.json");
            File.WriteAllText(path, SequenceGraphLoader.ToJson(graph, true));
            Log("info", "sequence", "运行时序已保存: " + path);
        }

        private IModbusClient CreateModbusClient()
        {
            if (_settings.UsePlc && string.Equals(_settings.PlcMode, "tcp", StringComparison.OrdinalIgnoreCase))
                return new TcpModbusClient();
            if (_settings.UsePlc && string.Equals(_settings.PlcMode, "serial", StringComparison.OrdinalIgnoreCase))
                return new SerialModbusClient(_settings);
            return new MockModbusClient();
        }

        private bool IsTcpPlcMode()
        {
            return _settings.UsePlc && string.Equals(_settings.PlcMode, "tcp", StringComparison.OrdinalIgnoreCase);
        }

        private async Task StopSystemAsync()
        {
            if (_plcCancellation != null)
            {
                _plcCancellation.Cancel();
                try { if (_plcTask != null) await _plcTask; } catch (OperationCanceledException) { }
                _plcCancellation.Dispose();
                _plcCancellation = null;
                _plcTask = null;
            }
            if (_host != null)
            {
                try
                {
                    _host.RequestStop();
                    await _host.WaitForIdleAsync();
                    await Task.Run(() => _host.Stop());
                }
                catch (Exception ex) { Log("warn", "system", "停止时序时发生错误: " + ex.Message); }
                _host = null;
            }
            var disposableRunner = _flowRunner as IDisposable;
            if (disposableRunner != null)
            {
                try { disposableRunner.Dispose(); } catch { }
            }
            _flowRunner = null;
            if (_modbus != null)
            {
                try { _modbus.Close(); } catch { }
                _modbus = null;
            }
            _cameraFactory = null;
            _displaySink = null;
            _modbusConnected = null;
            _running = false;
            _flowTiming.Reset();
            SettingsButton.IsEnabled = true;
            PlcIndicator.Fill = Brushes.Gray;
            CameraIndicator.Fill = Brushes.Gray;
            ModelIndicator.Fill = Brushes.Gray;
            StatusText.Text = "系统已停止";
        }

        private void StartPlcPolling()
        {
            _plcCancellation = new CancellationTokenSource();
            var token = _plcCancellation.Token;
            _plcTask = Task.Run(async () =>
            {
                var edge = new RisingEdgeTracker();
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!_modbus.Connect(null, 0, (byte)_settings.DeviceId))
                            throw new InvalidOperationException("PLC 连接失败");
                        SetIndicator(PlcIndicator, Brushes.Green);
                        var value = _modbus.ReadHoldingRegister(_settings.PhotoRegister);
                        if (edge.Sample(value, _settings.TriggerValue))
                            await TriggerCycleAsync("plc");
                    }
                    catch (Exception ex)
                    {
                        SetIndicator(PlcIndicator, Brushes.Red);
                        Log("error", "plc", ex.Message);
                    }
                    await Task.Delay(_settings.PollIntervalMs, token);
                }
            }, token);
        }

        private async Task TriggerCycleAsync(string source)
        {
            var host = _host;
            if (!_running || host == null) return;
            try
            {
                SetStatus("检测周期执行中");
                var triggerId = await host.TriggerAsync("trigger", new Dictionary<string, object>
                {
                    { "source", source },
                    { "photo_reg", _settings.PhotoRegister }
                });
                if (triggerId == null) Log("warn", "trigger", "已有周期运行，本次触发未重复统计");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("error", "trigger", ex.Message); }
        }

        private Task OnTriggerCompletedAsync()
        {
            var evaluation = ResultEvaluator.Evaluate(_settings, _host.Executor.LastResults);
            var saved = new List<string>();
            Dispatcher.Invoke(() =>
            {
                CommitCycle(evaluation);
                try
                {
                    var visualizations = _settings.SaveVisualizationImages ? GetVisualizationSnapshot(evaluation) : null;
                    saved = _imageSaveService.SaveCycle(
                        _settings, evaluation.Ok, _displaySink.GetImagesSnapshot(), visualizations);
                }
                catch (Exception ex)
                {
                    Log("error", "save", "保存周期图片失败: " + ex.Message);
                }
            });
            if (saved.Count > 0) Log("info", "save", "已保存 " + saved.Count + " 张周期图片");
            ReleaseCycleObjects(_host.Executor.LastResults);
            return Task.CompletedTask;
        }

        private Dictionary<string, BitmapSource> GetVisualizationSnapshot(CycleEvaluation evaluation)
        {
            var images = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            var isJpegVisualization = string.Equals(
                ImageSaveService.NormalizeVisualizationExtension(_settings.VisualizationImageFormat),
                "jpg",
                StringComparison.Ordinal);
            var detectedSlots = new HashSet<string>(
                (evaluation.Cameras ?? new List<CameraCycleResult>())
                    .Where(x => x.DetectionCount > 0)
                    .Select(x => x.Slot),
                StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _cameraCards)
            {
                if (!detectedSlots.Contains(pair.Key)) continue;
                var visualization = isJpegVisualization
                    ? pair.Value.Viewer.RenderVisualizationForJpeg()
                    : pair.Value.Viewer.RenderVisualization();
                if (visualization != null) images[pair.Key] = visualization;
            }
            return images;
        }

        private Task OnTriggerFailedAsync(SequenceTriggerFailure failure)
        {
            try { _modbus.WriteSingleRegister(_settings.PhotoRegister, _settings.ClearValue); }
            catch (Exception ex) { Log("error", "plc_clear", "失败后再次清零 PLC 未成功: " + ex.Message); }
            Dispatcher.Invoke(() =>
            {
                var evaluation = new CycleEvaluation
                {
                    Ok = false,
                    Cameras = _settings.EnabledCameras().Select(x => new CameraCycleResult
                    {
                        Slot = x.Slot,
                        Ok = false,
                        Reason = string.Equals("run_" + x.Slot, failure.FailureNodeId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals("wait_" + x.Slot, failure.FailureNodeId, StringComparison.OrdinalIgnoreCase)
                            ? failure.Exception.Message : "周期失败"
                    }).ToList()
                };
                CommitCycle(evaluation);
                SetStatus("检测失败：" + failure.Exception.GetBaseException().Message);
            });
            Log("error", failure.FailureNodeId ?? "sequence", failure.Exception.Message);
            ReleaseCycleObjects(failure.Results);
            QueueCycleError(failure);
            return Task.CompletedTask;
        }

        private void QueueCycleError(SequenceTriggerFailure failure)
        {
            if (_closing || _acceptanceMode || Dispatcher.HasShutdownStarted) return;
            if (Interlocked.CompareExchange(ref _cycleErrorPending, 1, 0) != 0) return;
            try
            {
                // 不在失败回调中等待模态窗口，保证周期能结束、释放资源和触发锁。
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_closing || !_running) return;
                        var camera = _settings.EnabledCameras().FirstOrDefault(x =>
                            string.Equals("wait_" + x.Slot, failure.FailureNodeId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals("run_" + x.Slot, failure.FailureNodeId, StringComparison.OrdinalIgnoreCase));
                        var location = camera == null ? failure.FailureNodeId :
                            camera.Name + "（" + camera.Slot + "，ID: " + camera.CameraId + "）";
                        var error = failure.Exception.GetBaseException();
                        var message = "检测失败：" + location + Environment.NewLine + error.Message;
                        if (camera != null && error is TimeoutException &&
                            string.Equals("wait_" + camera.Slot, failure.FailureNodeId, StringComparison.OrdinalIgnoreCase))
                            message += Environment.NewLine + "取图超时：" + camera.FrameTimeoutMs + " ms；" +
                                (camera.SoftwareTrigger ? "软件触发" : "连续采集") +
                                "。请检查相机连接、供电及采集状态。";
                        message += Environment.NewLine + "本次检测已记为 NG，程序不会退出；排除问题后可重新触发检测。";
                        MessageBox.Show(this, message, "检测失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    finally { Interlocked.Exchange(ref _cycleErrorPending, 0); }
                }));
            }
            catch
            {
                Interlocked.Exchange(ref _cycleErrorPending, 0);
                throw;
            }
        }

        private static void ReleaseCycleObjects(Dictionary<string, object> results)
        {
            if (results == null) return;
            foreach (var value in results.Values)
            {
                var mat = value as Mat;
                if (mat != null)
                {
                    mat.Dispose();
                    continue;
                }
                var bitmap = value as System.Drawing.Bitmap;
                if (bitmap != null)
                {
                    bitmap.Dispose();
                    continue;
                }
                if (value == null) continue;
                var samplesProperty = value.GetType().GetProperty("SampleResults");
                var samples = samplesProperty != null ? samplesProperty.GetValue(value, null) as IEnumerable : null;
                if (samples == null) continue;
                foreach (var sample in samples)
                {
                    if (sample == null) continue;
                    var objectsProperty = sample.GetType().GetProperty("Results");
                    var objects = objectsProperty != null ? objectsProperty.GetValue(sample, null) as IEnumerable : null;
                    if (objects == null) continue;
                    foreach (var item in objects)
                    {
                        if (item == null) continue;
                        var maskProperty = item.GetType().GetProperty("Mask");
                        var mask = maskProperty != null ? maskProperty.GetValue(item, null) as Mat : null;
                        if (mask != null) mask.Dispose();
                    }
                }
            }
        }

        private void CommitCycle(CycleEvaluation evaluation)
        {
            _totalCount++;
            if (evaluation.Ok) _okCount++; else _ngCount++;
            TotalCountText.Text = _totalCount.ToString();
            OkCountText.Text = _okCount.ToString();
            NgCountText.Text = _ngCount.ToString();
            YieldText.Text = (_totalCount == 0 ? 0 : _okCount * 100.0 / _totalCount).ToString("0.00") + "%";
            OverallResultText.Text = evaluation.Ok ? "OK" : "NG";
            var okBrush = (Brush)FindResource("SuccessBrush");
            OverallResultCard.Background = evaluation.Ok ? okBrush : new SolidColorBrush(Color.FromRgb(244, 67, 54));
            OverallIndicator.Fill = evaluation.Ok ? okBrush : Brushes.Red;
            CycleDetailText.Text = string.Join("  ", evaluation.Cameras.Select(x => x.Slot + ":" + (x.Ok ? "OK" : "NG")));
            foreach (var item in evaluation.Cameras) SetCameraStatus(item.Slot, item.Ok ? "OK" : "NG", item.Ok ? okBrush : Brushes.Red);
            StatusText.Text = "周期完成：" + (evaluation.Ok ? "OK" : "NG");
            Log("info", "result", "周期总结果=" + (evaluation.Ok ? "OK" : "NG") + "，" + CycleDetailText.Text);
            try
            {
                var productionPath = _productionLogService.Append(_settings, DateTime.Now, evaluation);
                if (!string.IsNullOrWhiteSpace(productionPath)) Log("debug", "production", "生产日志已追加: " + productionPath);
            }
            catch (Exception ex)
            {
                Log("error", "production", "写入生产日志失败: " + ex.Message);
            }
        }

        private void UpdateCameraFrame(string windowId, BitmapSource image, object result)
        {
            var slot = windowId != null && windowId.StartsWith("WIN_", StringComparison.OrdinalIgnoreCase) ? windowId.Substring(4) : windowId;
            CameraCardControls card;
            if (slot != null && _cameraCards.TryGetValue(slot, out card))
            {
                card.Viewer.SetFrame(image, result);
                SetCameraStatus(slot, "已更新", Brushes.DodgerBlue);
            }
        }

        private void OnProgress(string type, string evt, string nodeId, string nodeType)
        {
            // 节点完成时取已记录的模型调用耗时，不使用节点事件之间的时间差。
            var elapsedMs = _flowTiming.OnProgress(evt, nodeId, nodeType);
            if (nodeType == "run_flow" && nodeId != null && nodeId.StartsWith("run_", StringComparison.Ordinal))
            {
                string text = null;
                if (elapsedMs.HasValue) text = "模型调用：" + elapsedMs.Value.ToString("0.0") + " ms";
                else if (evt == "node_started") text = "模型调用：执行中";
                else if (evt == "node_completed") text = "模型调用：-- ms";
                else if (evt == "node_failed") text = "模型调用：失败";
                else if (evt == "node_cancelled") text = "模型调用：已取消";
                if (text != null)
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        CameraCardControls card;
                        if (_cameraCards.TryGetValue(nodeId.Substring(4), out card)) card.FlowTimeText.Text = text;
                    }));
            }
            if (evt == "trigger_started")
            {
                if (Dispatcher.CheckAccess()) ClearCycleDisplay();
                else Dispatcher.Invoke(new Action(ClearCycleDisplay));
            }
            if (evt == "node_started" || evt == "node_failed" || type == "completed")
                Log(evt == "node_failed" ? "error" : "debug", nodeId, evt ?? type);
        }

        private void ClearCycleDisplay()
        {
            if (_displaySink != null) _displaySink.Clear();
            foreach (var card in _cameraCards.Values)
            {
                card.Viewer.ClearFrame();
                card.FlowTimeText.Text = "模型调用：-- ms";
                card.StatusText.Text = "等待画面";
                card.StatusBorder.Background = Brushes.Gray;
            }
            OverallResultText.Text = "检测中";
            OverallResultCard.Background = new SolidColorBrush(Color.FromRgb(84, 110, 122));
            OverallIndicator.Fill = Brushes.DodgerBlue;
            CycleDetailText.Text = "等待本周期画面";
            StatusText.Text = "检测周期执行中";
        }

        private void OnCameraStateChanged(ResourceItem resource, CameraResourceState state)
        {
            var slot = resource.Id.StartsWith("CAM_", StringComparison.OrdinalIgnoreCase) ? resource.Id.Substring(4) : resource.Id;
            var brush = state == CameraResourceState.Opened ? Brushes.Green : state == CameraResourceState.Failed ? Brushes.Red : Brushes.Orange;
            Dispatcher.BeginInvoke(new Action(() => SetCameraStatus(slot, FormatCameraState(state), brush)));
        }

        private void OnModbusStateChanged(bool connected, string message)
        {
            _modbusConnected = connected;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_running && _host == null) return;
                PlcIndicator.Fill = connected ? Brushes.Green : Brushes.DarkOrange;
                if (!connected)
                    StatusText.Text = string.IsNullOrWhiteSpace(message) ? "等待 Modbus TCP 连接" : message;
                else if (StatusText.Text.IndexOf("Modbus TCP", StringComparison.OrdinalIgnoreCase) >= 0)
                    StatusText.Text = "系统运行中";
            }));
        }

        private object LoadImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("虚拟相机图片不存在", path);
            var image = Cv2.ImRead(path, ImreadModes.Unchanged);
            if (image.Empty())
            {
                image.Dispose();
                throw new InvalidDataException("虚拟相机图片无法解码: " + path);
            }
            return image;
        }

        private void BuildCameraGrid()
        {
            CameraGrid.Children.Clear();
            _cameraCards.Clear();
            var cameras = _settings.EnabledCameras();
            var count = Math.Max(1, cameras.Count);
            CameraGrid.Rows = count <= 3 ? 1 : 2;
            CameraGrid.Columns = count == 1 ? 1 : count == 2 ? 2 : count == 3 ? 3 : count == 4 ? 2 : 3;
            foreach (var camera in cameras) CameraGrid.Children.Add(CreateCameraCard(camera));
        }

        private UIElement CreateCameraCard(CameraSettings camera)
        {
            var viewer = new InteractiveImageViewer();
            var statusText = new TextBlock { Text = "待机", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold };
            var statusBorder = new Border { Background = Brushes.Gray, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), Child = statusText };
            var header = new Grid { Margin = new Thickness(4, 2, 4, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var flowTimeText = new TextBlock
            {
                Text = "模型调用：-- ms", FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 10, 0)
            };
            var titleText = new TextBlock { Text = camera.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(38, 50, 56)), VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(titleText);
            Grid.SetColumn(flowTimeText, 1);
            header.Children.Add(flowTimeText);
            Grid.SetColumn(statusBorder, 2);
            header.Children.Add(statusBorder);
            var imageBorder = new Border { Background = new SolidColorBrush(Color.FromRgb(25, 31, 35)), CornerRadius = new CornerRadius(5), Child = viewer };
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(header);
            Grid.SetRow(imageBorder, 1);
            grid.Children.Add(imageBorder);
            var border = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(7), Margin = new Thickness(5), Padding = new Thickness(8), BorderBrush = new SolidColorBrush(Color.FromRgb(224, 230, 233)), BorderThickness = new Thickness(1), Child = grid };
            _cameraCards[camera.Slot] = new CameraCardControls { Viewer = viewer, TitleText = titleText, StatusBorder = statusBorder, StatusText = statusText, FlowTimeText = flowTimeText };
            return border;
        }

        private void SetCameraStatus(string slot, string text, Brush brush)
        {
            CameraCardControls card;
            if (!_cameraCards.TryGetValue(slot, out card)) return;
            card.StatusText.Text = text;
            card.StatusBorder.Background = brush;
        }

        private void ValidateSettings(bool mockFlow)
        {
            var cameras = _settings.EnabledCameras();
            if (cameras.Count < 1 || cameras.Count > 6) throw new InvalidOperationException("启用相机数量必须为 1 到 6 台");
            foreach (var camera in cameras)
            {
                if (string.Equals(camera.Mode, "virtual", StringComparison.OrdinalIgnoreCase) && !File.Exists(camera.VirtualImagePath))
                    throw new FileNotFoundException(camera.Name + " 的虚拟图片不存在", camera.VirtualImagePath);
                if (!mockFlow && !File.Exists(camera.ModelPath))
                    throw new FileNotFoundException(camera.Name + " 的模型不存在", camera.ModelPath);
            }
            if (string.IsNullOrWhiteSpace(_settings.SaveDirectory)) throw new InvalidOperationException("图片保存目录不能为空");
        }

        private void SetBusy(bool busy, string status)
        {
            SettingsButton.IsEnabled = !busy;
            if (!string.IsNullOrWhiteSpace(status)) StatusText.Text = status;
        }

        private void SetStatus(string status)
        {
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = status));
        }

        private void SetIndicator(System.Windows.Shapes.Ellipse indicator, Brush brush)
        {
            Dispatcher.BeginInvoke(new Action(() => indicator.Fill = brush));
        }

        private void Log(string level, string source, string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level.ToUpperInvariant() + "] [" + source + "] " + message;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _logs.Add(line);
                while (_logs.Count > 500) _logs.RemoveAt(0);
                if (_logs.Count > 0) LogList.ScrollIntoView(_logs[_logs.Count - 1]);
            }));
            _runtimeLogService.WriteLine(line);
        }

        private void ShowError(string title, Exception ex)
        {
            Log("error", "ui", title + ": " + ex.Message);
            MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
