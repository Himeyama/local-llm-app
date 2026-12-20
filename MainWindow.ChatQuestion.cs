using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    private async Task<ChatQuestionAnswer?> RequestChatInputAsync(ChatQuestion question, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<ChatQuestionAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
                return;
            }
            try { ShowChatQuestion(question, completion); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) throw new InvalidOperationException("質問を表示できませんでした。");

        try { return await completion.Task.WaitAsync(cancellationToken); }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closing) return;
                ChatQuestionHost.Visibility = Visibility.Collapsed;
                ChatQuestionHost.Content = null;
            });
        }
    }

    private void ShowChatQuestion(ChatQuestion question, TaskCompletionSource<ChatQuestionAnswer?> completion)
    {
        var questionText = new TextBlock { Text = question.Text, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(questionText);
        var input = new TextBox { PlaceholderText = "回答を入力", Visibility = Visibility.Collapsed, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100 };
        AutomationProperties.SetName(input, "その他の回答");
        var submit = new Button { Content = "回答を送信", IsEnabled = false };
        var skip = new Button { Content = "スキップ" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(submit);
        actions.Children.Add(skip);

        RadioButton? selected = null;
        var other = new RadioButton { Content = "その他（入力）" };
        void AddChoice(RadioButton choice)
        {
            choice.Checked += (_, _) =>
            {
                selected = choice;
                input.Visibility = selected == other ? Visibility.Visible : Visibility.Collapsed;
                submit.IsEnabled = selected != other || !string.IsNullOrWhiteSpace(input.Text);
            };
            body.Children.Add(choice);
        }
        RadioButton? first = null;
        foreach (var option in question.Options)
        {
            var choice = new RadioButton { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap }, Tag = option };
            AutomationProperties.SetName(choice, option);
            first ??= choice;
            AddChoice(choice);
        }
        AddChoice(other);
        body.Children.Add(input);
        input.TextChanged += (_, _) => submit.IsEnabled = selected == other && !string.IsNullOrWhiteSpace(input.Text);
        submit.Click += (_, _) =>
        {
            var answer = selected == other ? input.Text.Trim() : selected?.Tag as string;
            if (!string.IsNullOrEmpty(answer) && completion.TrySetResult(new(answer, selected == other)))
                ChatInput.Focus(FocusState.Programmatic);
        };
        skip.Click += (_, _) =>
        {
            if (completion.TrySetResult(null)) ChatInput.Focus(FocusState.Programmatic);
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new ScrollViewer { Content = body, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        panel.Children.Add(actions);
        ChatQuestionHost.Content = new Border
        {
            Background = (Brush)Application.Current.Resources["TextControlBackground"],
            BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0), Child = panel
        };
        ChatQuestionHost.Visibility = Visibility.Visible;
        if (page == "chat") first?.Focus(FocusState.Programmatic);
    }
}
