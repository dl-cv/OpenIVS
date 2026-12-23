using System;
using System.Threading;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using dlcv_infer_csharp;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using static dlcv_infer_csharp.Utils;
using DLCV;
using System.Text;
using Newtonsoft.Json;
using System.Threading.Tasks;

namespace DlcvDemo
{
    public partial class MainWindow : Form
    {
        private readonly UiTestOptions uiTestOptions;
        private bool environmentCheckRunning;
        private const int JsonPreviewCharacterLimit = 32768;
        private bool savingJson;
        private JObject jsonExportCheck;
        private ContextMenuStrip languageMenu;
        internal int UiTestExitCode { get; private set; }

        // 设备映射表：设备名称 -> 设备ID
        private Dictionary<string, int> deviceNameToIdMap = new Dictionary<string, int>();

        /// <summary>
        /// 获取当前选中的设备ID
        /// </summary>
        /// <returns>设备ID，如果没有选中则返回-1</returns>
        private int GetSelectedDeviceId()
        {
            if (comboBox1.SelectedItem == null)
            {
                return -1; // 默认使用CPU
            }

            string selectedDeviceName = comboBox1.SelectedItem.ToString();
            if (deviceNameToIdMap.ContainsKey(selectedDeviceName))
            {
                return deviceNameToIdMap[selectedDeviceName];
            }

            return -1; // 默认使用CPU
        }

        public MainWindow() : this(null)
        {
        }

        internal MainWindow(UiTestOptions options)
        {
            uiTestOptions = options;
            UiTestExitCode = options == null ? 0 : 1;
            InitializeComponent();
            PressureTestRunner.LocalizeText = I18n.T;
            using (var iconStream = typeof(MainWindow).Assembly.GetManifestResourceStream("DlcvDemo.MainWindow.ico"))
            {
                Icon = new System.Drawing.Icon(iconStream);
            }
            Shown += MainWindow_Shown;
            DpiChanged += MainWindow_DpiChanged;
        }

        protected override bool ShowWithoutActivation => uiTestOptions != null && !uiTestOptions.InteractiveDialogs;

        private void Form1_Load(object sender, EventArgs e)
        {
            if (uiTestOptions == null)
            {
                Properties.Settings.UpgradeIfNeeded(Properties.Settings.Default);
            }
            I18n.Initialize();
            if (uiTestOptions?.Language != null)
            {
                I18n.SetLanguage(uiTestOptions.Language, persist: false);
            }
            UpdateWindowSizeLimits(DeviceDpi, Screen.FromControl(this).WorkingArea);
            ConfigureResultPanel((int)Math.Round(380 * DeviceDpi / 96.0));
            TopMost = false;
            I18n.ApplyTo(this);
            UpdateWindowTitle();
            RefreshDynamicTexts();
            UpdateControlSizesForDpi();
        }

        private void UpdateWindowTitle()
        {
            Text = I18n.T("C# 测试程序") + " v" + CliRunner.GetVersion();
        }

        private void EnsureLanguageMenu()
        {
            if (languageMenu != null)
            {
                return;
            }
            languageMenu = new ContextMenuStrip(components);
            foreach (I18n.LanguageOption option in I18n.SupportedLanguages)
            {
                var item = new ToolStripMenuItem(option.Label)
                {
                    Tag = option.Code,
                };
                item.Click += LanguageMenuItem_Click;
                languageMenu.Items.Add(item);
            }
        }

        private void LanguageMenuItem_Click(object sender, EventArgs e)
        {
            var item = sender as ToolStripMenuItem;
            string languageCode = item?.Tag as string;
            if (string.IsNullOrEmpty(languageCode))
            {
                return;
            }
            I18n.SetLanguage(languageCode, persist: true);
            I18n.ApplyTo(this);
            UpdateWindowTitle();
            RefreshDynamicTexts();
            UpdateControlSizesForDpi();
        }

        private void button_language_Click(object sender, EventArgs e)
        {
            EnsureLanguageMenu();
            foreach (ToolStripItem item in languageMenu.Items)
            {
                var menuItem = item as ToolStripMenuItem;
                if (menuItem != null)
                {
                    menuItem.Checked = string.Equals(menuItem.Tag as string, I18n.CurrentLanguage, StringComparison.Ordinal);
                }
            }
            languageMenu.Show(button_language, new System.Drawing.Point(0, button_language.Height));
        }

        private void UpdateLanguageButton()
        {
            button_language.Text = I18n.GetLanguageButtonText(I18n.CurrentLanguage) + " ▾";
        }

        private void UpdateResultViewButton()
        {
            button_result_view.Text = showJsonResult ? I18n.T("汇总") : "JSON";
            button_result_view.Enabled = !string.IsNullOrEmpty(lastSummaryText) || !string.IsNullOrEmpty(lastJsonText);
            button_save_json.Enabled = !savingJson && !string.IsNullOrEmpty(lastJsonText);
        }

        private void button_result_view_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(lastSummaryText) && string.IsNullOrEmpty(lastJsonText))
            {
                return;
            }
            showJsonResult = !showJsonResult;
            ApplyResultView();
        }

        private void ApplyResultView()
        {
            if (showJsonResult)
            {
                richTextBox1.Text = string.IsNullOrEmpty(lastJsonText)
                    ? I18n.T("暂无 JSON 数据")
                    : BuildJsonPreview(lastJsonText);
            }
            else
            {
                richTextBox1.Text = string.IsNullOrEmpty(lastSummaryText)
                    ? I18n.T("暂无汇总数据")
                    : lastSummaryText;
            }
            UpdateResultViewButton();
        }

        private static string BuildJsonPreview(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length <= JsonPreviewCharacterLimit)
            {
                return json;
            }
            // 大量 mask 坐标会拖慢原生文本框的排版和选择，仅限制预览，保留完整导出内容。
            int length = JsonPreviewCharacterLimit;
            if (char.IsHighSurrogate(json[length - 1]))
            {
                length--;
            }
            return json.Substring(0, length) + Environment.NewLine + "……";
        }

        private void ClearResultData()
        {
            lastSummaryText = null;
            lastJsonText = null;
            UpdateResultViewButton();
        }

        private async Task SaveJsonToPathAsync(string path)
        {
            string json = lastJsonText;
            if (string.IsNullOrEmpty(json))
            {
                throw new InvalidOperationException(I18n.T("暂无 JSON 数据"));
            }
            if (PathsEqual(path, model_path) || PathsEqual(path, image_path))
            {
                throw new IOException(I18n.T("JSON 文件不能覆盖模型或图片。"));
            }
            await Task.Run(() => File.WriteAllText(path, json, new UTF8Encoding(false)));
        }

        private async void button_save_json_Click(object sender, EventArgs e)
        {
            if (savingJson || string.IsNullOrEmpty(lastJsonText))
            {
                return;
            }
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = I18n.T("保存 JSON");
                dialog.Filter = "JSON (*.json)|*.json";
                dialog.DefaultExt = "json";
                dialog.AddExtension = true;
                dialog.RestoreDirectory = true;
                dialog.FileName = string.IsNullOrEmpty(image_path) ? "result.json" : Path.GetFileNameWithoutExtension(image_path) + ".json";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                savingJson = true;
                UpdateResultViewButton();
                try
                {
                    await SaveJsonToPathAsync(dialog.FileName);
                    if (!IsDisposed && !Disposing)
                    {
                        MessageBox.Show(this, I18n.T("JSON 已保存：") + Environment.NewLine + dialog.FileName, I18n.T("保存 JSON"));
                    }
                }
                catch (Exception ex)
                {
                    if (!IsDisposed && !Disposing)
                    {
                        ReportError(I18n.T("保存 JSON 失败"), ex);
                    }
                }
                finally
                {
                    savingJson = false;
                    if (!IsDisposed && !Disposing)
                    {
                        UpdateResultViewButton();
                    }
                }
            }
        }

        // 语言切换后重算不受字典快照控制的动态文本。
        private void RefreshDynamicTexts()
        {
            UpdateLanguageButton();
            UpdateResultViewButton();
            if (pressureTestRunner != null && pressureTestRunner.IsRunning)
            {
                if (isConsistencyTestMode)
                {
                    button_consistency_test.Text = I18n.T("停止");
                }
                else
                {
                    button_thread_test.Text = I18n.T("停止");
                }
            }
            else
            {
                button_thread_test.Text = I18n.T("多线程测试");
                button_consistency_test.Text = I18n.T("一致性测试");
            }
        }

        private void ConfigureResultPanel(int desiredWidth)
        {
            splitContainerMain.Panel1MinSize = (int)Math.Round(240 * DeviceDpi / 96.0);
            splitContainerMain.Panel2MinSize = (int)Math.Round(360 * DeviceDpi / 96.0);
            int maximum = splitContainerMain.Width - splitContainerMain.SplitterWidth - splitContainerMain.Panel2MinSize;
            splitContainerMain.SplitterDistance = Math.Max(splitContainerMain.Panel1MinSize, Math.Min(desiredWidth, maximum));
        }

        private void UpdateWindowSizeLimits(int dpi, System.Drawing.Rectangle workingArea)
        {
            MinimumSize = new System.Drawing.Size(
                (int)Math.Round(1040 * dpi / 96.0),
                (int)Math.Round(500 * dpi / 96.0));
            MaximumSize = workingArea.Size;
        }

        private void MainWindow_DpiChanged(object sender, DpiChangedEventArgs e)
        {
            int resultWidth = (int)Math.Round(splitContainerMain.SplitterDistance * (double)e.DeviceDpiNew / e.DeviceDpiOld);
            UpdateWindowSizeLimits(e.DeviceDpiNew, Screen.FromRectangle(e.SuggestedRectangle).WorkingArea);
            // 等框架完成本次 DPI 缩放后，再设置按当前 DPI 计算的布局尺寸。
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && !Disposing)
                {
                    ConfigureResultPanel(resultWidth);
                    UpdateControlSizesForDpi();
                }
            }));
        }

        private void UpdateControlSizesForDpi()
        {
            if (topCard == null || IsDisposed || Disposing)
            {
                return;
            }
            float scale = DeviceDpi / 96F;
            int leftButtonWidth = (int)Math.Round(104 * scale);
            int rightCol0Width = (int)Math.Round(132 * scale);
            int rightCol1Width = (int)Math.Round(96 * scale);
            int rightCol2Width = (int)Math.Round(104 * scale);
            int numericWidth = (int)Math.Round(80 * scale);
            int margin = (int)Math.Round(8 * scale);
            topLayout.SuspendLayout();
            leftOpsTable.SuspendLayout();
            rightOpsTable.SuspendLayout();
            foreach (Control control in leftOpsTable.Controls)
            {
                if (control is Button && control != button_load_model)
                {
                    control.Width = leftButtonWidth;
                }
            }
            foreach (Control control in rightOpsTable.Controls)
            {
                if (control is Button && control != button_open_image)
                {
                    if (control == button_language || control == button_save_img || control == button_check_environment)
                    {
                        control.Width = rightCol0Width;
                    }
                    else if (control == button_free_all_model || control == button_get_model_info)
                    {
                        control.Width = rightCol2Width;
                    }
                    else
                    {
                        control.Width = rightCol1Width;
                    }
                }
            }
            // 跨列按钮也须更新宽度，否则 AutoSize 列会保留旧宽度并被父容器裁切。
            button_load_model.Width = 2 * leftButtonWidth + margin;
            button_open_image.Width = rightCol1Width + rightCol2Width + margin;
            leftOpsTable.Width = 2 * (leftButtonWidth + margin);
            rightOpsTable.Width = rightCol0Width + rightCol1Width + rightCol2Width + 3 * margin;
            numericUpDown_batch_size.Width = numericWidth;
            numericUpDown_threshold.Width = numericWidth;
            numericUpDown_num_thread.Width = numericWidth;
            topLayout.ColumnStyles[1].Width = 16 * scale;
            topLayout.ColumnStyles[3].Width = 16 * scale;
            leftOpsTable.ResumeLayout(true);
            rightOpsTable.ResumeLayout(true);
            topLayout.ResumeLayout(true);
        }

        private void MainWindow_Shown(object sender, EventArgs e)
        {
            if (uiTestOptions?.TestMode == "dog-info")
            {
                BeginInvoke(new Action(RunDogInfoUiTest));
                return;
            }
            if (uiTestOptions?.TestMode == "model-dialog")
            {
                BeginInvoke(new Action(RunModelDialogTest));
                return;
            }
            Thread thread = new Thread(InitializeDeviceAndUiTest);
            thread.IsBackground = true;
            thread.Start();
        }

        private void RunOnUiThread(Action action)
        {
            if (IsDisposed || Disposing || !IsHandleCreated)
            {
                return;
            }
            try
            {
                if (InvokeRequired)
                {
                    Invoke(action);
                }
                else
                {
                    action();
                }
            }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated)
            {
                // 窗口关闭后不再更新控件。
            }
        }

        private void InitializeDeviceAndUiTest()
        {
            Exception deviceInfoError = null;
            try
            {
                GetDeviceInfo();
            }
            catch (Exception ex)
            {
                deviceInfoError = ex;
            }
            finally
            {
                CompleteDeviceInitialization(deviceInfoError);
            }
        }

        private void CompleteDeviceInitialization(Exception deviceInfoError)
        {
            if (IsDisposed || Disposing || !IsHandleCreated)
            {
                return;
            }
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing)
                    {
                        return;
                    }
                    if (deviceInfoError != null)
                    {
                        richTextBox1.Text += "\n" + I18n.T("设备信息读取失败：") + deviceInfoError.Message;
                    }
                    if (uiTestOptions != null)
                    {
                        RunUiTest();
                    }
                }));
            }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated)
            {
                // 窗口关闭后无需继续设备初始化回调。
            }
        }

        private void GetDeviceInfo()
        {
            Thread.Sleep(1);
            JObject device_info = Utils.GetGpuInfo();

            // 启动时先做一次加密狗检测：都没有则只展示结果、不加载推理 DLL
            JObject allDogInfo = QueryAllDogInfo();
            bool hasDog = HasAnyDog(allDogInfo);

            RunOnUiThread(delegate
            {
                // 清空现有项目和映射表
                comboBox1.Items.Clear();
                deviceNameToIdMap.Clear();

                // 按设备ID从小到大排列：OpenVINO(-2)、CPU(-1)、GPU(0...)
                comboBox1.Items.Add("OpenVINO");
                deviceNameToIdMap["OpenVINO"] = -2;
                comboBox1.Items.Add("CPU");
                deviceNameToIdMap["CPU"] = -1;

                // 添加GPU设备
                bool hasGpu = false;
                if (device_info.GetValue("code").ToString() == "0")
                {
                    int gpuIndex = 0;
                    foreach (var item in device_info.GetValue("devices"))
                    {
                        string deviceName = item["device_name"].ToString();
                        comboBox1.Items.Add(deviceName);
                        deviceNameToIdMap[deviceName] = gpuIndex; // GPU设备名称对应device_id = 0, 1, 2...
                        gpuIndex++;
                        hasGpu = true;
                    }
                }
                else
                {
                    // 如果获取GPU信息失败，在richTextBox1中显示错误信息
                    richTextBox1.Text = I18n.T("GPU信息获取失败：") + "\n" + device_info.ToString();
                }

                // 默认选择第一个显卡，如果没有显卡则选择CPU
                if (hasGpu)
                {
                    comboBox1.SelectedIndex = 2; // 选择第一个GPU
                }
                else
                {
                    comboBox1.SelectedIndex = 1; // 选择CPU
                }

                // 仅在检测不到加密狗时，把检测结果显示到界面提醒用户
                if (!hasDog)
                {
                    richTextBox1.Text = FormatDogInfoText(allDogInfo, prependNoDogHint: true);
                }
            });

            if (!hasDog)
            {
                return;
            }

            // 检测到加密狗后再加载对应推理 DLL，并保持最高时钟
            try
            {
                var info = Utils.GetDeviceInfo();
                Console.WriteLine(info.ToString());
                DllLoader.Instance.dlcv_keep_max_clock?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetDeviceInfo/keep_max_clock failed: " + ex.Message);
            }
        }

        private static JObject QueryAllDogInfo()
        {
            try
            {
                return sntl_admin_csharp.DogUtils.GetAllDogInfo();
            }
            catch
            {
                return new JObject
                {
                    ["sentinel"] = new JObject { ["devices"] = new JArray(), ["features"] = new JArray() },
                    ["virbox"] = new JObject { ["devices"] = new JArray(), ["features"] = new JArray() }
                };
            }
        }

        private static bool HasAnyDog(JObject allInfo)
        {
            JObject sentinel = allInfo["sentinel"] as JObject ?? new JObject();
            JObject virbox = allInfo["virbox"] as JObject ?? new JObject();
            JArray sentinelDevices = sentinel["devices"] as JArray ?? new JArray();
            JArray sentinelFeatures = sentinel["features"] as JArray ?? new JArray();
            JArray virboxDevices = virbox["devices"] as JArray ?? new JArray();
            JArray virboxFeatures = virbox["features"] as JArray ?? new JArray();
            return sentinelDevices.Count > 0 || sentinelFeatures.Count > 0
                || virboxDevices.Count > 0 || virboxFeatures.Count > 0;
        }

        internal static string FormatDogInfoText(JObject allInfo, bool prependNoDogHint)
        {
            JObject sentinel = allInfo["sentinel"] as JObject ?? new JObject { ["devices"] = new JArray(), ["features"] = new JArray() };
            JObject virbox = allInfo["virbox"] as JObject ?? new JObject { ["devices"] = new JArray(), ["features"] = new JArray() };
            JArray sentinelDevices = sentinel["devices"] as JArray ?? new JArray();
            JArray sentinelFeatures = sentinel["features"] as JArray ?? new JArray();
            JArray virboxDevices = virbox["devices"] as JArray ?? new JArray();
            JArray virboxFeatures = virbox["features"] as JArray ?? new JArray();

            string text = string.Join(
                "\r\n\r\n",
                FormatDogListSection(I18n.T("Sentinel加密狗ID"), sentinelDevices),
                FormatDogFeatureSection(I18n.T("Sentinel加密狗特性"), sentinelFeatures),
                FormatDogListSection(I18n.T("Virbox加密狗ID"), virboxDevices),
                FormatDogFeatureSection(I18n.T("Virbox加密狗特性"), virboxFeatures));

            if (prependNoDogHint)
            {
                text = I18n.T("未检测到加密狗") + "\r\n\r\n" + text;
            }
            return text;
        }

        private static string FormatDogListSection(string title, JArray items)
        {
            JArray list = items ?? new JArray();
            return title + string.Format(I18n.T("（{0}个）："), list.Count) + "\r\n" + ToTextBoxNewlines(list.ToString(Formatting.Indented));
        }

        private static string FormatDogFeatureSection(string title, JArray features)
        {
            var counts = new SortedDictionary<long, int>();
            foreach (JToken feature in features)
            {
                long id = feature.Value<long>();
                counts.TryGetValue(id, out int count);
                counts[id] = count + 1;
            }

            var lines = new List<string> { title + string.Format(I18n.T("（{0}个）："), features.Count) };
            foreach (var pair in counts)
            {
                lines.Add(string.Format(I18n.T("{0}：{1}个"), pair.Key, pair.Value));
            }
            return string.Join("\r\n", lines);
        }

        private static string ToTextBoxNewlines(string text)
        {
            return (text ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace("\r", "\n")
                .Replace("\n", "\r\n");
        }

        /// <summary>
        /// 「检查加密狗」按钮：查询并显示 Sentinel/Virbox 信息。
        /// </summary>
        private void ShowDogInfo()
        {
            JObject allInfo = QueryAllDogInfo();
            bool noDog = !HasAnyDog(allInfo);
            richTextBox1.Text = FormatDogInfoText(allInfo, prependNoDogHint: noDog);
        }

        private dynamic model;
        private string model_path;
        private string image_path;
        private int batch_size = 1;
        private string lastSummaryText;
        private string lastJsonText;
        private string modelInfoText;
        private string modelInfoAfterInferText;
        private bool showJsonResult;
        private PressureTestRunner pressureTestRunner;
        private System.Windows.Forms.Timer updateTimer;
        private dynamic baselineJsonResult = null;
        private volatile bool shouldStopPressureTest = false;
        private bool isConsistencyTestMode = false; // 控制是否进行一致性测试
        private bool isCurrentFlowModel = false; // 当前是否为流程模型(dvst/dvso)

        private string WithLoadedModelPath(string infoText)
        {
            if (string.IsNullOrWhiteSpace(model_path))
            {
                return infoText;
            }
            return I18n.T("模型: ") + model_path + Environment.NewLine + infoText;
        }

        private string BuildPressureTestText(string statistics)
        {
            int threadCount = pressureTestRunner == null
                ? (int)numericUpDown_num_thread.Value
                : pressureTestRunner.ThreadCount;
            var sb = new StringBuilder();
            sb.AppendLine(I18n.T("模型: ") + model_path);
            sb.AppendLine(I18n.T("图片: ") + image_path);
            sb.AppendLine(string.Format(I18n.T("线程数: {0}"), threadCount));
            sb.AppendLine(string.Format(I18n.T("批量大小: {0}"), batch_size));
            sb.AppendLine();
            sb.Append(statistics);
            return sb.ToString();
        }

        private void DisposeCurrentModel()
        {
            try
            {
                var disposable = model as IDisposable;
                disposable?.Dispose();
            }
            catch (Exception ex)
            {
                // 不要因为释放失败影响后续加载
                Console.WriteLine("Dispose model failed: " + ex.Message);
            }
            finally
            {
                model = null;
            }
        }

        private void button_loadmodel_Click(object sender, EventArgs e)
        {
            OpenFileDialog openFileDialog = new OpenFileDialog();
            openFileDialog.RestoreDirectory = true;

            openFileDialog.Filter = I18n.T("AI模型 (*.dvt;*.dvo;*.dvst;*.dvso)") + "|*.dvt;*.dvo;*.dvst;*.dvso|" + I18n.T("所有文件 (*.*)") + "|*.*";
            openFileDialog.Title = I18n.T("选择模型");
            try
            {
                openFileDialog.InitialDirectory = Path.GetDirectoryName(Properties.Settings.Default.LastModelPath);
                openFileDialog.FileName = Path.GetFileName(Properties.Settings.Default.LastModelPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
            }

            if (openFileDialog.ShowDialog(this) == DialogResult.OK)
            {
                try
                {
                    LoadModelFromPath(openFileDialog.FileName, null, true);
                }
                catch (Exception ex)
                {
                    ReportError(I18n.T("加载模型失败"), ex);
                }
            }
        }

        private void LoadModelFromPath(string selectedFilePath, int? deviceOverride, bool saveLastPath)
        {
            string ext = Path.GetExtension(selectedFilePath) ?? "";
            if (ext.Equals(".dvsp", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(I18n.T("不支持 .dvsp 模型推理"));
            ClearResultData();
            if (saveLastPath)
            {
                Properties.Settings.Default.LastModelPath = selectedFilePath;
                Properties.Settings.Default.Save();
            }
            isCurrentFlowModel =
                ext.Equals(".dvst", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dvso", StringComparison.OrdinalIgnoreCase);
            if (model != null)
            {
                DisposeCurrentModel();
            }
            bool rpc_mode = false;
            try
            {
                rpc_mode = this.checkBox_rpc_mode != null && this.checkBox_rpc_mode.Checked;
            }
            catch { }

            model = new Model(selectedFilePath, deviceOverride ?? GetSelectedDeviceId(), rpc_mode);
            model_path = selectedFilePath;
            button_getmodelinfo_Click(this, EventArgs.Empty);
            JObject cachedInfo = model.GetCachedModelInfo();
            JObject infoNode = cachedInfo != null ? (cachedInfo["model_info"] as JObject ?? cachedInfo) : null;
            // 加载新模型时恢复保存阈值，避免沿用上一个模型或控件的初始值。
            numericUpDown_threshold.ValueChanged -= numericUpDown_threshold_ValueChanged;
            try
            {
                numericUpDown_threshold.Value = (decimal)CliRunner.ResolveModelThreshold(cachedInfo);
            }
            finally
            {
                numericUpDown_threshold.ValueChanged += numericUpDown_threshold_ValueChanged;
            }
            string taskType = infoNode != null ? infoNode["task_type"]?.ToString() : null;
            imagePanel1.LabelDisplayMode = string.Equals(taskType, "OCR", StringComparison.OrdinalIgnoreCase)
                ? ImageViewer.LabelTextMode.CategoryOnly
                : ImageViewer.LabelTextMode.CategoryAndScore;
        }

		private void button_infer_json_Click(object sender, EventArgs e)
		{
			ClearResultData();
			try
			{
				if (model == null)
				{
					MessageBox.Show(I18n.T("请先加载模型文件！"));
					return;
				}
				if (image_path == null)
				{
					MessageBox.Show(I18n.T("请先选择图片文件！"));
					return;
				}

				Mat image = ImageFileReader.Read(image_path);
				if (image.Empty())
				{
					Console.WriteLine("图像解码失败！");
					return;
				}
				JObject data = new JObject();
				data["threshold"] = (float)numericUpDown_threshold.Value;
				data["with_mask"] = true;

				Mat inferImage = PrepareImageForModelInput(image);
				try
				{
					var json = model.InferOneOutJson(inferImage, data);
					lastJsonText = JsonConvert.SerializeObject(json, Formatting.Indented);
					showJsonResult = true;
					ApplyResultView();
				}
				finally
				{
					if (!object.ReferenceEquals(inferImage, image))
					{
						inferImage.Dispose();
					}
				}
			}
			catch (Exception ex)
			{
				ReportError(I18n.T("推理JSON失败"), ex);
			}
		}

        private void button_getmodelinfo_Click(object sender, EventArgs e)
        {
            if (model == null)
            {
                MessageBox.Show(I18n.T("请先加载模型文件！"));
                return;
            }
            JObject result = model.GetModelInfo();
            string infoText = result.ContainsKey("model_info")
                ? result["model_info"].ToString()
                : result.ToString();
            richTextBox1.Text = WithLoadedModelPath(WithCudaMemoryInfo(infoText));
        }

        // 模型信息前显示当前显存占用，便于确认模型加载和释放后的显存变化。
        private string WithCudaMemoryInfo(string infoText)
        {
            int deviceId = GetSelectedDeviceId();
            uint deviceIndex = deviceId >= 0 ? (uint)deviceId : 0u;
            return CudaMemoryInfo.Describe(deviceIndex) + Environment.NewLine + infoText;
        }

        private void button_openimage_Click(object sender, EventArgs e)
        {
            if (model == null)
            {
                MessageBox.Show(I18n.T("请先加载模型文件！"));
                return;
            }
            OpenFileDialog openFileDialog = new OpenFileDialog();

            openFileDialog.Filter = I18n.T("图片文件 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tiff;*.tif)") + "|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tiff;*.tif|" + I18n.T("所有文件 (*.*)") + "|*.*";
            openFileDialog.Title = I18n.T("选择图片文件");

            try
            {
                openFileDialog.InitialDirectory = Path.GetDirectoryName(Properties.Settings.Default.LastImagePath);
                openFileDialog.FileName = Path.GetFileName(Properties.Settings.Default.LastImagePath);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
            }
            if (openFileDialog.ShowDialog(this) == DialogResult.OK)
            {
                OpenImageFromPath(openFileDialog.FileName, true);
            }
        }

        private void OpenImageFromPath(string selectedImagePath, bool saveLastPath)
        {
            image_path = selectedImagePath;
            if (saveLastPath)
            {
                Properties.Settings.Default.LastImagePath = image_path;
                Properties.Settings.Default.Save();
            }
            button_infer_Click(this, EventArgs.Empty);
        }

        private async void RunUiTest()
        {
            try
            {
                foreach (string deviceName in comboBox1.Items)
                {
                    if (deviceNameToIdMap.TryGetValue(deviceName, out int deviceId) && deviceId == uiTestOptions.DeviceId)
                    {
                        comboBox1.SelectedItem = deviceName;
                        break;
                    }
                }
                imagePanel1.LabelFontScale = uiTestOptions.LabelFontScale;
                imagePanel1.ShowBbox = uiTestOptions.ShowBbox;
                numericUpDown_batch_size.Value = uiTestOptions.BatchSize;
                numericUpDown_num_thread.Value = uiTestOptions.ThreadCount;
                buttonLayoutCheck = RunButtonLayoutUiChecks();
                if (uiTestOptions.WindowSize.HasValue)
                {
                    var workArea = Screen.FromControl(this).WorkingArea;
                    var requested = uiTestOptions.WindowSize.Value;
                    if (requested.Width + Width - ClientSize.Width > workArea.Width - 40
                        || requested.Height + Height - ClientSize.Height > workArea.Height - 40)
                        throw new ArgumentOutOfRangeException("window-size", "验证窗口超出显示器工作区。");
                    ClientSize = requested;
                    Location = new System.Drawing.Point(workArea.Left + 20, workArea.Top + 20);
                    PerformLayout();
                }
                WriteUiTestResult("started", null);

                if (uiTestOptions.InteractiveDialogs)
                {
                    button_loadmodel_Click(this, EventArgs.Empty);
                }
                else
                {
                    LoadModelFromPath(uiTestOptions.ModelPath, uiTestOptions.DeviceId, false);
                }
                if (model == null)
                {
                    throw new InvalidOperationException(I18n.T("模型加载失败: ") + richTextBox1.Text);
                }
                if (!richTextBox1.Text.Contains("CUDA"))
                {
                    throw new InvalidOperationException(I18n.T("模型信息未显示显存占用: ") + richTextBox1.Text);
                }
                modelInfoText = richTextBox1.Text;
                if (uiTestOptions.InteractiveDialogs
                    && !PathsEqual(model_path, uiTestOptions.ModelPath))
                {
                    throw new InvalidOperationException(I18n.T("文件对话框选择的模型与预期不一致: ") + model_path);
                }

                if (uiTestOptions.HasThreshold)
                {
                    numericUpDown_threshold.Value = uiTestOptions.Threshold;
                }
                WriteUiTestResult("model_loaded", null);
                await Task.Delay(600);

                if (string.Equals(uiTestOptions.TestMode, "model-info", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrWhiteSpace(uiTestOptions.ImagePath))
                {
                    button_getmodelinfo_Click(this, EventArgs.Empty);
                    modelInfoText = richTextBox1.Text;
                    SaveUiTestScreenshot();
                    UiTestExitCode = 0;
                    WriteUiTestResult("passed", null);
                    return;
                }

                if (uiTestOptions.InteractiveDialogs)
                {
                    button_openimage_Click(this, EventArgs.Empty);
                }
                else
                {
                    OpenImageFromPath(uiTestOptions.ImagePath, false);
                }
                if (uiTestOptions.InteractiveDialogs
                    && !PathsEqual(image_path, uiTestOptions.ImagePath))
                {
                    throw new InvalidOperationException(I18n.T("文件对话框选择的图片与预期不一致: ") + image_path);
                }
                if (string.Equals(uiTestOptions.TestMode, "pressure", StringComparison.OrdinalIgnoreCase))
                {
                    StartPressureTest(false);
                    if (pressureTestRunner == null || !pressureTestRunner.IsRunning)
                    {
                        throw new InvalidOperationException(I18n.T("压力测试未启动。"));
                    }
                    await Task.Delay(uiTestOptions.PressureDurationMs);
                    StopPressureTest();
                    UpdatePressureStatisticsText();
                    string pressureText = richTextBox1.Text ?? string.Empty;
                    string modelPrefix = I18n.T("模型: ");
                    string imagePrefix = I18n.T("图片: ");
                    string threadLine = string.Format(I18n.T("线程数: {0}"), uiTestOptions.ThreadCount);
                    string batchLine = string.Format(I18n.T("批量大小: {0}"), uiTestOptions.BatchSize);
                    string statisticsTitle = I18n.T("压力测试统计:");
                    string maximumLatencyPrefix = I18n.T("最大延迟: {0:F2}ms").Split('{')[0];
                    int modelIndex = pressureText.IndexOf(modelPrefix, StringComparison.Ordinal);
                    int imageIndex = pressureText.IndexOf(imagePrefix, StringComparison.Ordinal);
                    int threadIndex = pressureText.IndexOf(threadLine, StringComparison.Ordinal);
                    int batchIndex = pressureText.IndexOf(batchLine, StringComparison.Ordinal);
                    int statisticsIndex = pressureText.IndexOf(statisticsTitle, StringComparison.Ordinal);
                    int maximumLatencyIndex = pressureText.IndexOf(maximumLatencyPrefix, StringComparison.Ordinal);
                    if (!(modelIndex >= 0
                        && imageIndex > modelIndex
                        && threadIndex > imageIndex
                        && batchIndex > threadIndex
                        && statisticsIndex > batchIndex
                        && maximumLatencyIndex > statisticsIndex))
                    {
                        throw new InvalidOperationException(I18n.T("界面未生成压力测试统计: ") + pressureText);
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(lastSummaryText)
                        || !lastSummaryText.Contains(I18n.T("推理结果: ")))
                    {
                        throw new InvalidOperationException(I18n.T("界面未生成推理结果: ") + richTextBox1.Text);
                    }
                    string batchLine = string.Format(I18n.T("批量大小: {0}"), uiTestOptions.BatchSize);
                    if (!lastSummaryText.Contains(batchLine)
                        || lastSummaryText.Contains("batch_size:"))
                    {
                        throw new InvalidOperationException(I18n.T("界面未生成批量大小提示: ") + lastSummaryText);
                    }
                    if (string.IsNullOrWhiteSpace(lastJsonText))
                    {
                        throw new InvalidOperationException(I18n.T("界面未生成 JSON 结果: ") + richTextBox1.Text);
                    }
                    if (uiTestOptions.TestMode == "infer-json")
                    {
                        button_infer_json_Click(this, EventArgs.Empty);
                        if (string.IsNullOrEmpty(lastJsonText))
                        {
                            throw new InvalidOperationException(richTextBox1.Text);
                        }
                    }
                    if (string.Equals(uiTestOptions.ResultView, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        showJsonResult = true;
                        ApplyResultView();
                    }
                    if (uiTestOptions.SaveJsonPath != null)
                    {
                        jsonExportCheck = await RunJsonResultUiChecksAsync();
                    }
                    if (string.Equals(uiTestOptions.TestMode, "model-info", StringComparison.OrdinalIgnoreCase))
                    {
                        button_getmodelinfo_Click(this, EventArgs.Empty);
                        modelInfoAfterInferText = richTextBox1.Text;
                    }
                }

                await Task.Yield();
                if (uiTestOptions.ViewRegion.HasValue)
                    imagePanel1.FocusImageRegion(uiTestOptions.ViewRegion.Value);
                Refresh();
                SaveUiTestScreenshot();
                UiTestExitCode = 0;
                WriteUiTestResult("passed", null);
            }
            catch (Exception ex)
            {
                UiTestExitCode = 1;
                richTextBox1.Text = I18n.T("自动 UI 测试失败") + "\n" + ex;
                try
                {
                    WriteUiTestResult("failed", ex);
                }
                catch (Exception outputError) when (outputError is IOException || outputError is UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("自动 UI 测试结果写入失败：" + outputError.Message);
                    Console.Error.WriteLine(ex);
                }
            }
            finally
            {
                await Task.Yield();
                Refresh();
                if (UiTestExitCode == 0 && uiTestOptions.CaptureDelayMs > 0)
                {
                    await Task.Delay(uiTestOptions.CaptureDelayMs);
                }
                Close();
            }
        }

        private void SaveUiTestScreenshot()
        {
            if (string.IsNullOrWhiteSpace(uiTestOptions.ScreenshotPath))
            {
                return;
            }
            string path = Path.GetFullPath(uiTestOptions.ScreenshotPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var bitmap = new System.Drawing.Bitmap(Width, Height))
            {
                DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, Width, Height));
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }

        private void WriteUiTestResult(string status, Exception error)
        {
            string outputPath = Path.GetFullPath(uiTestOptions.OutputPath);
            string outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }
            var result = new JObject
            {
                ["status"] = status,
                ["ok"] = status == "passed",
                ["model"] = model_path ?? uiTestOptions.ModelPath,
                ["image"] = image_path ?? uiTestOptions.ImagePath,
                ["threshold"] = numericUpDown_threshold.Value,
                ["model_info"] = model?.GetCachedModelInfo(),
                ["threshold_explicit"] = uiTestOptions.HasThreshold,
                ["device"] = uiTestOptions.DeviceId,
                ["interactive_dialogs"] = uiTestOptions.InteractiveDialogs,
                ["window_title"] = Text,
                ["ui_framework"] = "WinForms",
                ["screenshot"] = uiTestOptions.ScreenshotPath,
                ["result_view"] = uiTestOptions.ResultView,
                ["view_region"] = uiTestOptions.ViewRegion.HasValue
                    ? JToken.FromObject(new[] { uiTestOptions.ViewRegion.Value.X, uiTestOptions.ViewRegion.Value.Y,
                        uiTestOptions.ViewRegion.Value.Width, uiTestOptions.ViewRegion.Value.Height }) : null,
                ["json_export_check"] = jsonExportCheck,
                ["button_layout_check"] = buttonLayoutCheck,
                ["test_mode"] = uiTestOptions.TestMode,
                ["batch_size"] = uiTestOptions.BatchSize,
                ["thread_count"] = uiTestOptions.ThreadCount,
                ["pressure_duration_ms"] = uiTestOptions.PressureDurationMs,
                ["result_text"] = richTextBox1.Text ?? string.Empty,
                ["model_info_text"] = modelInfoText,
                ["model_info_text_after_infer"] = modelInfoAfterInferText,
                ["error"] = error == null ? null : error.ToString()
            };
            string temporaryPath = outputPath + ".tmp";
            File.WriteAllText(temporaryPath, result.ToString(Formatting.Indented), new UTF8Encoding(false));
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
            File.Move(temporaryPath, outputPath);
        }

        private void numericUpDown_threshold_ValueChanged(object sender, EventArgs e)
        {
            if (model == null || string.IsNullOrEmpty(image_path) || !File.Exists(image_path))
            {
                return;
            }
            if (pressureTestRunner != null && pressureTestRunner.IsRunning)
            {
                return;
            }

            button_infer_Click(sender, e);
        }

        private void resultTextWordWrapMenuItem_Click(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;
            if (menuItem == null)
            {
                return;
            }

            bool wordWrapEnabled = menuItem.Checked;
            richTextBox1.WordWrap = wordWrapEnabled;
            richTextBox1.ScrollBars = wordWrapEnabled ? ScrollBars.Vertical : ScrollBars.Both;
        }

        private void button_infer_Click(object sender, EventArgs e)
        {
            ClearResultData();
            try
            {
                if (model == null)
                {
                    MessageBox.Show(I18n.T("请先加载模型文件！"));
                    return;
                }
                if (image_path == null)
                {
                    MessageBox.Show(I18n.T("请先选择图片文件！"));
                    return;
                }

                Mat image = ImageFileReader.Read(image_path);
                if (image.Empty())
                {
                    throw new Exception(I18n.T("图像解码失败！"));
                }
                batch_size = (int)numericUpDown_batch_size.Value;
                JObject data = new JObject();
                data["threshold"] = (float)numericUpDown_threshold.Value;
                data["with_mask"] = true;

                Stopwatch stopwatch = new Stopwatch();
                stopwatch.Start();

				Mat inferImage = PrepareImageForModelInput(image);
				CSharpResult result;
				try
				{
					var inferImageList = new List<Mat>();
					for (int i = 0; i < batch_size; i++)
					{
						inferImageList.Add(inferImage);
					}
					result = model.InferBatch(inferImageList, data);
				}
				finally
				{
					if (!object.ReferenceEquals(inferImage, image))
					{
						inferImage.Dispose();
					}
				}

                stopwatch.Stop();
                double delay_ms = stopwatch.ElapsedTicks * 1000.0 / Stopwatch.Frequency;
                Console.WriteLine($"推理时间: {delay_ms:F2}ms");

                imagePanel1.UpdateImageAndResult(image, result);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine(I18n.T("模型: ") + model_path);
                sb.AppendLine(I18n.T("图片: ") + image_path);
                sb.AppendLine(string.Format(I18n.T("批量大小: {0}"), batch_size));
                sb.AppendLine($"threshold: {(float)numericUpDown_threshold.Value:F2}");
                sb.AppendLine(string.Format(I18n.T("推理时间: {0:F2}ms"), delay_ms));

                List<CSharpObjectResult> objects = null;
                bool? inspectionOk = null;
                string reason = null;
                if (result.SampleResults != null && result.SampleResults.Count > 0)
                {
                    objects = result.SampleResults[0].Results;
                    inspectionOk = result.SampleResults[0].Ok;
                    reason = result.SampleResults[0].Reason;
                }
                if (objects == null)
                {
                    objects = new List<CSharpObjectResult>();
                }

                sb.AppendLine(string.Format(I18n.T("推理结果: {0}个"), objects.Count));
                if (inspectionOk.HasValue)
                {
                    sb.AppendLine(inspectionOk.Value ? I18n.T("流程输出结果：OK") : I18n.T("流程输出结果：NG"));
                }
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    sb.AppendLine(I18n.T("流程输出原因：") + reason.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
                }
                if (objects.Count == 0)
                {
                    sb.AppendLine(I18n.T("未检测到目标。"));
                }
                else
                {
                    sb.AppendLine();
                    for (int i = 0; i < objects.Count; i++)
                    {
                        sb.AppendLine(BuildObjectResultText(i + 1, objects[i]));
                    }
                }
                lastSummaryText = sb.ToString();
                lastJsonText = result.JsonText;
                ApplyResultView();
            }
            catch (Exception ex)
            {
                ReportError(I18n.T("推理失败"), ex);
            }
        }

        private static string BuildObjectResultText(int index, CSharpObjectResult obj)
        {
            StringBuilder line = new StringBuilder();
            line.AppendFormat("[{0}] {1,-12}", index, obj.CategoryName ?? string.Empty);
            line.AppendFormat("  score={0:F2}", obj.Score);
            line.Append("  ");
            line.Append(BuildResultLocationText(obj));
            line.AppendFormat("  area={0:F1}", obj.Area);
            string angleText = BuildResultAngleText(obj);
            if (!string.IsNullOrWhiteSpace(angleText))
            {
                line.Append("  ");
                line.Append(angleText);
            }

            string extraInfoText = Utils.FormatExtraInfoForDisplay(obj.ExtraInfo);
            if (!string.IsNullOrWhiteSpace(extraInfoText))
            {
                line.AppendFormat("  extra_info={{ {0} }}", extraInfoText);
            }

            return line.ToString();
        }

        private static string BuildResultLocationText(CSharpObjectResult obj)
        {
            if (!obj.WithBbox || obj.Bbox == null || obj.Bbox.Count < 4)
            {
                return "bbox=(N/A)";
            }

            bool isRotated = obj.WithAngle || obj.Bbox.Count >= 5;
            if (isRotated)
            {
                float angle;
                TryGetResultAngle(obj, out angle);
                return string.Format(
                    "rbox=(cx={0:F1}, cy={1:F1}, w={2:F1}, h={3:F1}, angle={4:F3})",
                    obj.Bbox[0], obj.Bbox[1], obj.Bbox[2], obj.Bbox[3], angle);
            }

            return string.Format(
                "bbox=({0:F1}, {1:F1}, {2:F1}, {3:F1})",
                obj.Bbox[0], obj.Bbox[1], obj.Bbox[2], obj.Bbox[3]);
        }

        private static string BuildResultAngleText(CSharpObjectResult obj)
        {
            float angle;
            if (!TryGetResultAngle(obj, out angle))
            {
                return string.Empty;
            }

            double degrees = angle * 180.0 / Math.PI;
            return string.Format("angle={0:F3}rad({1:F1}deg)", angle, degrees);
        }

        private static bool TryGetResultAngle(CSharpObjectResult obj, out float angle)
        {
            if (obj.WithAngle)
            {
                angle = obj.Angle;
                return true;
            }

            if (obj.Bbox != null && obj.Bbox.Count >= 5)
            {
                angle = (float)obj.Bbox[4];
                return true;
            }

            angle = 0.0f;
            return false;
        }

        private static Mat PrepareImageForModelInput(Mat image)
        {
            if (image == null || image.Empty())
            {
                return image;
            }

            int channels = image.Channels();
            if (channels == 3)
            {
                var rgb = new Mat();
                Cv2.CvtColor(image, rgb, ColorConversionCodes.BGR2RGB);
                return rgb;
            }

            if (channels == 4)
            {
                var rgb = new Mat();
                Cv2.CvtColor(image, rgb, ColorConversionCodes.BGRA2RGB);
                return rgb;
            }

            // 灰度图按原样送入推理。
            return image;
        }

        /// <summary>
        /// 执行模型推理的测试操作
        /// </summary>
        /// <param name="parameter">包含图像列表的参数</param>
        private void ModelInferAction(object parameter)
        {
            try
            {
                // 如果需要停止测试，立即返回，不执行后续推理
                if (shouldStopPressureTest)
                {
                    return;
                }

                var image_list = (List<Mat>)parameter;
                if (image_list == null)
                {
                    return;
                }

                // 调用InferInternal进行推理

                JObject infer_config = new JObject();
                infer_config["with_mask"] = false;

                var inferSw = Stopwatch.StartNew();
                var resultTuple = model.InferInternal(image_list, infer_config);
                inferSw.Stop();
                IntPtr currentResultPtr = resultTuple.Item2;
                double dlcvInferMs = 0.0;
                double totalInferMs = 0.0;
                DlcvModules.InferTiming.GetLast(out dlcvInferMs, out totalInferMs);
                if (totalInferMs <= 0.0)
                {
                    totalInferMs = inferSw.Elapsed.TotalMilliseconds;
                }
                if (dlcvInferMs <= 0.0)
                {
                    dlcvInferMs = totalInferMs;
                }
                var flowNodeTimings = new List<PressureNodeTiming>();
                var rawNodeTimings = DlcvModules.InferTiming.GetLastFlowNodeTimings();
                for (int i = 0; i < rawNodeTimings.Count; i++)
                {
                    var timing = rawNodeTimings[i];
                    if (timing == null) continue;
                    flowNodeTimings.Add(new PressureNodeTiming(
                        timing.NodeId,
                        timing.NodeType,
                        timing.NodeTitle,
                        timing.ElapsedMs));
                }
                pressureTestRunner?.RecordLatencyBreakdown(
                    dlcvInferMs,
                    totalInferMs,
                    flowNodeTimings);

                try
                {
                    // 根据模式决定是否进行一致性检查
                    if (isConsistencyTestMode)
                    {
                        String thread_id = Thread.CurrentThread.ManagedThreadId.ToString("00");
                        // 一致性测试模式：比较推理结果
                        // 第一次推理时获取基准结果
                        if (baselineJsonResult == null)
                        {
                            Debug.WriteLine($"线程{thread_id}基准结果为空，写入基准结果……");
                            baselineJsonResult = resultTuple.Item1;
                            string baselineJson = JsonConvert.SerializeObject(baselineJsonResult, Formatting.None);
                            Debug.WriteLine($"线程{thread_id}写入基准结果完成。");
                            Debug.WriteLine($"线程{thread_id}基准结果：" + baselineJson);
                            return; // 第一次推理，获取基准后直接返回
                        }
                        else
                        {
                            // 再次检查是否需要停止测试（可能在其他线程中被设置）
                            if (shouldStopPressureTest)
                            {
                                return;
                            }

                            // 直接比较JSON字符串
                            string baselineJson = JsonConvert.SerializeObject(baselineJsonResult, Formatting.None);
                            string currentJson = JsonConvert.SerializeObject(resultTuple.Item1, Formatting.None);

                            if (baselineJson != currentJson)
                            {
                                Debug.WriteLine($"线程{thread_id}基准结果与当前结果不一致");
                                Debug.WriteLine($"线程{thread_id}基准结果：" + baselineJson);
                                Debug.WriteLine($"线程{thread_id}当前结果：" + currentJson);

                                // 立即设置停止标志，防止其他线程继续执行
                                shouldStopPressureTest = true;

                                // 发现不一致，向主线程报告
                                RunOnUiThread(delegate
                                {
                                    // 立即停止测试
                                    StopPressureTest();

                                    StringBuilder sb = new StringBuilder();
                                    sb.AppendLine(I18n.T("发现推理结果不一致！测试已停止。"));
                                    sb.AppendLine(I18n.T("=== 基准结果 ==="));
                                    sb.AppendLine(JsonConvert.SerializeObject(baselineJsonResult, Formatting.Indented));
                                    sb.AppendLine(I18n.T("\n=== 当前结果 ==="));
                                    sb.AppendLine(JsonConvert.SerializeObject(resultTuple.Item1, Formatting.Indented));
                                    string s = sb.ToString();

                                    richTextBox1.Text = s;
                                    MessageBox.Show(this, I18n.T("检测到推理结果不一致，测试已停止！"), I18n.T("结果不一致"), MessageBoxButtons.OK, MessageBoxIcon.Warning);

                                    baselineJsonResult = null;
                                });
                            }
                        }
                    }
                    // 性能测试模式：不保存或比较结果，直接继续
                }
                finally
                {
                    if (currentResultPtr != IntPtr.Zero)
                    {
                        DllLoader.Instance.dlcv_free_model_result(currentResultPtr);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("模型推理出错: " + ex.Message);
                // 设置停止标志
                shouldStopPressureTest = true;

                // 向主线程报告错误
                RunOnUiThread(delegate
                {
                    StopPressureTest();
                    string testType = I18n.T(isConsistencyTestMode ? "一致性测试" : "压力测试");
                    MessageBox.Show(this, string.Format(I18n.T("{0}过程中发生错误: {1}"), testType, ex.Message), I18n.T("错误"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    richTextBox1.Text = I18n.T("推理错误: ") + ex.Message;
                });
            }
        }

        /// <summary>
        /// 定时更新UI上的统计信息
        /// </summary>
        private void UpdateStatisticsTimer_Tick(object sender, EventArgs e)
        {
            if (pressureTestRunner != null && pressureTestRunner.IsRunning)
            {
                RunOnUiThread(UpdatePressureStatisticsText);
            }
        }

        private void UpdatePressureStatisticsText()
        {
            if (pressureTestRunner == null)
            {
                return;
            }
            string stats = BuildPressureTestText(pressureTestRunner.GetStatistics(false, false));
            if (isConsistencyTestMode && baselineJsonResult != null)
            {
                stats = stats + "\n\n" +
                        I18n.T("基准结果:") + "\n" +
                        JsonConvert.SerializeObject(baselineJsonResult, Formatting.Indented);
            }
            richTextBox1.Text = stats;
        }

        private void button_threadtest_Click(object sender, EventArgs e)
        {
            if (model == null)
            {
                MessageBox.Show(I18n.T("请先加载模型文件！"));
                return;
            }
            if (image_path == null)
            {
                MessageBox.Show(I18n.T("请先选择图片文件！"));
                return;
            }

            if (pressureTestRunner != null && pressureTestRunner.IsRunning)
            {
                StopPressureTest();
            }
            else
            {
                StartPressureTest(false); // 性能测试模式
            }
        }

        /// <summary>
        /// 启动测试
        /// </summary>
        private void StartPressureTest(bool consistencyTestMode)
        {
            try
            {
                // 设置测试模式
                this.isConsistencyTestMode = consistencyTestMode;

                // 重置测试停止标志
                shouldStopPressureTest = false;

                // 准备测试数据
                batch_size = (int)numericUpDown_batch_size.Value;
                int threadCount = (int)numericUpDown_num_thread.Value;

                Mat image = ImageFileReader.Read(image_path);
                Mat inferImage = PrepareImageForModelInput(image);

                var image_list = new List<Mat>();
                for (int i = 0; i < batch_size; i++)
                {
                    image_list.Add(inferImage);
                }

                // 创建测试实例
                pressureTestRunner = new PressureTestRunner(threadCount, 1000000, batch_size);
                pressureTestRunner.SetFlowModelTiming(isCurrentFlowModel);
                pressureTestRunner.SetTestAction(ModelInferAction, image_list);

                // 创建并启动定时器更新UI
                if (updateTimer == null)
                {
                    updateTimer = new System.Windows.Forms.Timer(components);
                    updateTimer.Interval = 500;
                    updateTimer.Tick += UpdateStatisticsTimer_Tick;
                }
                updateTimer.Start();

                // 启动测试
                pressureTestRunner.Start();

                // 根据模式设置按钮文本
                if (consistencyTestMode)
                {
                    button_consistency_test.Text = I18n.T("停止");
                }
                else
                {
                    button_thread_test.Text = I18n.T("停止");
                }
            }
            catch (Exception ex)
            {
                string testType = I18n.T(consistencyTestMode ? "一致性测试" : "压力测试");
                MessageBox.Show(this, string.Format(I18n.T("启动{0}失败: {1}"), testType, ex.Message), I18n.T("错误"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// 停止测试
        /// </summary>
        private void StopPressureTest()
        {
            if (pressureTestRunner != null)
            {
                pressureTestRunner.Stop();

                // 停止定时器
                if (updateTimer != null)
                {
                    updateTimer.Stop();
                }

                // 清理资源
                shouldStopPressureTest = false; // 重置测试停止标志

                // 根据模式重置按钮文本
                if (isConsistencyTestMode)
                {
                    button_consistency_test.Text = I18n.T("一致性测试");
                }
                else
                {
                    button_thread_test.Text = I18n.T("多线程测试");
                }

                // 重置测试模式
                isConsistencyTestMode = false;
            }
        }

        /// <summary>
        /// 一致性测试按钮点击事件
        /// </summary>
        private void button_consistency_test_Click(object sender, EventArgs e)
        {
            if (model == null)
            {
                MessageBox.Show(I18n.T("请先加载模型文件！"));
                return;
            }
            if (image_path == null)
            {
                MessageBox.Show(I18n.T("请先选择图片文件！"));
                return;
            }

            if (pressureTestRunner != null && pressureTestRunner.IsRunning)
            {
                StopPressureTest();
            }
            else
            {
                StartPressureTest(true); // 一致性测试模式
            }
        }

        private void button_freemodel_Click(object sender, EventArgs e)
        {
            ClearResultData();
            // 如果存在正在运行的压力测试，先停止它
            StopPressureTest();
            DisposeCurrentModel();
            model_path = null;
            richTextBox1.Text = I18n.T("模型已释放");
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (savingJson)
            {
                e.Cancel = true;
                return;
            }
            try
            {
                StopPressureTest();
            }
            catch (Exception ex)
            {
                Console.WriteLine("关闭窗口时停止测试失败：" + ex);
            }

            try
            {
                var disposable = model as IDisposable;
                disposable?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine("关闭窗口时释放当前模型失败：" + ex);
            }
            finally
            {
                model = null;
            }

            try
            {
                Utils.FreeAllModels();
            }
            catch (Exception ex)
            {
                Console.WriteLine("关闭窗口时释放全部模型失败：" + ex);
            }
        }

        private void button1_Click(object sender, EventArgs e)
        {
            ShowDogInfo();
        }

        private async void button_check_environment_Click(object sender, EventArgs e)
        {
            await RefreshEnvironmentInfoAsync();
        }

        private async Task RefreshEnvironmentInfoAsync()
        {
            if (environmentCheckRunning)
            {
                return;
            }

            environmentCheckRunning = true;
            button_check_environment.Enabled = false;
            richTextBox1.Text = I18n.T("正在检查环境，请稍候...");
            try
            {
                string environmentInfo = await Task.Run(() => EnvironmentInfoCollector.Collect());
                if (IsDisposed || Disposing)
                {
                    return;
                }
                richTextBox1.Text = FormatEnvironmentInfoText(environmentInfo, QueryAllDogInfo());
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                {
                    richTextBox1.Text = FormatEnvironmentInfoText(I18n.T("环境检查失败：") + "\n" + ex.Message, QueryAllDogInfo());
                }
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    button_check_environment.Enabled = true;
                }
                environmentCheckRunning = false;
            }
        }

        internal static string FormatEnvironmentInfoText(string environmentInfo, JObject allInfo)
        {
            string normalizedEnvironmentInfo = environmentInfo ?? string.Empty;
            if (HasAnyDog(allInfo))
            {
                return normalizedEnvironmentInfo;
            }

            return FormatDogInfoText(allInfo, prependNoDogHint: true)
                + "\r\n\r\n"
                + normalizedEnvironmentInfo;
        }

        private void button_free_all_model_Click(object sender, EventArgs e)
        {
            ClearResultData();
            // 如果存在正在运行的压力测试，先停止它
            StopPressureTest();

            // 释放模型
            var disposable = model as IDisposable;
            if (disposable != null)
            {
                disposable.Dispose();
            }
            model = null;
            model_path = null;
            Utils.FreeAllModels();
            richTextBox1.Text = I18n.T("所有模型已释放");
        }

		/// <summary>
		/// 统一错误输出：写入 richTextBox1 并弹窗提示
		/// </summary>
		private void ReportError(string title, Exception ex)
		{
			try
			{
				richTextBox1.Text = title + "\n" + ex.ToString();
			}
			catch { }
			if (uiTestOptions == null)
			{
				MessageBox.Show(this, title + ": " + ex.Message, I18n.T("错误"), MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

        private void button_save_img_Click(object sender, EventArgs e)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(image_path))
                {
                    MessageBox.Show(I18n.T("请先选择图片文件！"));
                    return;
                }

                if (imagePanel1.image == null)
                {
                    MessageBox.Show(I18n.T("当前没有可保存的图像！"));
                    return;
                }

                SaveFileDialog saveFileDialog = new SaveFileDialog();
                saveFileDialog.Filter = I18n.T("JPEG 图像 (*.jpg)") + "|*.jpg";
                saveFileDialog.Title = I18n.T("保存可视化图像");
                saveFileDialog.DefaultExt = "jpg";
                saveFileDialog.AddExtension = true;
                saveFileDialog.OverwritePrompt = true;
                saveFileDialog.RestoreDirectory = true;

                try
                {
                    saveFileDialog.InitialDirectory = Path.GetDirectoryName(image_path);
                    saveFileDialog.FileName = Path.GetFileNameWithoutExtension(image_path) + "_vis.jpg";
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                }

                if (saveFileDialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                using (var bitmap = imagePanel1.CreateVisualizationBitmap())
                {
                    bitmap.Save(saveFileDialog.FileName, System.Drawing.Imaging.ImageFormat.Jpeg);
                }

                richTextBox1.Text = I18n.T("图像已保存：") + "\n" + saveFileDialog.FileName;
            }
            catch (Exception ex)
            {
                ReportError(I18n.T("保存图像失败"), ex);
            }
        }
    }
}
