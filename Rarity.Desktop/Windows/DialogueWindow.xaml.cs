using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Rarity.Core.AI;
using Rarity.Desktop.Services;

namespace Rarity.Desktop.Windows;

internal enum DialoguePhase { Idle, Waiting, Speaking }

public partial class DialogueWindow : Window
{
    private const int MessagePageSize = 60;
    private readonly ObservableCollection<Conversation> conversations = [];
    private readonly Action<DialoguePhase> react;
    private readonly Func<string> context;
    private readonly Func<AiToolCall, CancellationToken, Task<string>> toolHost;
    private readonly Func<string, CancellationToken, Task> speak;
    private readonly Action cancelSpeech;
    private readonly Action<string> emotion;
    private readonly Action<string> showResponse;
    private Conversation Current => (Conversation)Chats.SelectedItem;
    internal bool IsBusy => active is not null;
    internal bool CanSubmitQuickPrompt => !quickPromptQueued && active is (null or { IsCancellationRequested: true });
    private CancellationTokenSource? active;
    private Task? activeFinished;
    private bool quickPromptQueued;
    private int? editing;
    private int firstVisibleMessage;
    private bool closed;

    internal DialogueWindow(Action<DialoguePhase> react, Func<string> context, Func<AiToolCall, CancellationToken, Task<string>> toolHost,
        Func<string, CancellationToken, Task> speak, Action cancelSpeech, Action<string> emotion, Action<string> showResponse)
    {
        InitializeComponent();
        this.react = react;
        this.context = context;
        this.toolHost = toolHost;
        this.speak = speak;
        this.cancelSpeech = cancelSpeech;
        this.emotion = emotion;
        this.showResponse = showResponse;
        Chats.ItemsSource = conversations;
        try { foreach (var chat in DialogueStore.Load()) conversations.Add(chat); }
        catch (Exception ex) { Rarity.Desktop.Services.ThemedDialog.Show(this.Title + "\n" + ex.Message); }
        if (conversations.Count == 0) conversations.Add(new());
        Chats.SelectedIndex = 0;
        UiText.Current.PropertyChanged += OnLanguageChanged;
        Closed += (_, _) => { UiText.Current.PropertyChanged -= OnLanguageChanged; closed = true; active?.Cancel(); };
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(UiText.Language) || Chats.SelectedItem is not Conversation chat) return;
        Heading.Text = chat.DisplayTitle;
        foreach (var body in Lines.Children.OfType<RichTextBox>())
            if (body.Tag is ChatLine line)
                body.Document = ChatMarkdown.Render(FileActivityText.Display(line.Text));
    }

    private void SelectedChat(object sender, SelectionChangedEventArgs e)
    {
        if (Chats.SelectedItem == null) return;
        editing = null;
        Input.Clear();
        Status.Text = "";
        Heading.Text = Current.DisplayTitle;
        ShowRecentMessages();
        Controls();
        Scroll.ScrollToEnd();
    }

    private void ShowRecentMessages()
    {
        Lines.Children.Clear();
        firstVisibleMessage = Math.Max(0, Current.Messages.Count - MessagePageSize);
        for (int i = firstVisibleMessage; i < Current.Messages.Count; i++) AddLine(i);
        OlderMessages.Visibility = firstVisibleMessage > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadOlderMessages(object sender, RoutedEventArgs e)
    {
        var start = Math.Max(0, firstVisibleMessage - MessagePageSize);
        var previousFirst = Lines.Children.Count > 0 ? (FrameworkElement)Lines.Children[0] : null;
        for (int index = firstVisibleMessage - 1; index >= start; index--) AddLine(index, prepend: true);
        firstVisibleMessage = start;
        OlderMessages.Visibility = start > 0 ? Visibility.Visible : Visibility.Collapsed;
        previousFirst?.BringIntoView();
    }

    private RichTextBox AddLine(int index, bool prepend = false)
    {
        var line = Current.Messages[index];
        bool isUser = line.Role == "user";
        bool isActivity = line.Role == "activity";
        var ghost = (Style)FindResource("GhostButton");
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, isUser ? 14 : isActivity ? 8 : 18, 0, 0) };
        var senderLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource(isUser || isActivity ? "TextSecondaryBrush" : "AccentTextBrush"), Margin = new Thickness(2, 0, 10, 0) };
        senderLabel.SetBinding(TextBlock.TextProperty, UiText.Label(isUser ? "You" : isActivity ? "FileActivity" : "Rarity"));
        header.Children.Add(senderLabel);
        var copy = new Button { Style = ghost, FontSize = 11, Padding = new Thickness(6, 2, 6, 2) };
        copy.SetBinding(ContentControl.ContentProperty, UiText.Label("Copy"));
        copy.Click += (_, _) => { try { Clipboard.SetDataObject(Current.Messages[index].Text, true); } catch (Exception ex) { Status.Text = ex.Message; } };
        header.Children.Add(copy);
        if (isUser)
        {
            var edit = new Button { Style = ghost, FontSize = 11, Padding = new Thickness(6, 2, 6, 2) };
            edit.SetBinding(ContentControl.ContentProperty, UiText.Label("Edit"));
            edit.Click += (_, _) =>
            {
                if (active != null) return;
                editing = index;
                Input.Text = Current.Messages[index].Text;
                Input.Focus();
                Status.Text = UiText.L("Send the edit to replace the messages that follow. Press Esc to cancel.", "Отправьте правку для замены последующих реплик. Esc — отмена.");
            };
            header.Children.Add(edit);
        }
        // Реплика пользователя — компактная карточка, ответ Рарити — открытый текст (как в Codex / Claude Code).
        var body = new RichTextBox { Document = ChatMarkdown.Render(isUser ? line.Text : FileActivityText.Display(line.Text)), IsReadOnly = true, IsDocumentEnabled = true, BorderThickness = new Thickness(isUser || isActivity ? 1 : 0),
            Tag = isActivity ? line : null,
            Background = isUser ? (Brush)FindResource("RaisedBrush") : isActivity ? (Brush)FindResource("SurfaceBrush") : Brushes.Transparent,
            BorderBrush = (Brush)FindResource("BorderBrushSoft"),
            Padding = isUser || isActivity ? new Thickness(10, 6, 10, 6) : new Thickness(0, 2, 0, 2),
            Margin = new Thickness(0, 4, 0, 6), VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (prepend)
        {
            Lines.Children.Insert(0, body);
            Lines.Children.Insert(0, header);
        }
        else
        {
            Lines.Children.Add(header);
            Lines.Children.Add(body);
        }
        return body;
    }

    private void Controls()
    {
        bool ready = active == null;
        Sidebar.IsEnabled = ClearButton.IsEnabled = Input.IsEnabled = Send.IsEnabled = ready;
        Stop.IsEnabled = !ready;
        Retry.IsEnabled = ready && Current.Messages.Any(x => x.Role == "user");
    }

    private bool Save()
    {
        try { DialogueStore.Save(Current); return true; }
        catch (Exception ex) { Status.Text = UiText.L("Could not save the chat. ", "Не удалось сохранить диалог. ") + ex.Message; return false; }
    }

    private async Task<bool> SaveAsync(Conversation chat)
    {
        try { await DialogueStore.SaveAsync(chat); return true; }
        catch (Exception ex) { Status.Text = UiText.L("Could not save the chat. ", "Не удалось сохранить диалог. ") + ex.Message; return false; }
    }

    private void NewClick(object sender, RoutedEventArgs e)
    {
        var chat = new Conversation();
        conversations.Insert(0, chat);
        Chats.SelectedItem = chat;
        Save();
        Input.Focus();
    }

    private void RenameClick(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { Text = Current.Title, MaxLength = 100, Margin = new Thickness(0, 6, 0, 16), Padding = new Thickness(9, 7, 9, 7) };
        var ok = new Button { Content = UiText.L("Save", "Сохранить"), IsDefault = true, Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Right };
        var content = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        content.Children.Add(new TextBlock { Text = UiText.L("Chat name", "Название диалога"), Style = (Style)FindResource("LabelText") });
        content.Children.Add(box); content.Children.Add(ok);
        var dialog = new Window { Owner = this, Title = UiText.L("Chat name", "Название диалога"), Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("CanvasBrush"), Foreground = (Brush)FindResource("TextBrush") };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(box.Text)) return;
        Current.CustomTitle = true;
        Current.Title = Heading.Text = box.Text.Trim();
        Chats.Items.Refresh();
        Save();
    }

    private void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (Rarity.Desktop.Services.ThemedDialog.Show(this, UiText.L("Delete this chat?", "Удалить этот диалог?"), Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var chat = Current;
        try { DialogueStore.Delete(chat); }
        catch (Exception ex) { Status.Text = ex.Message; return; }
        conversations.Remove(chat);
        if (conversations.Count == 0) conversations.Add(new());
        Chats.SelectedIndex = 0;
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        if (Rarity.Desktop.Services.ThemedDialog.Show(this, UiText.L("Clear this chat’s history?", "Очистить историю этого диалога?"), Title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        Current.Messages.Clear(); Lines.Children.Clear(); Input.Clear(); editing = null;
        firstVisibleMessage = 0;
        OlderMessages.Visibility = Visibility.Collapsed;
        if (!Current.CustomTitle) { Current.Title = "New chat"; Heading.Text = Current.DisplayTitle; }
        Status.Text = ""; Chats.Items.Refresh(); Save(); Controls();
    }

    private async void SendClick(object sender, RoutedEventArgs e) => await Submit(false);
    private async void RetryClick(object sender, RoutedEventArgs e) => await Submit(true);
    internal void Suspend() { active?.Cancel(); cancelSpeech(); }
    internal void AppendInitiative(string text)
    {
        if (closed || active is not null) return;
        Current.Messages.Add(new("assistant", text));
        AddLine(Current.Messages.Count - 1);
        Save(); Scroll.ScrollToEnd();
    }
    private void StopClick(object sender, RoutedEventArgs e) => Suspend();
    private async void InputKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && editing != null) { editing = null; Input.Clear(); Status.Text = ""; e.Handled = true; }
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        await Submit(false);
    }

    private bool Hold(string text)
    {
        if (!DialogueClient.IsHoldRequest(text)) return false;
        Suspend();
        Status.Text = UiText.L("Stopped.", "Остановилась.");
        return true;
    }

    internal async Task SubmitVoice(string text)
    {
        if (Hold(text)) return;
        if (active != null || quickPromptQueued || editing != null || Input.Text.Length != 0)
        {
            Status.Text = UiText.L("Voice request skipped. Finish the current reply first.", "Голосовой запрос пропущен. Завершите текущую реплику.");
            return;
        }
        Input.Text = text;
        await Submit(false);
    }

    internal async Task SubmitPromptAsync(string text)
    {
        if (Hold(text)) return;
        if (!CanSubmitQuickPrompt || closed || string.IsNullOrWhiteSpace(text)) return;
        if (activeFinished is { } finishing)
        {
            quickPromptQueued = true;
            try { await finishing; }
            finally { quickPromptQueued = false; }
        }
        await Submit(false, externalText: text.Trim());
    }

    private async Task Submit(bool retry, string? externalText = null)
    {
        if (!retry && Hold(externalText ?? Input.Text)) return;
        if (active != null || quickPromptQueued || closed) return;
        var chat = Current;
        int index = retry ? chat.Messages.FindLastIndex(m => m.Role == "user")
            : (externalText is null ? editing : null) ?? chat.Messages.Count;
        if (index < 0) return;
        string text = retry ? chat.Messages[index].Text : externalText ?? Input.Text.Trim();
        if (text.Length == 0) return;
        chat.Messages.RemoveRange(index, chat.Messages.Count - index);
        chat.Messages.Add(new("user", text));
        if (index < firstVisibleMessage) ShowRecentMessages();
        else
        {
            var remainingControls = (index - firstVisibleMessage) * 2;
            while (Lines.Children.Count > remainingControls) Lines.Children.RemoveAt(Lines.Children.Count - 1);
            AddLine(index);
        }
        var explicitMemory = ExtractExplicitMemory(text);
        if (index == 0 && !chat.CustomTitle)
        {
            chat.Title = Heading.Text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (chat.Title.Length > 50) chat.Title = Heading.Text = chat.Title[..49] + "…";
            Chats.Items.Refresh();
        }
        if (externalText is null) { editing = null; Input.Clear(); }
        var history = chat.Messages.ToArray();
        var voiceSettings = new AiSettingsStore().Load();
        var plainVoice = voiceSettings.TtsEnabled && voiceSettings.TtsProvider == TtsProviderKind.CosyVoice;
        using var cancel = new CancellationTokenSource();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activeFinished = finished.Task;
        active = cancel; Controls(); Status.Text = UiText.L("Rarity is thinking…", "Рарити думает…");
        Scroll.ScrollToEnd();
        string? lastCompletedAction = null;
        var result = new System.Text.StringBuilder();
        RichTextBox? body = null;
        System.Windows.Documents.Run? draft = null;
        var responseRendered = false;
        var responseSaved = false;
        var paint = System.Diagnostics.Stopwatch.StartNew();
        var checkpoint = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!await SaveAsync(chat)) return;
            cancel.Token.ThrowIfCancellationRequested();
            if (explicitMemory is not null || !retry && MemoryText.UserFact(text) is not null)
            {
                try
                {
                    await Task.Run(() =>
                    {
                        var store = new MemoryStore();
                        var settings = store.Settings;
                        if (!settings.Enabled) return;
                        if (explicitMemory is not null && MemoryText.CanUse(explicitMemory))
                            store.Add(explicitMemory, priority: 3);
                        else if (settings.AutoSave && MemoryText.UserFact(text) is { } fact)
                            store.Add(fact, "Пользователь", 2);
                    });
                }
                catch (Exception ex) { Status.Text = UiText.L("Could not save memory: ", "Не удалось сохранить память: ") + ex.Message; }
            }
            cancel.Token.ThrowIfCancellationRequested();
            react(DialoguePhase.Waiting);
            await foreach (var token in DialogueClient.StreamReply(history, context(), async (call,t) =>
            {
                t.ThrowIfCancellationRequested();
                var outcome = await toolHost(call,t);
                if (!outcome.Contains("Denied:",StringComparison.OrdinalIgnoreCase) && !outcome.StartsWith("data:") &&
                    call.Name is not ("get_character_state" or "list_windows" or "read" or "read_text_file" or "glob" or "grep" or "web_search" or "skill"))
                {
                    var summary = outcome.StartsWith("FILE_ACTION:", StringComparison.Ordinal)
                        ? outcome["FILE_ACTION:".Length..].Split('\n', 2)[0] : outcome;
                    lastCompletedAction = summary[..Math.Min(summary.Length, 500)];
                }
                return outcome;
            }, cancel.Token,
                allowOpenChat: externalText is null, conversationId: chat.Id))
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (token.Length == 0) continue;
                const string fileActivityPrefix = "\u001eFILE_ACTIVITY:";
                if (token.StartsWith(fileActivityPrefix, StringComparison.Ordinal))
                {
                    try
                    {
                        var activity = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(token[fileActivityPrefix.Length..]));
                        chat.Messages.Add(new("activity", activity));
                        AddLine(chat.Messages.Count - 1);
                        await SaveAsync(chat);
                        Scroll.ScrollToEnd();
                    }
                    catch (FormatException) { }
                    continue;
                }
                result.Append(token);
                if (body == null)
                {
                    chat.Messages.Add(new("assistant", ""));
                    body = AddLine(chat.Messages.Count - 1);
                    draft = new System.Windows.Documents.Run();
                    body.Document.Blocks.Clear();
                    body.Document.Blocks.Add(new System.Windows.Documents.Paragraph(draft));
                    Status.Text = UiText.L("Rarity is replying…", "Рарити отвечает…"); react(DialoguePhase.Speaking);
                }
                if (paint.ElapsedMilliseconds >= 120 || result.Length == token.Length)
                {
                    bool follow = Scroll.ScrollableHeight - Scroll.VerticalOffset < 30;
                    chat.Messages[^1] = new("assistant", result.ToString());
                    draft!.Text = StripAudioTags(chat.Messages[^1].Text, plainVoice, draft: true);
                    if (follow) Scroll.ScrollToEnd();
                    paint.Restart();
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                }
                if (checkpoint.ElapsedMilliseconds >= 3000)
                {
                    chat.Messages[^1] = new("assistant", StripAudioTags(result.ToString(), plainVoice, draft: true));
                    await SaveAsync(chat);
                    checkpoint.Restart();
                }
            }
            if (body == null) Status.Text = UiText.L("The model returned an empty reply.", "Модель вернула пустой ответ.");
            else
            {
                var suggestions = ExtractMemorySuggestions(result.ToString());
                if (suggestions.Facts.Count > 0)
                {
                    result.Clear(); result.Append(suggestions.CleanText);
                    await Task.Run(() =>
                    {
                        var memoryStore = new MemoryStore();
                        if (!retry && memoryStore.Settings is { Enabled: true, AutoSave: true } && MemoryText.CanUse(text))
                        {
                            var sourceTerms = MemoryText.Terms(text).ToHashSet(StringComparer.Ordinal);
                            memoryStore.AddMany(suggestions.Facts
                                .Where(fact => fact.Text.Length <= 400 && MemoryText.CanUse(fact.Text) &&
                                    MemoryText.Terms(fact.Text).Where(term => term.Length >= 4).Count(sourceTerms.Contains) >= 2)
                                .Take(3).Select(fact => (fact.Text, fact.Category, fact.Priority)));
                        }
                    });
                }
                var chosenEmotion = ExtractEmotion(result.ToString());
                var responseText = EmotionMarker.Replace(result.ToString(), "").Trim();
                result.Clear().Append(responseText);
                emotion(chosenEmotion ?? "Neutral");
                Status.Text = UiText.L("Rarity is speaking…", "Рарити говорит…");
                var speech = result.ToString();
                var sources = speech.IndexOf("\n\nИсточники\n", StringComparison.Ordinal);
                if (sources < 0) sources = speech.IndexOf("\n\nSources\n", StringComparison.Ordinal);
                if (sources >= 0) speech = speech[..sources];
                speech = System.Text.RegularExpressions.Regex.Replace(speech, @"(?m)^URL: https://[^\r\n]+\r?\n?", "").Trim();
                chat.Messages[^1] = new("assistant", StripAudioTags(result.ToString(), plainVoice));
                body.Document = ChatMarkdown.Render(FileActivityText.Display(chat.Messages[^1].Text));
                responseRendered = true;
                responseSaved = await SaveAsync(chat);
                cancel.Token.ThrowIfCancellationRequested();
                try
                {
                    speech = FileActivityText.Display(speech);
                    var visibleSpeech = StripAudioTags(speech, plainVoice);
                    showResponse(visibleSpeech);
                    await speak(plainVoice ? visibleSpeech : speech, cancel.Token);
                    Status.Text = "";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
                {
                    Status.Text = UiText.L("Could not read the reply aloud. ", "Не удалось озвучить ответ. ") + ex.Message;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Status.Text = cancel.IsCancellationRequested
                ? UiText.L("Stopped.", "Остановилась.")
                : UiText.L("The model timed out.", "Истекло время ожидания модели.");
            if (!responseSaved && lastCompletedAction is { Length: > 0 } action)
            {
                if (!result.ToString().Contains(action, StringComparison.Ordinal))
                {
                    if (result.Length > 0) result.AppendLine();
                    result.Append(action);
                }
                result.Append(" ").Append(Status.Text);
                if (body is null)
                {
                    chat.Messages.Add(new("assistant", ""));
                    body = AddLine(chat.Messages.Count - 1);
                }
                responseRendered = false;
                showResponse(result.ToString());
            }
        }
        catch (Exception ex) { Status.Text = UiText.L("Could not get a reply. Check the server and model. ", "Не удалось получить ответ. Проверьте сервер и модель. ") + ex.Message; }
        finally
        {
            try
            {
                if (body != null)
                {
                    chat.Messages[^1] = new("assistant", StripAudioTags(result.ToString(), plainVoice));
                    if (!responseRendered) body.Document = ChatMarkdown.Render(chat.Messages[^1].Text);
                }
                if (!responseSaved && body is not null) await SaveAsync(chat);
            }
            finally
            {
                active = null;
                activeFinished = null;
                finished.TrySetResult();
                Controls(); react(DialoguePhase.Idle);
                if (!closed && IsActive && externalText is null) Input.Focus();
            }
        }
    }

    private static string? ExtractExplicitMemory(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"^(?:запомни(?:,?\s*(?:что|:))?|remember(?:\s+that)?\s*:?)\s*(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static (string CleanText, List<(string Category, string Text, int Priority)> Facts) ExtractMemorySuggestions(string response)
    {
        var pattern = @"\[\[MEMORY:([^|\]]{1,80})\|([^\]]{2,})\]\]";
        var matches = System.Text.RegularExpressions.Regex.Matches(response, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var facts = matches.Cast<System.Text.RegularExpressions.Match>()
            .Select(m => (Category: m.Groups[1].Value.Trim(), Text: m.Groups[2].Value.Trim(), Priority: 1))
            .Where(x => x.Category.Length > 0 && x.Text.Length > 0).ToList();
        var clean = System.Text.RegularExpressions.Regex.Replace(response, pattern, "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        return (clean, facts);
    }

    private static readonly System.Text.RegularExpressions.Regex EmotionMarker = new(
        @"\[\[EMOTION:(Neutral|Happy|Excited|Sad|Annoyed|Angry|Embarrassed|Surprised|Thinking|Concerned)\]\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? ExtractEmotion(string response)
    {
        var matches = EmotionMarker.Matches(response.TrimEnd());
        return matches.Count > 0 ? matches[^1].Groups[1].Value : null;
    }

    internal static string StripAudioTags(string text, bool plainVoice = false, bool draft = false)
    {
        const string tags = @"\[(?:weak|playful|angry|tired|bored|excited|menacing|clears\s+throat|sighing|laughing|humming|coughing|sniffling|sharp\s+exhale|panting|chuckling|yawning|scoffing|gasping|whispering|voice\s+breaking|singing|slowly|softly|pause|sleepy\s+drowsy\s+voice|drunken\s+voice|witch\s+voice)\]";
        var clean = System.Text.RegularExpressions.Regex.Replace(EmotionMarker.Replace(text, ""), tags, "", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (plainVoice)
        {
            const string cues = @"sighs?|laughs?|laughter|chuckles?|whispers?|gasps?|sad|happy|cheerful|surprised|calmly|warmly|gentle|dramatic|breath(?:es|ing)?|quick_breath|noise|cough|clucking|accent|hissing|vocalized-noise|lipsmack|mn|вздох\w*|вздых\w*|сме[её]тся|смех|ш[её]пот\w*|шепчет|тихо|громко|пауза|улыбается|кашляет";
            var options = System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant;
            clean = System.Text.RegularExpressions.Regex.Replace(clean,
                $@"(?:\[\s*(?:{cues})\s*\](?!\()|\*\s*(?:{cues})\s*\*|\(\s*(?:{cues})\s*\)|</?(?:speak|prosody|break|emphasis|voice|phoneme|audio|strong|laughter)\b[^>\r\n]*>|<\|(?:endofprompt|endofsystem|endoftext|im_start|im_end)\|>|\[\[(?:EMOTION|MEMORY):[^\r\n]*?\]\])",
                "", options);
            if (draft)
                clean = System.Text.RegularExpressions.Regex.Replace(clean, @"(?:\[{1,2}[^\]\r\n]{0,100}\]?|</?\w[^>\r\n]{0,99})\z", "");
        }
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"[ \t]{2,}", " ");
        return clean.Trim();
    }
}
