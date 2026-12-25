using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using YunKao.Core.Models;
using YunKao.Core.Services;
using YunKao.Core.Updates;
using YunKao.Services;

namespace YunKao.Views;

/// <summary>
/// 设置页：普通选项改动后 600 ms 自动保存；外观即时生效；
/// 密码与 API Key 属于敏感信息，只在点击对应按钮时写入系统凭据库。
/// </summary>
public sealed partial class SettingsPage : Page
{
    public ViewModels.TaskViewModel TaskState => App.Services.Task;
    private const string SavedCredentialMask = "●●●●●●●●";
    private readonly DispatcherQueueTimer _saveTimer;
    private bool _loading;
    private bool _savePending;
    private FrameworkElement? _pendingSection;
    private ReleaseInfo? _proxyCheckedRelease;
    private bool _hasAiKey;
    private bool _clearingSavedKey;
    private string _modelValue = "";
    private IReadOnlyList<string> _aiModels = [];
    private CancellationTokenSource? _aiRequest;
    private readonly Dictionary<string, (string Url, string Model, bool Images)> _providerEdits = new();
    private string _previousProvider = "custom";
    private readonly List<(Grid Grid, GridLength First, GridLength Second,
        FrameworkElement Control, HorizontalAlignment Alignment)> _responsiveRows = [];

    public SettingsPage()
    {
        InitializeComponent();
        _saveTimer = DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(600);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => SaveNow();
        Loaded += (_, _) =>
        {
            LoadSettings();
            InitializeResponsiveRows(SettingsBody);
            UpdateResponsiveRows();
            App.Services.Updates.Changed += OnUpdatesChanged;
            RenderUpdateState();
            if (_pendingSection is { } section)
            {
                _pendingSection = null;
                ScrollToSection(section);
            }
        };
        Unloaded += (_, _) =>
        {
            ResetAiModels();
            App.Services.Updates.Changed -= OnUpdatesChanged;
            _saveTimer.Stop();
            if (_savePending) SaveNow();
            // 页面会保留复用，未保存的密码和 Key 不留在输入框里。
            _loading = true;
            YunKaoPasswordBox.Password = AiKeyBox.Password = SearchKeyBox.Password = "";
        };
    }

    private void InitializeResponsiveRows(DependencyObject parent)
    {
        if (_responsiveRows.Count > 0 && ReferenceEquals(parent, SettingsBody)) return;
        if (parent is Grid grid && ReferenceEquals(grid.Style, Resources["RowGridStyle"])
            && grid.ColumnDefinitions.Count == 2
            && grid.Children.OfType<FrameworkElement>().FirstOrDefault(child => Grid.GetColumn(child) == 1) is { } control)
        {
            _responsiveRows.Add((grid, grid.ColumnDefinitions[0].Width, grid.ColumnDefinitions[1].Width,
                control, control.HorizontalAlignment));
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            InitializeResponsiveRows(VisualTreeHelper.GetChild(parent, i));
    }

    public void JumpToUpdates() => ScrollToSection(UpdatesGroup);
    public void JumpToAi() => ScrollToSection(AiGroup);

    private bool _syncingTab, _scrollingToSection;

    private (RadioButton Tab, FrameworkElement Section)[] Sections()
        => SectionTabs.Items.OfType<RadioButton>().Select(tab => (tab, (string)tab.Tag switch
        {
            "Account" => (FrameworkElement)AccountGroup,
            "Export" => ExportGroup,
            "Ai" => AiGroup,
            "Data" => DataGroup,
            "Updates" => UpdatesGroup,
            _ => AppearanceGroup,
        })).ToArray();

    private void OnSectionChecked(object sender, RoutedEventArgs args)
    {
        if (_syncingTab || !IsLoaded) return;
        // 从分类栏跳转时焦点留在分类栏，方向键可以连续切换。
        ScrollToSection(Sections().First(item => ReferenceEquals(item.Tab, sender)).Section, focus: false);
    }

    /// <summary>手动滚动时，分类栏跟随当前分组；由分类栏触发的滚动不反过来改选中项。</summary>
    private void OnSettingsScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_scrollingToSection)
        {
            if (!args.IsIntermediate) _scrollingToSection = false;
            return;
        }
        var sections = Sections();
        bool atEnd = SettingsScroller.VerticalOffset >= SettingsScroller.ScrollableHeight - 2 && SettingsScroller.ScrollableHeight > 0;
        var current = atEnd ? sections[^1]
            : sections.LastOrDefault(item => item.Section.TransformToVisual(SettingsScroller).TransformPoint(new()).Y < 80, sections[0]);
        SelectTab(current.Tab);
    }

    private void SelectTab(RadioButton tab)
    {
        if (tab.IsChecked == true) return;
        _syncingTab = true;
        try { tab.IsChecked = true; }
        finally { _syncingTab = false; }
    }

    private void ScrollToSection(FrameworkElement section, bool focus = true)
    {
        if (!IsLoaded)
        {
            _pendingSection = section;
            return;
        }
        SelectTab(Sections().First(item => ReferenceEquals(item.Section, section)).Tab);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (focus && Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(section) is Control first)
                first.Focus(FocusState.Programmatic);
            double top = section.TransformToVisual(SettingsBody).TransformPoint(new()).Y - 6;
            double target = Math.Clamp(top, 0, SettingsScroller.ScrollableHeight);
            if (Math.Abs(target - SettingsScroller.VerticalOffset) < 1) return;
            _scrollingToSection = SettingsScroller.ChangeView(null, target, null, MotionService.ReduceMotion);
        });
    }

    private void OnSettingsSizeChanged(object sender, SizeChangedEventArgs args) => UpdateResponsiveRows();

    private void UpdateResponsiveRows()
    {
        bool narrow = SettingsBody.ActualWidth < 720;
        foreach (var row in _responsiveRows)
        {
            row.Grid.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : row.First;
            row.Grid.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : row.Second;
            row.Grid.RowSpacing = narrow ? 8 : 0;
            row.Grid.ColumnSpacing = narrow ? 0 : 24;
            Grid.SetRow(row.Control, narrow ? 1 : 0);
            Grid.SetColumn(row.Control, narrow ? 0 : 1);
            row.Control.HorizontalAlignment = narrow ? HorizontalAlignment.Left : row.Alignment;
        }
    }

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            AppSettings settings = App.Services.Settings.Load();
            YunKaoUserBox.Text = settings.YunKaoUser;
            YunKaoPasswordBox.Password = "";
            RememberPasswordToggle.IsOn = settings.RememberYunKaoPassword;
            ExportDirectoryBox.Text = settings.DefaultExportDirectory;
            ExportPrefixBox.Text = settings.ExportPrefix;
            SelectByTag(ExportFormatCombo, settings.DefaultExportFormat);
            AutoOpenToggle.IsOn = settings.AutoOpenAfterExport;
            ExportWithoutAnswersToggle.IsOn = settings.ExportWithoutAnswers;
            SelectByTag(ProviderCombo, settings.AiProvider);
            _previousProvider = settings.AiProvider;
            AiBaseUrlBox.Text = settings.AiBaseUrl;
            SetModelValue(settings.AiModel);
            SetManualEntry(false);
            AiKeyBox.Password = "";
            AiSupportsImagesToggle.IsOn = settings.AiSupportsImages;
            SelectByTag(AiConcurrencyCombo, settings.AiConcurrency.ToString());
            SelectByTag(AiResearchCombo, settings.AiResearch);
            SearchKeyBox.Password = "";
            UpdateSearchKeyHint();
            _ = RefreshResearchAsync();
            UpdateCredentialIndicators(settings);

            string theme = AppearancePolicy.NormalizeTheme(settings.AppearanceTheme);
            ThemeSystemRadio.IsChecked = theme == "system";
            ThemeLightRadio.IsChecked = theme == "light";
            ThemeDarkRadio.IsChecked = theme == "dark";
            AcrylicRadio.IsChecked = settings.AppearanceMaterial == "acrylic";
            MicaRadio.IsChecked = settings.AppearanceMaterial == "mica";
            SolidRadio.IsChecked = settings.AppearanceMaterial == "solid";
            ClearRadio.IsChecked = settings.AppearanceClarity == "clear";
            StandardRadio.IsChecked = settings.AppearanceClarity == "standard";
            TransparentRadio.IsChecked = settings.AppearanceClarity == "transparent";
            ReduceMotionToggle.IsOn = settings.ReduceMotion;
            AutoCheckUpdatesToggle.IsOn = settings.AutoCheckUpdates;

            SetStatus("");
            AiTestResultText.Visibility = Visibility.Collapsed;
            ApplyPresetButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            // TextChanged 等事件在赋值后异步触发；低优先级放开标记，避免打开页面就误报"已保存"。
            if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _loading = false)) _loading = false;
        }
    }

    // ---------------- 自动保存 ----------------

    private void OnSettingChanged(object sender, RoutedEventArgs args) => ScheduleSave();
    private void OnTextSettingChanged(object sender, TextChangedEventArgs args) => ScheduleSave();
    private void OnSelectionSettingChanged(object sender, SelectionChangedEventArgs args) => ScheduleSave();

    private void ScheduleSave()
    {
        if (_loading) return;
        _savePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
        SetStatus("正在保存…");
    }

    /// <summary>
    /// 写入配置。apiKey / password 为 null 时保持凭据库中的现有值，空字符串表示清除。
    /// </summary>
    private bool SaveNow(string? apiKey = null, string? password = null)
    {
        _savePending = false;
        try
        {
            AppSettings settings = App.Services.Settings.Load();
            settings.YunKaoUser = YunKaoUserBox.Text.Trim();
            settings.RememberYunKaoPassword = RememberPasswordToggle.IsOn;
            settings.DefaultExportDirectory = ExportDirectoryBox.Text.Trim();
            settings.ExportPrefix = ExportPrefixBox.Text.Trim();
            settings.DefaultExportFormat = ReadTag(ExportFormatCombo, "PDF");
            settings.AutoOpenAfterExport = AutoOpenToggle.IsOn;
            settings.ExportWithoutAnswers = ExportWithoutAnswersToggle.IsOn;
            settings.AiProvider = ReadTag(ProviderCombo, "custom");
            settings.AiBaseUrl = AiBaseUrlBox.Text.Trim();
            settings.AiModel = _modelValue;
            settings.AiSupportsImages = AiSupportsImagesToggle.IsOn;
            settings.AiConcurrency = int.Parse(ReadTag(AiConcurrencyCombo, "3"));
            settings.AiResearch = ReadTag(AiResearchCombo, "materials");
            settings.AppearanceTheme = ReadTheme();
            settings.AppearanceMaterial = ReadMaterial();
            settings.AppearanceClarity = ReadClarity();
            settings.ReduceMotion = ReduceMotionToggle.IsOn;
            settings.AutoCheckUpdates = AutoCheckUpdatesToggle.IsOn;

            // 取消"记住密码"时同步清除已保存的密码。
            password ??= settings.RememberYunKaoPassword ? null : "";
            App.Services.Settings.Save(settings, apiKey, password);
            App.Services.Task.ApplyAiSettings(settings);
            App.Services.AiQueue.Concurrency = settings.AiConcurrency;
            App.Services.Task.SetPracticeMode(settings.ExportWithoutAnswers);
            UpdateCredentialIndicators(settings);
            SetStatus($"已自动保存 · {DateTime.Now:HH:mm:ss}");
            RetrySaveButton.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception exception)
        {
            _savePending = true;
            RetrySaveButton.Visibility = Visibility.Visible;
            SetStatus("保存失败：" + exception.Message);
            App.Services.Diagnostics.Error("设置保存失败", exception);
            return false;
        }
    }

    private void OnRetrySaveClick(object sender, RoutedEventArgs args)
    {
        _saveTimer.Stop();
        SaveNow();
    }

    private void OnSavePasswordClick(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(YunKaoUserBox.Text) || !RememberPasswordToggle.IsOn)
        {
            SetStatus("请先填写账号并开启记住密码，再保存密码。");
            return;
        }
        if (string.IsNullOrWhiteSpace(YunKaoPasswordBox.Password))
        {
            SetStatus("请输入密码后再保存。");
            return;
        }
        _saveTimer.Stop();
        if (!SaveNow(password: YunKaoPasswordBox.Password)) return;
        YunKaoPasswordBox.Password = "";
        SetStatus("密码已保存到系统凭据库");
    }

    private void OnSaveAiKeyClick(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(AiKeyBox.Password))
        {
            SetStatus("请输入 API Key 后再保存。");
            return;
        }
        _saveTimer.Stop();
        if (!SaveNow(apiKey: AiKeyBox.Password.Trim())) return;
        // PasswordChanged 可能在赋值返回后才触发。保存后清空输入框并没有更换凭据。
        _clearingSavedKey = true;
        AiKeyBox.Password = "";
        UpdateAiSetupHint();
        SetStatus("API Key 已保存");
    }

    private async void OnClearAiKeyClick(object sender, RoutedEventArgs args)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清除已保存的 API Key？",
            Content = "清除后 AI 补全将无法使用，直到重新填写 Key。",
            PrimaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _saveTimer.Stop();
        if (!SaveNow(apiKey: "")) return;
        AiKeyBox.Password = "";
        ResetAiModels();
        SetStatus("API Key 已清除");
    }

    private void UpdateCredentialIndicators(AppSettings settings)
    {
        bool passwordSaved = settings.RememberYunKaoPassword
            && !string.IsNullOrWhiteSpace(settings.YunKaoUser)
            && !string.IsNullOrEmpty(App.Services.Settings.GetYunKaoPassword(settings.YunKaoUser));
        YunKaoPasswordBox.PlaceholderText = passwordSaved ? SavedCredentialMask : "输入密码";
        AutomationProperties.SetHelpText(YunKaoPasswordBox, passwordSaved ? "密码已保存，输入新密码可替换" : "未保存密码");
        UpdateAiKeyStatus(settings.AiKeySaved);
    }

    private void UpdateAiKeyStatus(bool keySaved)
    {
        _hasAiKey = keySaved;
        AiKeyBox.PlaceholderText = keySaved ? SavedCredentialMask : "输入 API Key";
        UpdateAiSetupHint();
        AutomationProperties.SetHelpText(AiKeyBox, keySaved ? "API Key 已保存，输入新 Key 可替换" : "未保存 API Key");
    }

    // ---------------- 外观（即时生效） ----------------

    private void OnThemeChanged(object sender, RoutedEventArgs args)
    {
        if (_loading || ThemeSystemRadio is null || ThemeLightRadio is null || ThemeDarkRadio is null) return;
        App.MainWindow?.ApplyTheme(ReadTheme());
        ScheduleSave();
    }

    private void OnAppearanceChanged(object sender, RoutedEventArgs args)
    {
        if (_loading
            || AcrylicRadio is null || MicaRadio is null || SolidRadio is null
            || ClearRadio is null || StandardRadio is null || TransparentRadio is null)
        {
            return;
        }
        App.MainWindow?.ApplyAppearance(ReadMaterial(), ReadClarity());
        ScheduleSave();
    }

    private void OnReduceMotionToggled(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        MotionService.SetReduceMotion(ReduceMotionToggle.IsOn);
        ScheduleSave();
    }

    private string ReadTheme() => ThemeLightRadio.IsChecked == true ? "light"
        : ThemeDarkRadio.IsChecked == true ? "dark" : "system";

    private string ReadMaterial() => MicaRadio.IsChecked == true ? "mica"
        : SolidRadio.IsChecked == true ? "solid" : "acrylic";

    private string ReadClarity() => ClearRadio.IsChecked == true ? "clear"
        : TransparentRadio.IsChecked == true ? "transparent" : "standard";

    private void SetStatus(string text) => Header.Status = text;

    // ---------------- AI 与目录操作 ----------------

    private void OnProviderChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || ProviderCombo.SelectedItem is not ComboBoxItem item) return;
        string newProvider = item.Tag?.ToString() ?? "custom";
        AiProviderPreset newPreset = AiProviderRegistry.Get(newProvider);
        ResetAiModels();
        _providerEdits[_previousProvider] = (AiBaseUrlBox.Text, _modelValue, AiSupportsImagesToggle.IsOn);
        if (!_providerEdits.TryGetValue(newProvider, out var values))
            values = (newPreset.BaseUrl, newPreset.Model, newPreset.SupportsImages);
        AiBaseUrlBox.Text = values.Url;
        SetModelValue(values.Model);
        SetManualEntry(false);
        AiSupportsImagesToggle.IsOn = values.Images;
        _previousProvider = newProvider;

        bool hasCustomMismatch = !string.Equals(AiBaseUrlBox.Text.Trim(), newPreset.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_modelValue, newPreset.Model.Trim(), StringComparison.OrdinalIgnoreCase);
        ApplyPresetButton.Visibility = (hasCustomMismatch && newProvider != "custom") ? Visibility.Visible : Visibility.Collapsed;
        AiKeyBox.Password = "";
        UpdateAiKeyStatus(!string.IsNullOrWhiteSpace(App.Services.Settings.GetAiKey(newProvider)));
        ScheduleSave();
    }

    private void OnApplyPresetClick(object sender, RoutedEventArgs args)
    {
        string provider = ReadTag(ProviderCombo, "custom");
        AiProviderPreset preset = AiProviderRegistry.Get(provider);
        ResetAiModels();
        AiBaseUrlBox.Text = preset.BaseUrl;
        SetModelValue(preset.Model);
        SetManualEntry(false);
        AiSupportsImagesToggle.IsOn = preset.SupportsImages;
        ApplyPresetButton.Visibility = Visibility.Collapsed;
        AiTestResultText.Text = $"已应用 {preset.Label} 推荐配置";
        AiTestResultText.Visibility = Visibility.Visible;
        ScheduleSave();
    }

    private void OnAiEnabledChanged(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        UpdateAiSetupHint();
    }

    private void OnAiEndpointChanged(object sender, TextChangedEventArgs args)
    {
        if (_loading) return;
        ResetAiModels();
        UpdateAiSetupHint();
        ScheduleSave();
    }

    private void OnAiKeyChanged(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        if (!_clearingSavedKey || AiKeyBox.Password.Length > 0) ResetAiModels();
        _clearingSavedKey = false;
        UpdateAiSetupHint();
    }

    private void UpdateAiSetupHint()
    {
        bool editingKey = !string.IsNullOrWhiteSpace(AiKeyBox.Password);
        AiKeyStatusText.Text = editingKey ? "新 Key 未保存" : _hasAiKey ? "Key 已保存" : "未保存 Key";
        string hint = editingKey ? "可以直接查询模型。点击“保存”后，补答才会使用新 Key。"
            : !AiEnabledToggle.IsOn ? ""
            : !_hasAiKey ? "请先保存 API Key，自动补全才会生效。"
            : string.IsNullOrWhiteSpace(AiBaseUrlBox.Text) ? "请填写接口地址。"
            : string.IsNullOrWhiteSpace(_modelValue) ? "请选择或输入模型名称。"
            : "";
        AiSetupHint.Text = hint;
        AiSetupHint.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ResetAiModels()
    {
        _aiRequest?.Cancel();
        _aiRequest = null;
        _aiModels = [];
        ModelPicker.Visibility = Visibility.Collapsed;
        ModelChoices.ItemsSource = null;
        AiModelHint.Text = "填好接口地址和 Key 后，点击“查询模型”";
        GetModelsButton.Content = "查询模型";
        TestAiButton.IsEnabled = GetModelsButton.IsEnabled = ChooseModelButton.IsEnabled = true;
        AiTestResultText.Visibility = Visibility.Collapsed;
    }

    private void SetModelValue(string model)
    {
        _modelValue = model;
        AiModelName.Text = model.Length == 0 ? "请选择模型" : model;
        ToolTipService.SetToolTip(ChooseModelButton, AiModelName.Text);
        AutomationProperties.SetName(ChooseModelButton, "选择模型，当前为" + AiModelName.Text);
    }

    private void SetManualEntry(bool visible)
    {
        if (visible)
        {
            if (ModelPicker.Visibility == Visibility.Visible) CloseModelChoices();
            AiModelBox.Text = _modelValue;
        }
        AiModelBox.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ManualModelButton.Content = visible ? "收起输入框" : "手动输入";
    }

    private void OnManualModelClick(object sender, RoutedEventArgs args)
        => SetManualEntry(AiModelBox.Visibility != Visibility.Visible);

    private void OnManualModelChanged(object sender, TextChangedEventArgs args)
    {
        if (_loading || AiModelBox.Visibility != Visibility.Visible || AiModelBox.Text.Trim() == _modelValue) return;
        SetModelValue(AiModelBox.Text.Trim());
        AiTestResultText.Visibility = Visibility.Collapsed;
        UpdateAiSetupHint();
        ScheduleSave();
    }

    private void ShowModelChoices()
    {
        SetManualEntry(false);
        ModelFilter.Text = "";
        ModelPicker.Visibility = Visibility.Visible;
        FilterModelChoices();
        ModelPicker.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    private void OnModelFilterChanged(object sender, TextChangedEventArgs args) => FilterModelChoices();

    private void FilterModelChoices()
    {
        if (ModelPicker.Visibility != Visibility.Visible) return;
        string keyword = ModelFilter.Text.Trim();
        var matches = _aiModels.Where(id => id.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        ModelChoices.ItemsSource = matches;
        ModelChoices.SelectedItem = matches.Contains(_modelValue) ? _modelValue : null;
        NoModelMatch.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AiModelHint.Text = keyword.Length == 0 ? $"共 {matches.Count} 个模型，点击下方列表选择"
            : $"匹配 {matches.Count} / {_aiModels.Count} 个模型";
    }

    private void CloseModelChoices()
    {
        ModelPicker.Visibility = Visibility.Collapsed;
        AiModelHint.Text = $"已查询 {_aiModels.Count} 个模型，点击模型名可重新选择";
    }

    private void OnCloseModelsClick(object sender, RoutedEventArgs args) => CloseModelChoices();

    private void OnModelItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is string model) SelectAiModel(model);
    }

    private void SelectAiModel(string model)
    {
        if (!_aiModels.Contains(model)) return;
        SetModelValue(model);
        CloseModelChoices();
        AiTestResultText.Visibility = Visibility.Collapsed;
        UpdateAiSetupHint();
        ScheduleSave();
    }

    private async void OnChooseModelClick(object sender, RoutedEventArgs args)
    {
        if (ModelPicker.Visibility == Visibility.Visible) CloseModelChoices();
        else if (_aiModels.Count > 0) ShowModelChoices();
        else await RunAiCheckAsync(fetchModels: true);
    }

    private AiRequestConfiguration ReadAiConfiguration()
    {
        string provider = ReadTag(ProviderCombo, "custom");
        return new AiRequestConfiguration
        {
            Provider = provider,
            BaseUrl = AiBaseUrlBox.Text.Trim(),
            Model = _modelValue,
            ApiKey = string.IsNullOrWhiteSpace(AiKeyBox.Password)
                ? App.Services.Settings.GetAiKey(provider) : AiKeyBox.Password.Trim(),
            SupportsImages = AiSupportsImagesToggle.IsOn,
        };
    }

    private void ShowAiMessage(string message)
    {
        AiTestResultText.Text = message;
        AiTestResultText.Visibility = Visibility.Visible;
    }

    private async void OnTestAiConnectionClick(object sender, RoutedEventArgs args)
        => await RunAiCheckAsync(fetchModels: false);

    private async void OnGetAiModelsClick(object sender, RoutedEventArgs args)
        => await RunAiCheckAsync(fetchModels: true);

    private async Task RunAiCheckAsync(bool fetchModels)
    {
        if (_aiRequest is not null) return;
        var config = ReadAiConfiguration();
        if (config.BaseUrl.Length == 0 || config.ApiKey.Length == 0)
        {
            if (fetchModels) AiModelHint.Text = "请先填写接口地址和 API Key。";
            else ShowAiMessage("请先填写接口地址和 API Key。");
            return;
        }
        if (!fetchModels && config.Model.Length == 0)
        {
            ShowAiMessage("请选择或输入模型名称后再测试。");
            return;
        }

        using var request = new CancellationTokenSource();
        _aiRequest = request;
        TestAiButton.IsEnabled = GetModelsButton.IsEnabled = ChooseModelButton.IsEnabled = false;
        if (fetchModels)
        {
            GetModelsButton.Content = "查询中…";
            ModelPicker.Visibility = Visibility.Collapsed;
            AiModelHint.Text = "正在查询可用模型…";
            AiTestResultText.Visibility = Visibility.Collapsed;
        }
        else ShowAiMessage("正在测试连接…");
        try
        {
            if (fetchModels)
            {
                AiModelsResult result = await App.Services.Ai.GetModelsAsync(config, request.Token);
                if (request.IsCancellationRequested) return;
                if (!result.Success)
                {
                    AiModelHint.Text = result.Message;
                    if (_aiModels.Count == 0) SetManualEntry(true);
                    return;
                }
                _aiModels = result.Models;
                AiTestResultText.Visibility = Visibility.Collapsed;
                ShowModelChoices();
            }
            else
            {
                var result = await App.Services.Ai.TestConnectionAsync(config, request.Token);
                if (!request.IsCancellationRequested)
                    ShowAiMessage($"{config.Model} · {result.Message}");
            }
        }
        finally
        {
            if (_aiRequest == request)
            {
                _aiRequest = null;
                GetModelsButton.Content = "查询模型";
                TestAiButton.IsEnabled = GetModelsButton.IsEnabled = ChooseModelButton.IsEnabled = true;
            }
        }
    }

    private async void OnBrowseExportFolderClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (App.MainWindow is not null)
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                ExportDirectoryBox.Text = folder.Path;
                ScheduleSave();
            }
        }
        catch (Exception ex)
        {
            SetStatus("选择目录失败：" + ex.Message);
        }
    }

    private void OnOpenExportFolderClick(object sender, RoutedEventArgs args)
    {
        string dir = string.IsNullOrWhiteSpace(ExportDirectoryBox.Text)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : ExportDirectoryBox.Text.Trim();
        OpenDirectory(dir);
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs args)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YunKaoDesktop");
        OpenDirectory(dir);
    }

    private void OnOpenLogFolderClick(object sender, RoutedEventArgs args)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YunKaoDesktop", "Logs");
        OpenDirectory(dir);
    }

    private void OpenDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            SetStatus(FileActions.TryOpen(directory, out string error) ? "已打开目录" : "打开目录失败：" + error);
        }
        catch (Exception exception)
        {
            SetStatus("打开目录失败：" + exception.Message);
        }
    }

    private void OnCopyDiagnosticsClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var package = new DataPackage();
            string info = $"YunKao v{App.Services.Updates.CurrentVersion}\nOS: {Environment.OSVersion}\nRuntime: .NET {Environment.Version}\nWebView2: {App.Services.Workspace.BrowserVersion}\nTime: {DateTimeOffset.Now}";
            package.SetText(info);
            Clipboard.SetContent(package);
            SetStatus("已复制诊断信息到剪贴板");
        }
        catch (Exception ex)
        {
            SetStatus("复制失败：" + ex.Message);
        }
    }

    // ---------------- 软件更新 ----------------

    private void OnUpdatesChanged(object? sender, EventArgs args)
    {
        if (DispatcherQueue.HasThreadAccess) RenderUpdateState();
        else DispatcherQueue.TryEnqueue(RenderUpdateState);
    }

    private void RenderUpdateState()
    {
        AppUpdateService updates = App.Services.Updates;
        CurrentVersionText.Text = $"当前版本 v{updates.CurrentVersion}";
        UpdateBadgeText.Text = updates.Available is { } badgeRelease
            ? $"发现 v{badgeRelease.Version}"
            : $"v{updates.CurrentVersion}";

        UpdateSummaryText.Text = BuildUpdateSummary(updates);
        CheckUpdatesButton.IsEnabled = updates.Phase is not (UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Ready);
        CheckUpdatesButton.Content = updates.Phase == UpdatePhase.Checking ? "检查中…" : "检查更新";

        ReleaseInfo? available = updates.Available;
        if (!ReferenceEquals(_proxyCheckedRelease, available))
        {
            _proxyCheckedRelease = available;
            UpdateProxyPanel.Visibility = Visibility.Collapsed;
            UseUpdateProxy.IsChecked = true;
            if (available is { CanAutoUpdate: true }) _ = DetectUpdateProxyAsync(available);
        }
        bool showDetails = available is not null;
        UpdateDetailsDivider.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        UpdateDetailsPanel.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;

        if (available is null)
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateErrorText.Visibility = Visibility.Collapsed;
            return;
        }

        NewVersionTitleText.Text = $"发现新版本 v{available.Version}";
        string? source = updates.Phase is UpdatePhase.Downloading or UpdatePhase.Ready ? updates.Progress?.Source : null;
        var metaParts = new List<string> { source is not null ? $"下载源：{source}"
            : available.HasMirror ? "自动选源 · GitHub / Gitee" : $"来源：{available.Source}" };
        long? size = available.TotalSize ?? available.Mirror?.TotalSize;
        if (size is > 0) metaParts.Add($"大小：{AppUpdateService.FormatSize(size.Value)}");
        if (available.PublishedAt is { } publishedAt) metaParts.Add(publishedAt.ToLocalTime().ToString("yyyy-MM-dd"));
        NewVersionMetaText.Text = string.Join(" · ", metaParts);

        string notes = ReleaseParser.FormatReleaseNotes(available.Notes);
        ReleaseNotesText.Text = notes;
        ReleaseNotesText.Visibility = string.IsNullOrWhiteSpace(notes) ? Visibility.Collapsed : Visibility.Visible;

        bool downloading = updates.Phase == UpdatePhase.Downloading;
        bool ready = updates.Phase == UpdatePhase.Ready;
        UpdateProgressPanel.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        if (downloading && updates.Progress is { } progress)
        {
            bool determinate = progress.Stage == UpdateStage.Downloading && progress.Fraction is not null;
            UpdateProgressBar.IsIndeterminate = !determinate;
            if (determinate) UpdateProgressBar.Value = progress.Fraction!.Value * 100d;
            UpdateProgressText.Text = FormatProgress(progress);
        }

        bool showError = !downloading && !string.IsNullOrWhiteSpace(updates.LastError);
        UpdateErrorText.Text = updates.LastError ?? "";
        UpdateErrorText.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;

        UseUpdateProxy.IsEnabled = updates.Phase == UpdatePhase.Available;
        DownloadUpdateButton.Visibility = updates.Phase == UpdatePhase.Available && available.CanAutoUpdate ? Visibility.Visible : Visibility.Collapsed;
        CancelDownloadButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        RestartAndUpdateButton.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        OpenReleasePageButton.Visibility = !string.IsNullOrWhiteSpace(available.ReleasePageUrl) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task DetectUpdateProxyAsync(ReleaseInfo release)
    {
        bool detected = await Task.Run(() => UpdateDownloader.HasProxy(release, HttpClient.DefaultProxy));
        if (ReferenceEquals(_proxyCheckedRelease, release) && detected)
            UpdateProxyPanel.Visibility = Visibility.Visible;
    }

    private static string BuildUpdateSummary(AppUpdateService updates)
    {
        if (updates.Phase == UpdatePhase.Checking) return "正在连接 Gitee / GitHub 检查新版本…";
        if (updates.Phase == UpdatePhase.Failed && !string.IsNullOrWhiteSpace(updates.LastError)) return updates.LastError;
        if (updates.Phase == UpdatePhase.Ready && updates.Available is not null)
            return $"新版本 v{updates.Available.Version} 已下载并校验通过，随时可以重启更新";

        var parts = new List<string>();
        if (updates.Phase == UpdatePhase.UpToDate) parts.Add("已是最新版本");
        else if (updates.Available is not null) parts.Add($"有新版本 v{updates.Available.Version}");

        if (updates.LastCheckedUtc is { } checkedAt)
        {
            parts.Add($"上次检查：{checkedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        else if (parts.Count == 0)
        {
            parts.Add("尚未检查更新");
        }

        if (updates.Available is null && !string.IsNullOrWhiteSpace(updates.LastSource)) parts.Add($"来源：{updates.LastSource}");
        return string.Join(" · ", parts);
    }

    private static string FormatProgress(UpdateProgress progress) => progress.Stage switch
    {
        UpdateStage.Selecting => "正在比较 GitHub 和 Gitee 的下载速度…",
        UpdateStage.Preparing => $"正在检查 {progress.Source} 的分段下载支持…",
        UpdateStage.Switching => $"正在切换到 {progress.Source}，重新核对 SHA256…",
        UpdateStage.Retrying => $"正在改用 {progress.Connections} 路连接重试…",
        UpdateStage.Checksum => "正在获取 SHA256 校验清单…",
        UpdateStage.Merging => $"正在合并 {progress.PartCount} 个分块…",
        UpdateStage.Verifying => "正在校验安装包 SHA256…",
        UpdateStage.Extracting => "校验通过，正在解压验证程序文件…",
        _ => FormatDownloadProgress(progress),
    };

    private static string FormatDownloadProgress(UpdateProgress progress)
    {
        string prefix = progress.Connections > 1
            ? $"{progress.Connections} 路并行下载 · 已完成 {progress.PartIndex}/{progress.PartCount} 块"
            : "正在下载安装包";
        string size = progress.Total is > 0
            ? $"{AppUpdateService.FormatSize(progress.Downloaded)} / {AppUpdateService.FormatSize(progress.Total.Value)}（{progress.Fraction!.Value * 100:0}%）"
            : AppUpdateService.FormatSize(progress.Downloaded);
        string speed = progress.BytesPerSecond >= 1024 ? $" · {AppUpdateService.FormatSize((long)progress.BytesPerSecond)}/s" : "";
        return $"{prefix} · {size}{speed}";
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs args)
    {
        await App.Services.Updates.CheckAsync();
    }

    private async void OnDownloadUpdateClick(object sender, RoutedEventArgs args)
    {
        await App.Services.Updates.DownloadAsync(UseUpdateProxy.IsChecked == true);
    }

    private void OnCancelDownloadClick(object sender, RoutedEventArgs args)
    {
        App.Services.Updates.CancelDownload();
    }

    private async void OnRestartAndUpdateClick(object sender, RoutedEventArgs args)
    {
        AppUpdateService updates = App.Services.Updates;
        if (updates.ResolveInstallRoot(out string reason) is null)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "无法自动替换当前目录",
                Content = reason + "\n\n新版本安装包已下载并通过 SHA256 校验，可打开下载目录手动替换。",
                PrimaryButtonText = "打开下载目录",
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                if (!string.IsNullOrWhiteSpace(updates.ReadyZipPath) && File.Exists(updates.ReadyZipPath))
                    FileActions.OpenExportFolder(updates.ReadyZipPath);
                else
                    OpenDirectory(updates.ReadyPackageRoot ?? updates.UpdatesRoot);
            }
            return;
        }

        bool busy = App.Services.Task.ShowStop || App.Services.Exports.IsExporting || App.Services.Task.IsExporting;
        if (busy)
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "当前有任务正在进行",
                Content = "正在提取题目或导出文件。现在重启更新会中断当前任务（已保存的题目不会丢失），确认继续吗？",
                PrimaryButtonText = "仍然重启并更新",
                CloseButtonText = "稍后再更新",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }

        if (!updates.TryStartInstall(out string error))
        {
            SetStatus(error);
            UpdateErrorText.Text = error;
            UpdateErrorText.Visibility = Visibility.Visible;
            return;
        }

        App.MainWindow?.Close();
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs args)
    {
        string? url = App.Services.Updates.Available?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        SetStatus(FileActions.TryOpen(url, out string error) ? "已打开发布页" : "打开发布页失败：" + error);
    }

    private static void SelectByTag(ComboBox comboBox, string value)
    {
        for (int index = 0; index < comboBox.Items.Count; index++)
        {
            if (comboBox.Items[index] is ComboBoxItem item
                && string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedIndex = index;
                return;
            }
        }

        if (comboBox.Items.Count > 0) comboBox.SelectedIndex = 0;
    }

    private static string ReadTag(ComboBox comboBox, string fallback)
    {
        return comboBox.SelectedItem is ComboBoxItem item
            ? item.Tag?.ToString() ?? fallback
            : fallback;
    }
}
