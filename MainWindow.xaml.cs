using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;

namespace LocalLlm.Gui;

public sealed partial class MainWindow : Window
{
    private readonly ProcessRunner runner = new();
    private readonly Queue<string> logs = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer spinnerTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ServerStartupStatus serverStatus = new();
    private Settings settings = new();
    private bool ready, checking, closing;
    private string page = "chat";
    private bool historyExpanded = true;
    private Action? saveServerSettings;
    private string activeSystemPrompt = "";
    private string activeServerExe = "";

    private void SaveServerChanges() => Execute(() => saveServerSettings?.Invoke());
    private bool localVisionEnabled;
    private Button[] cliButtons = Array.Empty<Button>();
    private bool activeServerLanAccess, codexLanStartAttempted, codexLanReady;
    private string codexLanError = "", lanModel = "";
    private TextBlock? codexLanStatus;
    private ComboBox? codexLanAddress;
    private Button? copyCodexLanCommand, retryCodexLanProxy;
    private bool ServerActive => serverStatus.IsConnected || serverStatus.IsStarting || runner.IsRunning("llama-server");

    public MainWindow()
    {
        InitializeComponent();
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        RequestLogHandler.Recorded += OnRequestRecorded;
        Title = "Local LLM — ローカル AI ワークスペース";
        InitializeWindowChrome();
        ResizeInitialWindow();
        try { settings = Settings.Load(); } catch (Exception e) { ShowError("設定ファイルを読み込めません: " + e.Message); }
        ApplyAppearance();
        activeSystemPrompt = settings.CustomSystemPrompt;
        activeServerExe = settings.ServerExe;
        activeServerLanAccess = settings.ServerLanAccess;
        ApplyAppScale();
        runner.Log += message => DispatcherQueue.TryEnqueue(() => {
            AddLog(message);
            if (message.StartsWith("[llama-server] ", StringComparison.Ordinal)) { serverStatus.ObserveLog(message); UpdateStatus(); }
        });
        runner.Exited += (name, code, stopRequested) => DispatcherQueue.TryEnqueue(() => {
            if (closing) return;
            if (name == "llama-server") { serverStatus.Finish(code, stopRequested); StopCodexLanProxy(); }
            else if (name == CodexLanConnection.ProcessName) {
                codexLanReady = false;
                if (!stopRequested) codexLanError = "LAN 接続を起動できませんでした。ログを確認して再試行してください。";
            }
            else return;
            UpdateStatus();
            if (code != 0 && !stopRequested)
            {
                var advice = name == "llama-server" && serverStatus.FailureAdvice.Length > 0
                    ? serverStatus.FailureAdvice : "ログを確認してください。";
                ShowError($"{name} が終了しました（コード {code}）。{advice}");
            }
        });
        timer.Tick += async (_, _) => await RefreshStatusAsync();
        spinnerTimer.Tick += (_, _) => { serverStatus.Tick(); UpdateStatus(); };
        Closed += (_, _) => { closing = true; RequestLogHandler.Recorded -= OnRequestRecorded; timer.Stop(); spinnerTimer.Stop(); runner.Dispose(); http.Dispose(); };
        ready = true;
        InitializeEditor();
        InitializeGit();
        InitializeChat();
        InitializeInvestigation();
        Closed += (_, _) => CloseMcp();
        RestoreHistoryLayout();
        BuildPage();
        timer.Start();
        _ = RefreshStatusAsync();
    }

    private void OnScaleHostSizeChanged(object sender, SizeChangedEventArgs args) => ApplyAppScale();

    private void ApplyAppearance()
    {
        ScaleHost.RequestedTheme = settings.AppTheme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        SystemBackdrop = settings.AppBackdrop == "acrylic" ? new DesktopAcrylicBackdrop() : new MicaBackdrop();
    }

    private void ApplyAppScale()
    {
        if (RootLayout == null || ScaleHost.ActualWidth <= 0 || ScaleHost.ActualHeight <= 0) return;
        // Measure at the logical size before scaling so all panes fit inside the window.
        RootLayout.Width = ScaleHost.ActualWidth / settings.AppScale;
        RootLayout.Height = ScaleHost.ActualHeight / settings.AppScale;
    }

    private void InitializeWindowChrome()
    {
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            // TitleBar handles caption insets, drag/passthrough regions and DPI
            // changes, retaining native maximize, snap, system menu and close.
            SetTitleBar(AppTitleBar);
            UpdateCaptionColors();
            RootLayout.ActualThemeChanged += (_, _) => UpdateCaptionColors();
        }
        else
        {
            AppTitleBar.Visibility = Visibility.Collapsed;
        }
    }
    private void UpdateCaptionColors()
    {
        var dark = RootLayout.ActualTheme == ElementTheme.Dark;
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        titleBar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.DarkGray : Microsoft.UI.Colors.Gray;
        titleBar.ButtonHoverBackgroundColor = dark ? Microsoft.UI.Colors.DimGray : Microsoft.UI.Colors.LightGray;
        titleBar.ButtonHoverForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        titleBar.ButtonPressedBackgroundColor = dark ? Microsoft.UI.Colors.Gray : Microsoft.UI.Colors.Silver;
        titleBar.ButtonPressedForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }
    private void ResizeInitialWindow()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var size = WindowSizing.InitialClientSize(scale, work.Width, work.Height);
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(size.Width, size.Height));
        var outer = AppWindow.Size;
        AppWindow.Move(new Windows.Graphics.PointInt32(work.X + Math.Max(0, (work.Width - outer.Width) / 2),
            work.Y + Math.Max(0, (work.Height - outer.Height) / 2)));
    }
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void OnPaneToggleRequested(TitleBar sender, object args)
    {
        if (page != "chat") return;
        historyExpanded = !historyExpanded;
        HistoryPane.Visibility = historyExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddLog(string message)
    {
        if (closing) return;
        logs.Enqueue($"{DateTime.Now:HH:mm:ss} {message}");
        while (logs.Count > 600) logs.Dequeue();
        if (page == "logs") UpdateLogView();
    }
    private void UpdateLogView()
    {
        var text = string.Join(Environment.NewLine, logs);
        if (LogView.Text == text) return;
        var offset = LogScroll.VerticalOffset;
        LogView.Text = text;
        // Restore after layout so the new scroll extent is used, without animation.
        LogScroll.UpdateLayout();
        LogScroll.ChangeView(null, offset, null, disableAnimation: true);
    }
    private readonly Dictionary<InfoBar, DispatcherTimer> notificationTimers = new();
    private readonly HashSet<InfoBar> hoveredNotifications = new();
    private void ShowError(string message)
    {
        var notice = new InfoBar { Severity = InfoBarSeverity.Error, Title = "操作を完了できません", IsClosable = true,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(0, 0, 0, 12) } };
        var dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        notificationTimers.Add(notice, dismissTimer);
        dismissTimer.Tick += (_, _) => notice.IsOpen = false;
        notice.Closed += (_, _) => {
            dismissTimer.Stop(); notificationTimers.Remove(notice); hoveredNotifications.Remove(notice); Notifications.Children.Remove(notice);
            if (Notifications.Children.Count == 0) NotificationScroll.Visibility = Visibility.Collapsed;
        };
        notice.PointerEntered += (_, _) => { hoveredNotifications.Add(notice); dismissTimer.Stop(); };
        notice.PointerExited += (_, _) => { hoveredNotifications.Remove(notice); if (settings.DismissErrorsAutomatically) dismissTimer.Start(); };
        Notifications.Children.Add(notice); NotificationScroll.Visibility = Visibility.Visible; notice.IsOpen = true;
        if (settings.DismissErrorsAutomatically) dismissTimer.Start();
        NotificationScroll.UpdateLayout(); NotificationScroll.ChangeView(null, NotificationScroll.ScrollableHeight, null);
        AddLog(message);
    }
    private void Execute(Action action)
    {
        try { action(); } catch (Exception e) { ShowError(e.Message); }
    }
    private string Script(string name)
    {
        var path = Path.Combine(settings.RepositoryRoot, name);
        if (!File.Exists(path)) throw new FileNotFoundException("起動スクリプトが見つかりません。GUI と起動スクリプトの配置を確認してください。", path);
        return path;
    }
    private void StartScript(string name, string script, Dictionary<string, string?>? args = null)
    {
        runner.Start(name, ProcessRunner.PowerShell, settings.RepositoryRoot,
            ProcessRunner.ScriptArguments(Script(script), args ?? new()));
    }
    private void OnMenuClick(object sender, RoutedEventArgs args)
    {
        if (!ready || sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton item) return;
        page = item.Tag.ToString()!;
        BuildPage();
    }
    private TextBox Input(string label, string value = "", bool multiline = false)
    {
        var box = new TextBox { Header = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Text = value, HorizontalAlignment = HorizontalAlignment.Stretch, TextWrapping = TextWrapping.Wrap, AcceptsReturn = multiline };
        Form.Children.Add(box); return box;
    }
    private NumberBox Number(string label, int value, int min, int max, int step = 1)
    {
        var box = new NumberBox { Header = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Value = value, Minimum = min, Maximum = max, SmallChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = Math.Min(280, Form.Width), HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        Form.Children.Add(box); return box;
    }
    private StackPanel? settingGroup;
    private void BeginSettingGroup()
    {
        var group = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='8' HorizontalAlignment='Stretch' />");
        settingGroup = new StackPanel { Spacing = 0 };
        group.Child = settingGroup;
        Form.Children.Add(group);
    }
    private T SettingCard<T>(string title, string description, T control) where T : FrameworkElement
    {
        Form.Children.Remove(control);
        if (control is TextBox text) text.Header = null;
        if (control is NumberBox number) number.Header = null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, title);
        var card = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='0' Padding='20,14' MinHeight='64' HorizontalAlignment='Stretch' />");
        var layout = new Grid { ColumnSpacing = 24 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var label = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(new TextBlock { Text = title, FontSize = 16, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(description))
            label.Children.Add(new TextBlock { Text = description, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
        control.VerticalAlignment = VerticalAlignment.Center;
        FrameworkElement editor = control;
        if (control is ToggleSwitch toggle)
        {
            toggle.MinWidth = 0;
            toggle.OnContent = null;
            toggle.OffContent = null;
            toggle.Width = 40;
            var state = new TextBlock { Text = toggle.IsOn ? "有効" : "無効", VerticalAlignment = VerticalAlignment.Center };
            toggle.Toggled += (_, _) => state.Text = toggle.IsOn ? "有効" : "無効";
            var togglePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
            togglePanel.Children.Add(state);
            togglePanel.Children.Add(toggle);
            editor = togglePanel;
        }
        layout.Children.Add(label);
        layout.Children.Add(editor);
        card.Child = layout;
        void Arrange(double width)
        {
            if (!double.IsFinite(width)) width = 920;
            var compact = width < 680;
            Grid.SetColumn(editor, compact ? 0 : 1);
            Grid.SetRow(editor, compact ? 1 : 0);
            layout.RowSpacing = compact ? 12 : 0;
            editor.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            var available = Math.Max(0, width - 40);
            editor.Width = control is ToggleSwitch or Microsoft.UI.Xaml.Controls.Button ? double.NaN : Math.Min(control is NumberBox ? 180 : compact ? available : Math.Min(600, available * 0.55), available);
            editor.MaxWidth = available;
        }
        card.SizeChanged += (_, args) => Arrange(args.NewSize.Width);
        Arrange(Form.Width);
        if (settingGroup == null) BeginSettingGroup();
        if (settingGroup!.Children.LastOrDefault() is Border previous) previous.BorderThickness = new Thickness(0, 0, 0, 1);
        settingGroup.Children.Add(card);
        return control;
    }
    private static int Read(NumberBox box)
    {
        if (double.IsNaN(box.Value) || box.Value != Math.Truncate(box.Value) || box.Value < box.Minimum || box.Value > box.Maximum)
            throw new ArgumentException($"{(box.Header as TextBlock)?.Text ?? Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(box)} に範囲内の整数を指定してください。");
        return checked((int)box.Value);
    }
    private void OnFormSizeChanged(object sender, SizeChangedEventArgs args)
    {
        ResizeForm(args.NewSize.Width);
    }
    private void ResizeForm(double width)
    {
        Form.Width = Math.Max(0, page is "server" or "cli" ? width - 12 : Math.Min(920, width - 16));
        foreach (var number in Form.Children.OfType<NumberBox>()) number.Width = Math.Min(280, Form.Width);
    }

    private Button Button(string label, Action action)
    {
        var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, HorizontalAlignment = HorizontalAlignment.Left }; button.Click += (_, _) => Execute(action); Form.Children.Add(button); return button;
    }
    private void BuildPage()
    {
        HistoryPane.Visibility = page == "chat" && historyExpanded ? Visibility.Visible : Visibility.Collapsed;
        AppTitleBar.IsPaneToggleButtonVisible = page == "chat";
        foreach (var menu in MenuRail.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>()) menu.IsChecked = menu.Tag.ToString() == page;
        PageTitle.Text = page switch { "chat" => currentChat?.Title ?? "チャット", "investigation" => "脆弱性診断 · プロトタイプ", "server" => "llama-server", "requests" => "LLM 通信ログ", "cli" => "Claude / Codex", _ => "ログ" };
        PageTitle.Visibility = page == "chat" ? Visibility.Collapsed : Visibility.Visible;
        PageLayout.RowSpacing = page == "chat" ? 0 : 16;
        // The resize handle occupies the last 8 pixels of HistoryPane: its center
        // is 4 pixels from both the sidebar content and the adjacent page.
        PageLayout.Padding = page == "chat" ? new Thickness(0, 6, 8, 8) : new Thickness(0, 6, 24, 20);
        ChatWorkspaceLayout.Visibility = page == "chat" ? Visibility.Visible : Visibility.Collapsed;
        RefreshGitContext();
        InvestigationPanel.Visibility = page == "investigation" ? Visibility.Visible : Visibility.Collapsed;
        saveServerSettings = null;
        ServerCommandBar.Visibility = page == "server" ? Visibility.Visible : Visibility.Collapsed;
        cliButtons = Array.Empty<Button>();
        codexLanStatus = null; codexLanAddress = null; copyCodexLanCommand = null; retryCodexLanProxy = null;
        Form.Children.Clear();
        settingGroup = null;
        Form.Spacing = 16;
        ResizeForm(FormScroll.ActualWidth);
        FormScroll.Visibility = page is "logs" or "requests" or "chat" or "investigation" ? Visibility.Collapsed : Visibility.Visible;
        RequestLogPanel.Visibility = page == "requests" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "requests") _ = EnsureRequestEditorAsync();
        LogScroll.Visibility = page == "logs" ? Visibility.Visible : Visibility.Collapsed;
        UpdateChatControls();
        UpdateEditorLayout();
        switch (page)
        {
            case "server":
                SettingCard("アプリ操作 MCP", "この PC 上の AI クライアントにアプリ操作を許可します。", Button("MCP 接続を管理", () => _ = ShowMcpAsync()));
                BeginSettingGroup();
                string[] themes = ["auto", "light", "dark"];
                ComboBox theme = SettingCard("テーマ", "変更はすぐに反映され、自動保存されます。",
                    new ComboBox { ItemsSource = new[] { "自動", "ライト", "ダーク" }, SelectedIndex = Math.Max(0, Array.IndexOf(themes, settings.AppTheme)) });
                theme.SelectionChanged += (_, _) => Execute(() => {
                    if (theme.SelectedIndex < 0) return;
                    settings.AppTheme = themes[theme.SelectedIndex];
                    ApplyAppearance(); settings.Save();
                });
                string[] backdrops = ["mica", "acrylic"];
                ComboBox backdrop = SettingCard("背景素材", "変更はすぐに反映され、自動保存されます。",
                    new ComboBox { ItemsSource = new[] { "Mica", "アクリル" }, SelectedIndex = Math.Max(0, Array.IndexOf(backdrops, settings.AppBackdrop)) });
                backdrop.SelectionChanged += (_, _) => Execute(() => {
                    if (backdrop.SelectedIndex < 0) return;
                    settings.AppBackdrop = backdrops[backdrop.SelectedIndex];
                    ApplyAppearance(); settings.Save();
                });
                var scaleOptions = new[] { 75, 80, 90, 100, 110, 125, 150 };
                var appScale = SettingCard("表示倍率", "文字・ボタン・余白を含むアプリ全体の倍率。変更はすぐに反映され、自動保存されます。",
                    new ComboBox { ItemsSource = scaleOptions.Select(value => $"{value}%").ToArray(), SelectedIndex = Array.IndexOf(scaleOptions, (int)Math.Round(settings.AppScale * 100)) });
                appScale.SelectionChanged += (_, _) => Execute(() => {
                    if (appScale.SelectedIndex < 0) return;
                    settings.AppScale = scaleOptions[appScale.SelectedIndex] / 100.0;
                    ApplyAppScale();
                    settings.Save();
                });
                var dismissErrors = SettingCard("エラー通知を自動で閉じる", "有効の場合、エラー通知を3秒後に閉じます。通知にポインターを置いている間は閉じません。", new ToggleSwitch { IsOn = settings.DismissErrorsAutomatically });
                dismissErrors.Toggled += (_, _) => Execute(() => {
                    settings.DismissErrorsAutomatically = dismissErrors.IsOn;
                    settings.Save();
                    foreach (var (notice, timer) in notificationTimers) { timer.Stop(); if (dismissErrors.IsOn && !hoveredNotifications.Contains(notice)) timer.Start(); }
                });
                BeginSettingGroup();
                var prompt = SettingCard("カスタムシステムプロンプト", "内蔵チャットの既定の指示に追加します。自動保存され、ローカルサーバー稼働中の変更は次回起動時に反映されます。",
                    Input("カスタムシステムプロンプト", settings.CustomSystemPrompt, true));
                prompt.MinHeight = 100;
                prompt.MaxHeight = 260;
                prompt.PlaceholderText = "例：回答の最初に結論を書いてください。";
                prompt.TextChanged += (_, _) => Execute(() => {
                    settings.CustomSystemPrompt = prompt.Text;
                    settings.Save();
                });
                var outputCompression = SettingCard("コマンド出力の圧縮", "内蔵チャットで対応するビルド出力の定型行を省きます。変更は自動保存され、次のチャット送信から反映されます。", new ToggleSwitch { IsOn = settings.ChatOutputCompressionEnabled });
                outputCompression.Toggled += (_, _) => Execute(() => {
                    settings.ChatOutputCompressionEnabled = outputCompression.IsOn;
                    settings.Save();
                });
                BeginSettingGroup();
                var lanAccess = SettingCard("LAN に公開", "LAN 内で llama-server と Codex を利用できます。変更は自動保存され、次回起動時に反映されます。",
                    new ToggleSwitch { IsOn = settings.ServerLanAccess });
                lanAccess.Toggled += (_, _) => Execute(() => {
                    settings.ServerLanAccess = lanAccess.IsOn;
                    settings.Save();
                    UpdateCodexLanControls();
                });
                BeginSettingGroup();
                var model = Input("モデルの絶対パス", AssetPath(settings.ModelPath, Settings.DefaultModelPath));
                SettingCard("モデル", "サーバー設定は自動保存され、次回起動時に反映されます。GGUF モデルを選択してください。", FilePathEditor(model, "モデルを選択"));
                var mmproj = Input("対応する mmproj の絶対パス", AssetPath(settings.MmprojPath, Settings.DefaultMmprojPath));
                SettingCard("画像入力用 mmproj", "省略すると画像入力は無効です。", FilePathEditor(mmproj, "mmproj を選択"));
                var exe = Input("推論サーバーの絶対パス", AssetPath(settings.ServerExe, Settings.DefaultServerExe));
                SettingCard("推論サーバー", "標準は同梱の Rust / ROCm 基盤です。互換サーバーの実行ファイルも指定できます。", FilePathEditor(exe, "推論サーバーを選択", ".exe"));
                Action saveRuntimeOptions = BuildServerRuntimeSettings(exe);
                foreach (var path in new[] { model, mmproj, exe })
                    path.TextChanged += (_, _) => SaveServerChanges();
                saveServerSettings = () => {
                    var modelPath = AssetPath(model.Text, Settings.DefaultModelPath);
                    var mmprojPath = AssetPath(mmproj.Text, Settings.DefaultMmprojPath);
                    var serverExe = AssetPath(exe.Text, Settings.DefaultServerExe);
                    saveRuntimeOptions();
                    settings.ModelPath = modelPath; settings.MmprojPath = mmprojPath; settings.ServerExe = serverExe;
                    settings.Save();
                    UpdateChatStatus();
                };
                UpdateServerControls();
                BeginSettingGroup();
                var autoSave = SettingCard("エディタの自動保存", "ファイル編集から約1秒後に保存します。無効の場合は Ctrl+S で保存します。", new ToggleSwitch { IsOn = settings.EditorAutoSave });
                autoSave.Toggled += (_, _) => Execute(() => { settings.EditorAutoSave = autoSave.IsOn; settings.Save(); FileEditor.AutoSaveEnabled = autoSave.IsOn; });
                var wordWrap = SettingCard("エディタの折り返し", "長い行をエディタの幅に合わせて表示します。ファイルの改行は変更しません。", new ToggleSwitch { IsOn = settings.EditorWordWrap });
                wordWrap.Toggled += (_, _) => Execute(() => { settings.EditorWordWrap = wordWrap.IsOn; settings.Save(); FileEditor.WordWrapEnabled = wordWrap.IsOn; });
                BeginSettingGroup();
                SettingCard("Playwright MCP", "ウェブ検索に必要なセットアップ手順を表示します。", Button("設定手順を開く", () => _ = ShowPlaywrightSetupAsync()));
                break;
            case "cli":
                var workingDirectory = Input("作業ディレクトリ", string.IsNullOrWhiteSpace(settings.CliWorkingDirectory) ? settings.RepositoryRoot : settings.CliWorkingDirectory);
                Form.Children.Remove(workingDirectory);
                workingDirectory.Header = null;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(workingDirectory, "作業ディレクトリ");
                var directoryEditor = new Grid { ColumnSpacing = 8 };
                directoryEditor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                directoryEditor.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var pickDirectory = Button("参照", () => _ = PickCliDirectoryAsync(workingDirectory));
                Form.Children.Remove(pickDirectory);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pickDirectory, "作業フォルダーを選択");
                ToolTipService.SetToolTip(pickDirectory, "フォルダーを選択");
                pickDirectory.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(pickDirectory, 1);
                directoryEditor.Children.Add(workingDirectory);
                directoryEditor.Children.Add(pickDirectory);
                SettingCard("作業ディレクトリ", "CLI を開くフォルダー。選択時と起動時に保存されます。", directoryEditor);
                var capture = SettingCard("通信キャプチャー", "次回 CLI 起動時に mitmweb で通信をキャプチャーします。", new ToggleSwitch());
                BeginSettingGroup();
                cliButtons = new[] {
                    SettingCard("Claude Code", "llama-server に接続して Windows Terminal で開きます。", Button("Claude Code を開く", () => OpenCli("Start-LocalClaude.ps1", capture.IsOn, workingDirectory.Text))),
                    SettingCard("Codex CLI", "llama-server に接続して Windows Terminal で開きます。", Button("Codex CLI を開く", () => OpenCli("Start-LocalCodex.ps1", capture.IsOn, workingDirectory.Text)))
                };
                foreach (var button in cliButtons) button.IsEnabled = serverStatus.IsConnected;
                BeginSettingGroup();
                codexLanStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right };
                var lanState = new Grid { ColumnSpacing = 12 };
                lanState.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                lanState.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                retryCodexLanProxy = Button("再試行", () => { codexLanStartAttempted = false; codexLanError = ""; _ = RefreshStatusAsync(); UpdateCodexLanControls(); });
                Form.Children.Remove(retryCodexLanProxy);
                Grid.SetColumn(retryCodexLanProxy, 1);
                lanState.Children.Add(codexLanStatus); lanState.Children.Add(retryCodexLanProxy);
                SettingCard("Codex の LAN 接続", "llama-server 設定の「LAN に公開」を有効にして起動してください。", lanState);
                var lanUrls = CodexLanConnection.BaseUrls();
                codexLanAddress = new ComboBox { ItemsSource = lanUrls, HorizontalAlignment = HorizontalAlignment.Stretch };
                codexLanAddress.SelectedIndex = lanUrls.Length > 0 ? 0 : -1;
                codexLanAddress.SelectionChanged += (_, _) => UpdateCodexLanControls();
                SettingCard("接続先", "別 PC から接続できる IP アドレスを選択します。TCP 8087 を使用します。", codexLanAddress);
                copyCodexLanCommand = SettingCard("別 PC 用の起動コマンド", "別 PC の Bash で、操作したいフォルダーから実行してください。", Button("コマンドをコピー", CopyCodexLanCommand));
                UpdateCodexLanControls();
                break;
            case "logs": UpdateLogView(); break;
        }
    }
    private async Task ShowPlaywrightSetupAsync()
    {
        try
        {
            var folder = Path.Combine(settings.RepositoryRoot, "BrowserSearch");
            var command = "Set-Location -LiteralPath '" + folder.Replace("'", "''") + "'\nnpm ci";
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = "このアプリのウェブ検索には Node.js 20 以降と Microsoft Edge が必要です。配布版に依存パッケージが含まれる場合、手順 2 は不要です。", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock { Text = "1. Node.js と npm をインストールし、PowerShell で node --version と npm --version を確認します。\n2. 下のコマンドを PowerShell で実行します。インストール先に書き込み権限が必要です。\n3. チャットのツール設定でウェブ検索を有効にして検索します。", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBox { Text = command, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = RootLayout.XamlRoot, Title = "Playwright MCP の設定手順", Content = content, PrimaryButtonText = "公式ドキュメント", CloseButtonText = "閉じる" };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                Process.Start(new ProcessStartInfo("https://playwright.dev/mcp/installation") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError("設定手順を開けません: " + ex.Message); }
    }

    private string AssetPath(string? path, string defaultPath)
    {
        var value = Settings.UnquotePath(path);
        if (string.IsNullOrWhiteSpace(value)) value = defaultPath;
        return string.IsNullOrWhiteSpace(value) ? "" : Path.GetFullPath(Environment.ExpandEnvironmentVariables(value), settings.RepositoryRoot);
    }
    private Grid FilePathEditor(TextBox input, string label, string extension = ".gguf")
    {
        Form.Children.Remove(input); input.Header = null;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var button = new Button { Content = "参照" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => ShowFileBrowser(input.Text, false, false, new[] { extension }, paths => input.Text = paths[0]);
        Grid.SetColumn(button, 1); grid.Children.Add(input); grid.Children.Add(button); return grid;
    }
    private async void ShowServerValidationError(string message)
    {
        try { await new ContentDialog { XamlRoot = RootLayout.XamlRoot, Title = "サーバーを起動できません", Content = message, CloseButtonText = "閉じる" }.ShowAsync(); }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
    }
    private void OnToggleServer(object sender, RoutedEventArgs e) => Execute(() => {
        if (runner.IsRunning("llama-server")) { StopCodexLanProxy(); runner.Stop("llama-server"); return; }
        if (ServerActive) return;
        saveServerSettings?.Invoke();
        StartServer(new() { ["ModelPath"] = settings.ModelPath, ["MmprojPath"] = settings.MmprojPath, ["ServerExe"] = settings.ServerExe });
    });
    private void StartServer(Dictionary<string, string?> args, bool reportValidationInGui = true)
    {
        if (serverStatus.IsStarting || runner.IsRunning("llama-server")) return;
        if (serverStatus.IsConnected) return;
        var modelPath = AssetPath(args.GetValueOrDefault("ModelPath"), Settings.DefaultModelPath);
        var mmprojPath = AssetPath(args.GetValueOrDefault("MmprojPath"), Settings.DefaultMmprojPath);
        var exePath = AssetPath(args.GetValueOrDefault("ServerExe"), Settings.DefaultServerExe);
        void ValidationError(string message)
        {
            if (!reportValidationInGui) throw new InvalidOperationException(message);
            ShowServerValidationError(message);
        }
        if (modelPath.Length == 0) { ValidationError("モデルが選択されていません。サーバー設定で GGUF モデルを選択してください。"); return; }
        if (!File.Exists(modelPath)) { ValidationError("モデルが見つかりません: " + modelPath); return; }
        bool useLlamaCpp = !Settings.IsNativeServer(exePath);
        if (mmprojPath.Length > 0 && useLlamaCpp && !File.Exists(mmprojPath))
        { ValidationError("画像入力用 mmproj が見つかりません: " + mmprojPath); return; }
        args["ModelPath"] = modelPath; args["MmprojPath"] = mmprojPath; args["ServerExe"] = exePath;
        localVisionEnabled = mmprojPath.Length > 0 && useLlamaCpp;
        AddServerRuntimeArguments(args, useLlamaCpp);
        if (settings.ServerLanAccess) args["LanAccess"] = null;
        else args.Remove("LanAccess");
        StopCodexLanProxy();
        activeSystemPrompt = settings.CustomSystemPrompt;
        activeServerExe = exePath;
        activeServerLanAccess = settings.ServerLanAccess;
        serverStatus.Begin(); UpdateStatus();
        try { StartScript("llama-server", "Start-LlamaServer.ps1", args); }
        catch { serverStatus.Failed(); UpdateStatus(); throw; }
    }
    private void UpdateServerControls()
    {
        var active = ServerActive;
        ServerStartButton.Label = active ? "llama-server を終了" : "llama-server を起動";
        var symbol = active ? Symbol.Stop : Symbol.Play;
        if (ServerStartButton.Icon is SymbolIcon icon && icon.Symbol != symbol) icon.Symbol = symbol;
        ServerStartButton.IsEnabled = !active || runner.IsRunning("llama-server");
        LlamaStatusButton.IsEnabled = ServerStartButton.IsEnabled;
        var statusAction = active ? "llama-server を停止" : "llama-server を起動して接続";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LlamaStatusButton, statusAction);
        ToolTipService.SetToolTip(LlamaStatusButton, active && !runner.IsRunning("llama-server")
            ? "このアプリで起動したサーバーだけ終了できます。" : statusAction);
        ToolTipService.SetToolTip(ServerStartButton, active && !runner.IsRunning("llama-server")
            ? "このアプリで起動したサーバーだけ終了できます。" : null);
    }
    private void UpdateStatus()
    {
        if (closing) return;
        UpdateServerControls();
        foreach (var button in cliButtons) button.IsEnabled = serverStatus.IsConnected;
        UpdateChatControls();
        UpdateCodexLanControls();
        SetConnectionStatus(LlamaStatusPrefix, LlamaStatusState, LlamaStatusDetail, "llama-server", serverStatus.Spinner, serverStatus.Message);
        if (settings.ChatProvider == "gemini") { LlamaStatusPrefix.Text = "Gemini: "; LlamaStatusState.Text = ""; LlamaStatusDetail.Text = "選択中"; }
        var starting = serverStatus.IsStarting;
        var interval = TimeSpan.FromSeconds(starting ? 1 : 5);
        if (timer.Interval != interval) timer.Interval = interval;
        if (starting && !spinnerTimer.IsEnabled) spinnerTimer.Start();
        else if (!starting) spinnerTimer.Stop();
    }
    private static void SetConnectionStatus(Microsoft.UI.Xaml.Documents.Run prefix, Microsoft.UI.Xaml.Documents.Run state,
        Microsoft.UI.Xaml.Documents.Run detail, string service, string spinner, string message)
    {
        prefix.Text = $"{spinner}{service}: ";
        var keyword = message.StartsWith("接続済み", StringComparison.Ordinal) ? "接続済み" : message == "未接続" ? "未接続" : "";
        state.Text = keyword;
        detail.Text = message[keyword.Length..];
        var resource = keyword == "接続済み" ? "SystemFillColorSuccessBrush" : keyword == "未接続" ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush";
        state.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[resource];
    }
    private void EnsureCodexLanProxy()
    {
        if (closing || !serverStatus.IsConnected || !activeServerLanAccess || codexLanStartAttempted || runner.IsRunning(CodexLanConnection.ProcessName)) return;
        codexLanStartAttempted = true;
        try { StartScript(CodexLanConnection.ProcessName, Path.Combine("Cli", "Start-CodexLanProxy.ps1")); }
        catch (Exception e) { codexLanError = e.Message; ShowError("Codex の LAN 接続を起動できません: " + e.Message); }
    }
    private void StopCodexLanProxy()
    {
        runner.Stop(CodexLanConnection.ProcessName);
        codexLanReady = false; codexLanStartAttempted = false; codexLanError = "";
    }
    private void UpdateCodexLanControls()
    {
        if (codexLanStatus != null)
        {
            codexLanStatus.Text = !serverStatus.IsConnected ? "サーバーの起動待ち"
                : !activeServerLanAccess ? (settings.ServerLanAccess ? "サーバーを再起動すると LAN 接続が有効になります。" : "LAN への公開は無効です。")
                : codexLanError.Length > 0 ? codexLanError
                : codexLanReady ? "接続可能" : "LAN 接続を準備しています…";
            var available = codexLanStatus.Text == "接続可能";
            codexLanStatus.FontWeight = available ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            if (available) codexLanStatus.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
            else codexLanStatus.ClearValue(TextBlock.ForegroundProperty);
        }
        if (copyCodexLanCommand != null) copyCodexLanCommand.IsEnabled = codexLanReady && serverStatus.IsConnected && maximumChatContext is > 0 && lanModel.Length > 0 && codexLanAddress?.SelectedItem is string;
        if (retryCodexLanProxy != null) retryCodexLanProxy.Visibility = codexLanError.Length > 0 && !runner.IsRunning(CodexLanConnection.ProcessName) ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CopyCodexLanCommand()
    {
        if (!codexLanReady || codexLanAddress?.SelectedItem is not string url || maximumChatContext is not > 0 || lanModel.Length == 0) return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(CodexLanConnection.BashCommand(url, lanModel, maximumChatContext.Value));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }
    private Task PickCliDirectoryAsync(TextBox input)
    {
        ShowFileBrowser(input.Text, true, false, Array.Empty<string>(), paths => Execute(() => {
            input.Text = paths[0]; settings.CliWorkingDirectory = paths[0]; settings.Save();
        }));
        return Task.CompletedTask;
    }
    private void ShowFileBrowser(string initialPath, bool folders, bool multiple, string[] extensions, Action<string[]> selected)
    {
        var browser = new LocalLlm.Gui.Controls.EmbeddedFileBrowser(initialPath, folders, multiple, extensions);
        var hidden = RootLayout.Children.OfType<FrameworkElement>().Where(x => x != AppTitleBar && x != NotificationScroll).Select(x => (Element: x, x.Visibility)).ToArray();
        var previousFocus = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootLayout.XamlRoot) as Control;
        bool paneToggleVisible = AppTitleBar.IsPaneToggleButtonVisible;
        AppTitleBar.IsPaneToggleButtonVisible = false;
        foreach (var item in hidden) item.Element.Visibility = Visibility.Collapsed;
        Grid.SetRow(browser, 1); Grid.SetRowSpan(browser, 2);
        RootLayout.Children.Add(browser);
        bool closed = false;
        void Close() {
            if (closed) return;
            closed = true; RootLayout.Children.Remove(browser);
            AppTitleBar.IsPaneToggleButtonVisible = paneToggleVisible;
            foreach (var item in hidden) item.Element.Visibility = item.Visibility;
            previousFocus?.Focus(FocusState.Programmatic);
        }
        browser.Cancelled += Close;
        browser.Selected += paths => { Close(); if (!closing) selected(paths); };
    }
    private void OpenCli(string script, bool capture, string directory)
    {
        if (!serverStatus.IsConnected) return;
        // CLI launchers and their proxy dependencies are shipped with this GUI.
        // Never resolve a CLI PowerShell script from the backend folder setting.
        if (script is not ("Start-LocalClaude.ps1" or "Start-LocalCodex.ps1")) throw new ArgumentException("未対応の CLI です。");
        var localScript = Path.Combine(AppContext.BaseDirectory, "Cli", script);
        if (!File.Exists(localScript)) throw new FileNotFoundException("同梱の CLI 起動スクリプトが見つかりません。GUI を再ビルドしてください。", localScript);
        var directoryPath = Settings.UnquotePath(directory);
        var workingDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(
            string.IsNullOrWhiteSpace(directoryPath) ? settings.RepositoryRoot : directoryPath), settings.RepositoryRoot);
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException("作業ディレクトリが見つかりません: " + workingDirectory);
        settings.CliWorkingDirectory = workingDirectory;
        settings.Save();
        var terminalAlias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        var info = new ProcessStartInfo(File.Exists(terminalAlias) ? terminalAlias : "wt.exe") { WorkingDirectory = workingDirectory, UseShellExecute = true };
        foreach (var arg in new[] { "-w", "new", "new-tab", "--title", script == "Start-LocalClaude.ps1" ? "Claude Code" : "Codex CLI", "--startingDirectory", workingDirectory, ProcessRunner.PowerShell }) info.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-NoProfile", "-NoExit", "-ExecutionPolicy", "Bypass", "-EncodedCommand", ProcessRunner.EncodedScript(localScript, capture ? new Dictionary<string, string?> { ["Capture"] = null } : new()) }) info.ArgumentList.Add(arg);
        try { Process.Start(info)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { throw new InvalidOperationException("Windows Terminal を開けません。インストールと wt.exe の実行エイリアスを確認してください。", e); }
    }
    private async Task RefreshStatusAsync()
    {
        if (checking || closing) return;
        checking = true;
        try {
            var serverTask = ProbeAsync("http://127.0.0.1:9931/props");
            var proxyTask = ProbeAsync(CodexLanConnection.HealthUrl);
            await Task.WhenAll(serverTask, proxyTask);
            if (closing) return;
            var server = await serverTask;
            string model = "";
            maximumChatContext = null;
            if (server != null) try { maximumChatContext = ChatContextUsage.Maximum(System.Text.Json.Nodes.JsonNode.Parse(server)); } catch (JsonException) { }
            if (server != null) try { using var props = JsonDocument.Parse(server); if (props.RootElement.TryGetProperty("model_alias", out var alias)) model = alias.GetString() ?? ""; } catch (JsonException) { }
            if (server != null && !runner.IsRunning("llama-server")) {
                localVisionEnabled = false;
                try { using var props = JsonDocument.Parse(server); if (props.RootElement.ValueKind == JsonValueKind.Object && props.RootElement.TryGetProperty("modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Object && modalities.TryGetProperty("vision", out var vision)) localVisionEnabled = vision.ValueKind == JsonValueKind.True; } catch (JsonException) { }
            }
            serverStatus.SetConnection(server != null, model);
            lanModel = model;
            if (server != null) {
                codexLanReady = activeServerLanAccess && CodexLanConnection.IsReady(await proxyTask);
                if (codexLanReady) {
                    codexLanError = "";
                    codexLanStartAttempted = false;
                } else EnsureCodexLanProxy();
            } else StopCodexLanProxy();
            UpdateStatus();
        } catch (Exception e) { if (!closing) AddLog(e.Message); }
        finally { checking = false; }
    }
    private async Task<string?> ProbeAsync(string url)
    {
        try { using var response = await http.GetAsync(url); return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : null; }
        catch { return null; }
    }
}
