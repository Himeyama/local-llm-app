using System.Text.Json;
using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    private const string RequestEditorUrl = "https://request-editor.local/index.html";
    private Task? requestEditorInitialization;
    private bool requestEditorReady;
    private string requestEditorText = "";
    private double requestLogDragWidth, requestLogDragDistance;

    private void OnRequestLogSizeChanged(object sender, SizeChangedEventArgs args) => ApplyRequestLogWidth();

    private void ApplyRequestLogWidth()
    {
        if (RequestLogListColumn == null || RequestLogPanel == null || RequestLogPanel.ActualWidth <= 0) return;
        double available = Math.Max(0, RequestLogPanel.ActualWidth - 8);
        double minimum = Math.Min(200, available * 0.4);
        double maximum = available - Math.Min(240, available * 0.4);
        double preferred = double.IsFinite(settings.RequestLogListWidth) ? settings.RequestLogListWidth : 360;
        RequestLogListColumn.Width = new GridLength(Math.Clamp(preferred, minimum, maximum));
    }

    private void OnRequestLogResizeStarted(object sender, DragStartedEventArgs args)
    {
        requestLogDragWidth = RequestLogListColumn.ActualWidth;
        requestLogDragDistance = 0;
    }

    private void OnRequestLogResizeDelta(object sender, DragDeltaEventArgs args)
    {
        requestLogDragDistance += args.HorizontalChange;
        SetRequestLogWidth(requestLogDragWidth + requestLogDragDistance);
    }

    private void OnRequestLogResizeKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        args.Handled = true;
        SetRequestLogWidth(RequestLogListColumn.ActualWidth + (args.Key == VirtualKey.Right ? 16 : -16));
    }

    private void SetRequestLogWidth(double width)
    {
        double available = Math.Max(0, RequestLogPanel.ActualWidth - 8);
        if (available <= 0) return;
        settings.RequestLogListWidth = Math.Clamp(width, Math.Min(200, available * 0.4), available - Math.Min(240, available * 0.4));
        ApplyRequestLogWidth();
        try { settings.Save(); }
        catch (Exception ex) { ShowError("パネルの配置を保存できません: " + ex.Message); }
    }

    private void OnRequestRecorded(LlmRequestLog entry) => DispatcherQueue.TryEnqueue(() => {
        if (closing) return;
        var prompt = string.Join(" ", entry.Prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var item = new ListViewItem { Tag = entry, Padding = new Thickness(12, 12, 12, 12), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 4, Children = {
            new TextBlock { Text = entry.Time.ToString("yyyy-MM-dd HH:mm:ss") },
            new TextBlock { Text = prompt, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap }
        } } };
        RequestLogList.Items.Insert(0, item);
    });

    private async Task EnsureRequestEditorAsync()
    {
        if (requestEditorInitialization != null) { await requestEditorInitialization; return; }
        requestEditorInitialization = InitializeRequestEditorAsync();
        try { await requestEditorInitialization; }
        catch (Exception ex) { requestEditorInitialization = null; ShowError("通信ログのエディターを開けません: " + ex.Message); }
    }

    private async Task InitializeRequestEditorAsync()
    {
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync("", Path.Combine(Settings.DataDirectory, "RequestLogWebView2"), null);
        await RequestLogEditor.EnsureCoreWebView2Async(environment);
        var core = RequestLogEditor.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.SetVirtualHostNameToFolderMapping("request-editor.local", Path.Combine(AppContext.BaseDirectory, "Editor"), CoreWebView2HostResourceAccessKind.DenyCors);
        core.NavigationStarting += (_, args) => { if (args.Uri != RequestEditorUrl) args.Cancel = true; };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.WebMessageReceived += (_, args) => {
            if (args.Source != RequestEditorUrl) return;
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            if (!message.RootElement.TryGetProperty("type", out var type) || type.GetString() != "ready") return;
            requestEditorReady = true;
            RequestEditorPost(new { type = "readOnly", value = true });
            RequestEditorPost(new { type = "open", id = "request", path = "request.json", text = requestEditorText, revision = 0 });
            RequestEditorPost(new { type = "activate", id = "request", focus = false });
            RequestEditorPost(new { type = "theme", dark = ScaleHost.ActualTheme == ElementTheme.Dark });
        };
        core.ProcessFailed += (_, _) => { requestEditorReady = false; if (!closing) core.Reload(); };
        core.Navigate(RequestEditorUrl);
    }

    private void RequestEditorPost(object message)
    {
        if (requestEditorReady) RequestLogEditor.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void OnRequestLogSelected(object sender, SelectionChangedEventArgs args)
    {
        if (RequestLogList.SelectedItem is ListViewItem { Tag: LlmRequestLog entry }) {
            try { using var document = JsonDocument.Parse(entry.Body); requestEditorText = JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); }
            catch (JsonException) { requestEditorText = entry.Body; }
            RequestLogEndpoint.Text = $"{entry.Time:yyyy-MM-dd HH:mm:ss}  POST {entry.Endpoint}";
        } else { requestEditorText = ""; RequestLogEndpoint.Text = "リクエストを選択してください"; }
        RequestEditorPost(new { type = "replace", id = "request", text = requestEditorText, revision = 0 });
    }
}
