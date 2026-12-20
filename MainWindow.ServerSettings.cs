using System.Globalization;
using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    Action BuildServerRuntimeSettings(TextBox executable)
    {
        const string contextDescription = "65,536 ～ 1,000,000。Claude で使用する場合は 100,000 以上。";
        BeginSettingGroup();
        UIElement nativeGroup = Form.Children.Last();
        NumberBox nativeContext = SettingCard("コンテキスト長", contextDescription,
            Number("コンテキスト長", settings.ContextSize, 65536, 1000000));

        BeginSettingGroup();
        UIElement llamaGroup = Form.Children.Last();
        LlamaCppSettings profile = settings.LlamaCpp;
        NumberBox context = SettingCard("コンテキスト長", contextDescription,
            Number("コンテキスト長", profile.ContextSize, 65536, 1000000));
        NumberBox slots = SettingCard("並列スロット", "同時に処理できるリクエスト数です。複数にするとコンテキストを共有します。",
            Number("並列スロット", profile.ParallelSlots, 1, 512));
        NumberBox threads = SettingCard("CPU スレッド", "処理に使用する CPU スレッド数。",
            Number("CPU スレッド", settings.Threads, 1, 512));
        NumberBox batch = SettingCard("バッチサイズ", "入力処理の論理バッチ上限です。",
            Number("バッチサイズ", profile.BatchSize, 1, 1000000));
        NumberBox microBatch = SettingCard("マイクロバッチサイズ", "一度に処理する上限です。バッチサイズ以下に設定します。",
            Number("マイクロバッチサイズ", profile.MicroBatchSize, 1, 1000000));
        NumberBox mtp = SettingCard("MTP 先読みトークン数", "MTP に対応するモデルで使います。0 で無効になります。",
            Number("MTP 先読みトークン数", profile.MtpDraftTokens, 0, 16));
        string[] flashValues = ["on", "auto", "off"];
        ComboBox flash = SettingCard("Flash Attention", "", new ComboBox
        {
            ItemsSource = new[] { "有効", "自動", "無効" },
            SelectedIndex = Math.Max(0, Array.IndexOf(flashValues, profile.FlashAttention))
        });
        ComboBox keyCache = SettingCard("K キャッシュの型", "", ServerOption(profile.KeyCacheType, "f16", "q8_0"));
        ComboBox valueCache = SettingCard("V キャッシュの型", "Q8 を使う場合は Flash Attention を有効または自動にします。",
            ServerOption(profile.ValueCacheType, "f16", "q8_0"));
        ToggleSwitch cache = SettingCard("プロンプトキャッシュ", "会話履歴の共通部分を再利用します。",
            new ToggleSwitch { IsOn = profile.CachePrompt });
        ToggleSwitch jinja = SettingCard("Jinja テンプレート", "モデルのチャットテンプレートを使います。",
            new ToggleSwitch { IsOn = profile.UseJinja });
        Button reset = SettingCard("推奨値", "変更は自動保存され、次回起動時に反映されます。", new Button { Content = "推奨値に戻す" });
        bool resetting = false;
        void Changed()
        {
            if (!resetting) SaveServerChanges();
        }
        foreach (var number in new[] { nativeContext, context, slots, threads, batch, microBatch, mtp })
            number.ValueChanged += (_, _) => Changed();
        foreach (var option in new[] { flash, keyCache, valueCache })
            option.SelectionChanged += (_, _) => { if (option.SelectedIndex >= 0) Changed(); };
        cache.Toggled += (_, _) => Changed();
        jinja.Toggled += (_, _) => Changed();
        reset.Click += (_, _) =>
        {
            resetting = true;
            LlamaCppSettings defaults = new();
            context.Value = defaults.ContextSize;
            slots.Value = defaults.ParallelSlots;
            batch.Value = defaults.BatchSize;
            microBatch.Value = defaults.MicroBatchSize;
            mtp.Value = defaults.MtpDraftTokens;
            flash.SelectedIndex = Array.IndexOf(flashValues, defaults.FlashAttention);
            keyCache.SelectedItem = defaults.KeyCacheType;
            valueCache.SelectedItem = defaults.ValueCacheType;
            cache.IsOn = defaults.CachePrompt;
            jinja.IsOn = defaults.UseJinja;
            resetting = false;
            Changed();
        };

        void UpdateGroups()
        {
            bool native = Settings.IsNativeServer(executable.Text);
            nativeGroup.Visibility = native ? Visibility.Visible : Visibility.Collapsed;
            llamaGroup.Visibility = native ? Visibility.Collapsed : Visibility.Visible;
        }
        executable.TextChanged += (_, _) => UpdateGroups();
        UpdateGroups();

        return () =>
        {
            if (Settings.IsNativeServer(executable.Text))
            {
                settings.ContextSize = Read(nativeContext);
                return;
            }

            LlamaCppSettings configured = new()
            {
                ContextSize = Read(context),
                ParallelSlots = Read(slots),
                BatchSize = Read(batch),
                MicroBatchSize = Read(microBatch),
                MtpDraftTokens = Read(mtp),
                FlashAttention = flashValues[flash.SelectedIndex],
                KeyCacheType = (string)keyCache.SelectedItem,
                ValueCacheType = (string)valueCache.SelectedItem,
                CachePrompt = cache.IsOn,
                UseJinja = jinja.IsOn,
                ChatReasoningOverride = settings.LlamaCpp.ChatReasoningOverride
            };
            if (configured.MicroBatchSize > configured.BatchSize)
                throw new ArgumentException("マイクロバッチサイズはバッチサイズ以下にしてください。");
            if (configured.ValueCacheType == "q8_0" && configured.FlashAttention == "off")
                throw new ArgumentException("V キャッシュを Q8 にするには Flash Attention を有効または自動にしてください。");

            settings.Threads = Read(threads);
            settings.LlamaCpp = configured;
        };
    }

    static ComboBox ServerOption(string value, params string[] options) => new()
    {
        ItemsSource = options,
        SelectedIndex = Math.Max(0, Array.IndexOf(options, value))
    };

    void AddServerRuntimeArguments(Dictionary<string, string?> args, bool useLlamaCpp)
    {
        LlamaCppSettings profile = settings.LlamaCpp;
        args["ContextSize"] = (useLlamaCpp ? profile.ContextSize : settings.ContextSize).ToString(CultureInfo.InvariantCulture);
        if (!useLlamaCpp) return;

        args["Threads"] = settings.Threads.ToString(CultureInfo.InvariantCulture);
        args["ParallelSlots"] = profile.ParallelSlots.ToString(CultureInfo.InvariantCulture);
        args["BatchSize"] = profile.BatchSize.ToString(CultureInfo.InvariantCulture);
        args["MicroBatchSize"] = profile.MicroBatchSize.ToString(CultureInfo.InvariantCulture);
        args["MtpDraftTokens"] = profile.MtpDraftTokens.ToString(CultureInfo.InvariantCulture);
        args["FlashAttention"] = profile.FlashAttention;
        args["KeyCacheType"] = profile.KeyCacheType;
        args["ValueCacheType"] = profile.ValueCacheType;
        args["CachePrompt"] = profile.CachePrompt ? "on" : "off";
        args["UseJinja"] = profile.UseJinja ? "on" : "off";
    }
}
