using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nothing;

public partial class MainWindow
{
    private readonly Dictionary<Guid, Draft> _drafts = [];
    private readonly Dictionary<Guid, Draft> _draftBeforeEdit = [];
    private bool _refreshingSelection, _refreshingDraft;
    private CancellationTokenSource? _warmup;
    private int _liveRawTextLength;
    private Task? _warmTask;
    private Generation? _generation;
    private MarkdownView.Live? _liveReply;
    private TextBlock? _streamPlaceholder;
    private ObservableCollection<TranscriptItem> _transcript = [];
    private Guid? _transcriptChat;
    private ChatMessage[] _transcriptMessages = [];
    private CancellationTokenSource _transcriptLifetime = new();
    private readonly SemaphoreSlim _previewDecodes = new(2);
    private DispatcherOperation? _scheduledScroll;
    private long _nextStreamUpdate;
    private bool _formattingStream;

    public static readonly DependencyProperty TurnActionsEnabledProperty = DependencyProperty.Register(
        nameof(TurnActionsEnabled), typeof(bool), typeof(MainWindow), new PropertyMetadata(true));
    public bool TurnActionsEnabled => (bool)GetValue(TurnActionsEnabledProperty);

    private Chat? CurrentChat => _state.Chats.FirstOrDefault(chat => chat.Id == _state.ActiveChat);
    private ModelSlot? SelectedModel => _catalog.SelectForChat(_state.PreferredSlot);
    private Guid DraftKey => _state.ActiveChat ?? Guid.Empty;

    private Draft CurrentDraft
    {
        get
        {
            if (!_drafts.TryGetValue(DraftKey, out Draft? draft))
                _drafts.Add(DraftKey, draft = new());
            return draft;
        }
    }

    private void OnDraftChanged()
    {
        if (_refreshingDraft) return;
        Draft draft = CurrentDraft;
        draft.Text = _composer.InputText;
        _composer.Send.IsEnabled = CanSend(SelectedModel, draft);
    }

    private void RefreshDraft()
    {
        _refreshingDraft = true;
        try
        {
            Draft draft = CurrentDraft;
            _composer.InputText = draft.Text;
            _composer.SetAttachments(draft.Photos, draft.Documents);
        }
        finally { _refreshingDraft = false; }
        RefreshControls();
    }

    private void NewChat()
    {
        if (_quitting) return;
        EndRename(save: false, refocus: false);
        _drafts.Remove(Guid.Empty);
        _state = _state with { ActiveChat = null };
        _store.Save(_state);
        SetNotice(null);
        RefreshChats(scroll: true);
        RefreshDraft();
        _composer.FocusInput();
    }

    private void SwitchChat(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingSelection || History.SelectedItem is not Chat chat) return;
        EndRename(save: false, refocus: false);
        _state = _state with { ActiveChat = chat.Id };
        _store.Save(_state);
        SetNotice(null);
        RefreshChats(scroll: true, updateHistory: false);
        RefreshDraft();
    }

    private void RefreshChats(bool scroll, bool updateHistory = true)
    {
        var chat = CurrentChat;
        if (updateHistory)
        {
            _refreshingSelection = true;
            try
            {
                History.ItemsSource = _state.Chats.OrderByDescending(item => item.Updated).ToArray();
                History.SelectedItem = chat;
            }
            finally { _refreshingSelection = false; }
        }
        ChatMenuButton.IsEnabled = chat is not null;
        ChatTitle.Text = chat?.Title ?? "New chat";
        EmptyPanel.Visibility = chat is null || chat.Messages.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshTranscript(chat);
        if (scroll) ScrollToEnd();
    }

    private void RefreshTranscript(Chat? chat)
    {
        ChatMessage[] messages = chat?.Messages ?? [];
        if (_transcriptChat != chat?.Id)
        {
            ResetLiveCards();
            _transcriptLifetime.Cancel();
            _transcriptLifetime.Dispose();
            _transcriptLifetime = new();
            _imagePreviewRequest++;
            _transcriptChat = chat?.Id;
            _transcriptMessages = messages;
            _transcript = new(messages.Select(message => new TranscriptItem(chat!.Id, message)));
            Feed.ItemsSource = _transcript;
            return;
        }
        if (chat is null || ReferenceEquals(messages, _transcriptMessages)) return;
        if (_generation is null) ResetLiveCards();
        int shared = Math.Min(messages.Length, _transcript.Count);
        for (int index = 0; index < shared; index++)
        {
            ChatMessage previous = _transcriptMessages[index];
            ChatMessage current = messages[index];
            if (ReferenceEquals(previous, current)) continue;
            // The active card receives tool updates directly, even when its saved snapshot changes.
            if (previous.Id == current.Id && current.State == ReplyState.Pending) continue;
            _transcript[index] = new(chat.Id, current);
        }
        while (_transcript.Count > messages.Length) _transcript.RemoveAt(_transcript.Count - 1);
        for (int index = shared; index < messages.Length; index++) _transcript.Add(new(chat.Id, messages[index]));
        _transcriptMessages = messages;
    }

    private void ResetLiveCards()
    {
        _liveReply = null;
        _liveThinking = null;
        _thinkingPanel = null;
        _streamPlaceholder = null;
#if NOTHING_LAPTOP
        _liveToolCards = null;
        _activeToolCards.Clear();
        _liveImageStatus = null;
#endif
        _liveRawTextLength = 0;
        _nextStreamUpdate = 0;
    }

    private void ChatMenuClick(object sender, RoutedEventArgs e) => OpenChatMenu(ChatMenuButton);

    private void HistoryItemMenu(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { Content: Chat chat } row) return;
        if (CurrentChat?.Id != chat.Id) History.SelectedItem = chat;
        if (CurrentChat?.Id != chat.Id) return;
        e.Handled = true;
        OpenChatMenu(row);
    }

    private void OpenChatMenu(FrameworkElement target)
    {
        if (CurrentChat is null) return;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, MinWidth = 190 };
        Menu(menu, "Rename chat", "", StartRename);
        Menu(menu, "Delete chat", ShortcutText(ShortcutAction.DeleteChat), DeleteChat);
        menu.IsOpen = true;
    }

    private void StartRename()
    {
        if (CurrentChat is not { } chat) return;
        ChatTitle.Visibility = Visibility.Collapsed;
        RenameField.Visibility = Visibility.Visible;
        RenameField.Text = chat.Title;
        RenameField.Focus();
        RenameField.SelectAll();
    }

    private void EndRename(bool save, bool refocus = true)
    {
        if (!RenameField.IsVisible) return;
        string proposed = RenameField.Text.Trim();
        RenameField.Visibility = Visibility.Collapsed;
        ChatTitle.Visibility = Visibility.Visible;
        if (save && proposed.Length > 0 && CurrentChat is { } chat)
        {
            PutChat(chat with { Title = proposed });
            _store.Save(_state);
            RefreshChats(scroll: false);
        }
        if (refocus) _composer.FocusInput();
    }

    private void DeleteChat()
    {
        if (CurrentChat is not { } chat || _quitting) return;
        if (_generation?.Chat == chat.Id)
        {
            SetNotice("Stop this reply before deleting its chat.");
            return;
        }
        if (!ShowAlert("Delete chat?", $"Delete “{chat.Title}” and its messages from Nothing?", "Delete chat", "Cancel"))
            return;

        _drafts.Remove(chat.Id);
        _draftBeforeEdit.Remove(chat.Id);
        Chat[] remaining = _state.Chats.Where(item => item.Id != chat.Id).ToArray();
        _state = _state with { ActiveChat = remaining.MaxBy(item => item.Updated)?.Id, Chats = remaining };
        SaveRemovingPhotos(chat.Messages.SelectMany(message => message.StoredPhotos()));
        SetNotice(null);
        RefreshChats(scroll: true);
        RefreshDraft();
        _composer.FocusInput();
    }

    private void SaveRemovingPhotos(IEnumerable<Photo> candidates)
    {
        HashSet<Guid> remove = candidates.Select(photo => photo.Id).ToHashSet();
        if (remove.Count > 0) remove.ExceptWith(_state.StoredPhotos().Select(photo => photo.Id));
        _store.Save(_state, remove);
    }

    private async Task EditAsync(Guid chatId, ChatMessage message)
    {
        if (_generation is not null || _quitting || CurrentChat is not { } chat || chat.Id != chatId) return;
        Draft previous = CurrentDraft;
        var draft = new Draft { Text = message.Text, EditedMessage = message.Id };
        foreach (DocumentAttachment document in message.Documents ?? []) draft.Documents.Add(new(document, []));
        foreach (Photo photo in message.Photos)
        {
            try { draft.Photos.Add(new(photo, await _store.ReadPhotoAsync(photo))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SetNotice($"Couldn't open {photo.Name}. Reattach it to edit this prompt.");
            }
        }
        if (_generation is not null || _quitting || CurrentChat?.Id != chat.Id) return;
        if (previous.EditedMessage is null)
            _draftBeforeEdit[chat.Id] = previous;
        _drafts[chat.Id] = draft;
#if NOTHING_LAPTOP
        int index = Array.FindIndex(chat.Messages, item => item.Id == message.Id);
        if (index >= 0 && index + 1 < chat.Messages.Length && chat.Messages[index + 1].Image is { } image)
            SetImageMode(true, image.Settings);
#endif
        if (draft.Photos.Count > 0 || draft.Documents.Any(document => document.Document.HasVisuals)) PrepareVision();
        RefreshDraft();
        _composer.FocusInput();
    }

    private void CancelEdit()
    {
        if (_capturing || CurrentDraft.EditedMessage is null) return;
        RestoreDraft(DraftKey);
        RefreshDraft();
        _composer.FocusInput();
    }

    private void RestoreDraft(Guid key)
    {
        _drafts.Remove(key);
        if (_draftBeforeEdit.Remove(key, out Draft? previous)) _drafts[key] = previous;
    }

    private void Submit()
    {
        if (_quitting || _capturing || _generation is not null) return;
        Draft draft = CurrentDraft;
        string text = draft.Text;
        PendingPhoto[] attachments = draft.Photos.ToArray();
        DocumentAttachment[] documents = draft.Documents.Select(item => item.Document).ToArray();
        bool hasText = !string.IsNullOrWhiteSpace(text);
        if (!hasText && attachments.Length == 0 && documents.Length == 0) return;
        ImageReply? image = null;
#if NOTHING_LAPTOP
        if (documents.Length > 0 && _state.ImageMode) SetImageMode(false);
        if (_state.ImageMode)
        {
            if (!hasText) { SetNotice("Enter a prompt to generate an image."); return; }
            ImageSettings options = CurrentImageSettings;
            if (_imageLibrary.Validate(options, attachments.Length) is { } error) { SetNotice(error); return; }
            image = new(options, options.Seed ?? Random.Shared.NextInt64(0, int.MaxValue));
        }
#endif
        bool edit = draft.EditedMessage.HasValue;
        bool copy = _compact && image is null;
        string defaultPrompt = documents.Length > 0 ? "Summarize the attached documents." : "Describe the attached images.";
        ChatMessage prompt = ChatMessage.User(hasText ? text : defaultPrompt, attachments.Select(item => item.Photo).ToArray())
            with { Documents = documents.Length > 0 ? documents : null };
        Chat? source = CurrentChat;
        Chat chat = source ?? Chat.Create(prompt);
        if (edit && source is not null)
        {
            int index = Array.FindIndex(source.Messages, message => message.Id == draft.EditedMessage);
            if (index < 0)
            {
                CancelEdit();
                return;
            }
            chat = Chat.Create(prompt) with { Messages = source.Messages[..index] };
        }
        ChatMessage[] history = [.. chat.Messages, prompt];
        ModelSlot? model = image is null ? ChooseModelFor(prompt.Photos.Length > 0 || NeedsDocumentVision(history)) : null;
        if (image is null && model is null) return;
        if (model is not null) _engine.ClearGpuFailures(model.File);
        SetNotice(null);

        if (hasText && !_state.MemoryDisabled && image is null)
            _memory.TryLearnFromMessage(text, source: "chat");
        Guid draftId = DraftKey;
        if (edit) RestoreDraft(draftId);
        else _drafts.Remove(draftId);
        if (_compact && image is not null) Reveal(false);
        PendingPhoto[] stored = [.. attachments, .. draft.Documents.SelectMany(document => document.Visuals)];
        BeginTurn(chat, history, model, stored, copy, image);
        if (copy) HideNothing();
        else _composer.FocusInput();
    }

    private void Retry(Guid chatId, ChatMessage reply)
    {
        if (_quitting || _capturing || _generation is not null || CurrentChat is not { } chat || chat.Id != chatId) return;
        int index = Array.FindIndex(chat.Messages, message => message.Id == reply.Id);
        if (index <= 0 || chat.Messages[index - 1].Role != "user") return;
        ChatMessage prompt = chat.Messages[index - 1];
        ImageReply? image = null;
#if NOTHING_LAPTOP
        if (reply.Image is { } previous)
        {
            if (_imageLibrary.Validate(previous.Settings, prompt.Photos.Length) is { } error) { SetNotice(error); return; }
            image = new(previous.Settings, previous.Seed);
            SetImageMode(true, previous.Settings);
        }
        else if (_state.ImageMode) SetImageMode(false);
#endif
        ChatMessage[] history = chat.Messages[..index];
        ModelSlot? model = image is null ? ChooseModelFor(prompt.Photos.Length > 0 || NeedsDocumentVision(history)) : null;
        if (image is null && model is null) return;
        if (model is not null) _engine.ClearGpuFailures(model.File);
        SetNotice(null);
        Chat target = index == chat.Messages.Length - 1 ? chat : Chat.Create(prompt);
        BeginTurn(target, history, model, [], copy: false, image: image);
    }

    private static bool NeedsDocumentVision(IEnumerable<ChatMessage> history) =>
        history.Any(message => message.Documents?.Any(document => document.HasVisuals) == true);

    private ModelSlot? ChooseModelFor(bool needsVision)
    {
        ModelSlot? selected = SelectedModel;
        if (needsVision && selected is not { Vision: true })
        {
            if (_catalog.FindVisionForChat() is not { } vision)
            {
                SetNotice("No vision model is available. Check its model and projector in the Models folder.");
                return null;
            }
            SelectModel(vision);
            return vision;
        }
        if (selected is null) SetNotice("Choose an available model before sending a prompt.");
        return selected;
    }

    private void BeginTurn(Chat chat, ChatMessage[] history, ModelSlot? model, PendingPhoto[] attachments, bool copy, ImageReply? image)
    {
        string label = model?.DisplayName ?? "Local image generation";
#if NOTHING_LAPTOP
        if (image is not null) label = DiffusionLibrary.DisplayName(image.Settings.Checkpoint);
#endif
        ChatMessage reply = ChatMessage.Reply(label) with { Image = image };
        var run = new Generation(chat.Id, reply.Id, model, _state.CpuOnly, _state.Thinking, QwenReasoning,
            model?.RemoteProvider is { } rp ? CurrentProviderThinking(rp) : null) { Image = image };
#if NOTHING_LAPTOP
        run.EnabledTools = _state.EnabledTools;
        run.InteractiveReplies = _state.InteractiveReplies;
        run.AcceptJsonWidget = run.InteractiveReplies && InteractiveReply.AcceptJsonFence(history[^1].Text);
#endif
        _generation = run;
        SetValue(TurnActionsEnabledProperty, false);
        _state = _state with { ActiveChat = chat.Id };
        foreach (PendingPhoto attachment in attachments) _store.CachePhoto(attachment);
        PutChat(chat with { Messages = [.. history, reply], Updated = DateTimeOffset.UtcNow });
        // Regenerating the latest image replaces its result. Preserve files shared with another chat.
        if (chat.Messages.Length > history.Length && chat.Messages[^1].Image?.Images is { } replaced)
            SaveRemovingPhotos(replaced);
        else
            _store.Save(_state);
        _engineStatus = new(image is null ? "Preparing reply…" : "Preparing image generation…");
        RefreshDraft();
        RefreshChats(scroll: true);
        RefreshStreamTimer();
        run.Task = RunTurnAsync(run, history, copy);
    }

    private async Task RunTurnAsync(Generation run, ChatMessage[] history, bool copy)
    {
        var state = ReplyState.Complete;
        string? detail = null;
        bool shortened;
        try
        {
            void UpdateStatus(EngineStatus status) => Dispatcher.BeginInvoke(() => ShowTurnStatus(run, status));
#if NOTHING_LAPTOP
            if (run.Image is { } image)
            {
                run.Image = await RenderImageAsync(run, image, history[^1]);
            }
            else
#endif
            {
                ModelTools? tools = null;
                string? presentationInstructions = null;
#if NOTHING_LAPTOP
                ImageSettings imageOptions = CurrentImageSettings;
                tools = _workspaceTools.ForTurn(run.EnabledTools, UpdateStatus, search =>
                    {
                        run.TrackSearch(search);
                        Dispatcher.BeginInvoke(() => ShowToolActivity(run, search.Id, () => SearchCard(search.Id, search)));
                    }, activity =>
                    {
                        run.TrackActivity(activity);
                        Dispatcher.BeginInvoke(() => ShowToolActivity(run, activity.Id, () => WorkspaceCard(activity)));
                    }, ApprovePowerShell, (prompts, scratch, starting, progress, cancellation) =>
                        RenderOfficeImagesAsync(imageOptions, prompts, scratch, starting, progress, cancellation), history[^1].Text);
                if (run.InteractiveReplies)
                {
                    presentationInstructions = InteractiveReply.Instructions;
                    var recent = history.Where(message => message.Widgets is { Length: > 0 }).TakeLast(2)
                        .Select(message => message.Id).ToHashSet();
                    if (recent.Count > 0) history = history.Select(message =>
                        recent.Contains(message.Id) ? InteractiveReply.AddRecentContext(message) : message).ToArray();
                }
#endif
                if (!_state.MemoryDisabled)
                {
                    string memoryBlock = _memory.FormatForChatPrompt(run.Model?.IsRemote == true ? 1800 : 900);
                    if (!string.IsNullOrEmpty(memoryBlock))
                        presentationInstructions = string.IsNullOrEmpty(presentationInstructions)
                            ? memoryBlock : memoryBlock + "\n\n" + presentationInstructions;
                }
                history = history.Where(message => message.Role != "assistant" || !string.IsNullOrWhiteSpace(message.Text)).ToArray();
                DocumentAttachment[] documents = DocumentQuestions.Collect(history);
                if (documents.Length > 0)
                {
                    presentationInstructions = DocumentQuestions.Instructions + "\n\n" + presentationInstructions;
                    ChatMessage[] original = history;
                    history = await Task.Run(() => DocumentQuestions.PrepareAsync(_engine, run.Model!, original, documents,
                        run.CpuOnly, run.QwenReasoning, UpdateStatus, run.Cancel.Token), run.Cancel.Token);
                }
                var conversation = new ModelConversation(_engine, run.Model!, history, run.CpuOnly, run.Thinking,
                    UpdateStatus, run.Append, run.AppendThought, tools, presentationInstructions, grounded: documents.Length > 0,
                    qwenReasoning: run.QwenReasoning, providerThinking: run.ProviderThinking);
                shortened = await Task.Run(() => conversation.RunAsync(run.Cancel.Token), run.Cancel.Token);
                if (shortened) detail = "This reply used the most recent turns.";
            }
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested)
        {
            state = ReplyState.Stopped;
            detail = "Generation stopped.";
        }
        catch (InferenceException error)
        {
            state = ReplyState.Failed;
            detail = error.Message;
            Trace.WriteLine(error.Diagnostic);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            state = ReplyState.Failed;
            detail = "Couldn't reach the model or its files. Check the drive and try again.";
            Trace.WriteLine(error.Message);
        }

        string answer = run.Text;
#if NOTHING_LAPTOP
        InteractiveReply? interactive = run.InteractiveReplies && run.Image is null
            ? InteractiveReply.Read(answer, complete: true, run.AcceptJsonWidget) : null;
        if (interactive is not null) answer = interactive.Text;
#endif
        string thinking = run.Thought;
        var searches = run.Searches;
        if (_state.Chats.FirstOrDefault(chat => chat.Id == run.Chat) is { } current)
        {
            PutChat(current with
            {
                Updated = DateTimeOffset.UtcNow,
                Messages = current.Messages.Select(message => message.Id == run.Reply
                    ? message with { Text = answer, State = state, Detail = detail,
                        Thinking = string.IsNullOrWhiteSpace(thinking) ? null : thinking,
                        Searches = searches.Length == 0 ? null : searches, Activities = run.Activities, Image = run.Image,
#if NOTHING_LAPTOP
                        Widgets = interactive is { Widgets.Length: > 0 } ? interactive.Widgets : null,
#endif
                    } : message).ToArray(),
            });
        }
        _store.Save(_state);
        _generation = null;
        run.Cancel.Dispose();
        SetValue(TurnActionsEnabledProperty, true);
        RefreshStreamTimer();
        _engineStatus = run.Image is not null ? new("Image mode ready", true)
            : run.Backend ?? new(state == ReplyState.Failed ? "Model unavailable" : "Idle");
        if (_quitting) return;

        RefreshChats(scroll: _state.ActiveChat == run.Chat && IsNearEnd());
        RefreshControls();
        if (state == ReplyState.Complete && run.Image is null && !_state.MemoryDisabled && history.Length > 0)
            _memory.RecordTurn("chat", history[^1].Text, answer, "chat");
        if (copy && state == ReplyState.Complete)
        {
#if NOTHING_LAPTOP
            answer = WithSearchLinks(answer, searches);
#endif
            await CopyAsync(answer, automatic: true);
        }
        else if (state == ReplyState.Failed)
        {
            if (_compact && _state.ActiveChat == run.Chat) SetNotice(detail);
            if (!IsVisible) Notify("Couldn't finish reply", 2100, warning: true);
        }
        if (run.Image is null && (run.Model != SelectedModel || run.CpuOnly != _state.CpuOnly)) ScheduleWarmup();
    }

    private void ShowTurnStatus(Generation run, EngineStatus status)
    {
        if (_generation != run || _quitting || run.Cancel.IsCancellationRequested) return;
        if (status.Ready) run.Backend = status;
        _engineStatus = status.Ready ? new("Generating…") : status;
#if NOTHING_LAPTOP
        if (run.Image is not null && _liveImageStatus is { } imageStatus) imageStatus.Text = status.Text;
#endif
        RefreshControls();
    }

    private void Stop()
    {
        if (_generation is not { } run || run.Cancel.IsCancellationRequested) return;
        run.Cancel.Cancel();
        _engineStatus = new("Stopping…");
        RefreshControls();
    }

    private long _warmupSeq;

    private void ScheduleWarmup()
    {
        _warmup?.Cancel();
        long seq = Interlocked.Increment(ref _warmupSeq);
        if (_quitting) return;
#if NOTHING_LAPTOP
        if (_state.ImageMode)
        {
            _engineStatus = new("Image mode ready", true);
            RefreshControls();
            return;
        }
#endif
        if (SelectedModel is not { } model)
        {
            _engineStatus = new("No model available");
            RefreshControls();
            return;
        }
        var request = new CancellationTokenSource();
        _warmup = request;
        bool cpu = _state.CpuOnly;
        _engineStatus = new($"Loading {model.DisplayName}…");
        RefreshControls();
        _warmTask = WarmAsync(model, cpu, request, seq);
    }

    private async Task WarmAsync(ModelSlot model, bool cpuOnly, CancellationTokenSource request, long seq)
    {
        try
        {
            await Task.Delay(160, request.Token);
            await Task.Run(() => _engine.WarmAsync(model, cpuOnly, status =>
                Dispatcher.BeginInvoke(() =>
                {
                    // Guard by monotonic warmup sequence (NOT _warmup == request) because fast remote providers
                    // clear _warmup in finally before the UI thread processes this BeginInvoke callback!
                    if (Volatile.Read(ref _warmupSeq) == seq && !request.IsCancellationRequested && _generation is null && !_quitting)
                    {
                        _engineStatus = status;
                        RefreshControls();
                    }
                }), request.Token), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InferenceException error)
        {
            if (Volatile.Read(ref _warmupSeq) == seq && _generation is null && !_quitting)
            {
                _engineStatus = new("Model unavailable");
                SetNotice(error.Message);
                Trace.WriteLine(error.Diagnostic);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (Volatile.Read(ref _warmupSeq) == seq && _generation is null && !_quitting)
            {
                _engineStatus = new("Model unavailable");
                SetNotice("Couldn't open the model files. Check the drive and try again.");
                Trace.WriteLine(error.Message);
            }
        }
        finally
        {
            if (_warmup == request) _warmup = null;
            request.Dispose();
        }
    }

    private void PutChat(Chat chat) => _state = _state with
    {
        Chats = _state.Chats.Any(current => current.Id == chat.Id)
            ? _state.Chats.Select(current => current.Id == chat.Id ? chat : current).ToArray()
            : [.. _state.Chats, chat]
    };

    private FrameworkElement MessageCard(Guid chat, ChatMessage message)
    {
#if NOTHING_LAPTOP
        if (message.Image is { } image) return ImageCard(chat, message, image);
#endif
        bool user = message.Role == "user";
        bool pending = message.State == ReplyState.Pending;
        var card = new StackPanel { Margin = new Thickness(user ? 21 : 0, 4, 0, 14) };
        var header = new DockPanel { Margin = new Thickness(1, 0, 1, 4), LastChildFill = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        if (user)
            actions.Children.Add(TurnAction("\uE70F", "Edit prompt", () => _ = EditAsync(chat, message)));
        else if (!pending)
        {
            if (message.Text.Length > 0)
            {
                string copy = message.Text;
#if NOTHING_LAPTOP
                copy = WithSearchLinks(copy, message.GetSearches());
#endif
                actions.Children.Add(MessageAction("\uE8C8", "Copy response", () => _ = CopyAsync(copy)));
            }
            actions.Children.Add(TurnAction("\uE72C", "Retry response", () => Retry(chat, message)));
        }
        header.Children.Add(actions);
        var title = new TextBlock
        {
            Text = user ? "You" : message.Model ?? "Nothing", FontSize = 11.5,
            Foreground = Brush(user ? "Secondary" : "Accent"), FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        header.Children.Add(title);
        card.Children.Add(header);

        var body = new StackPanel();
#if NOTHING_LAPTOP
        AddToolCards(body, message, pending && _generation?.Reply == message.Id ? _generation : null);
#endif
        if (message.Photos.Length > 0)
        {
            var strip = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (Photo photo in message.Photos) strip.Children.Add(PhotoButton(photo));
            body.Children.Add(strip);
        }
        if (message.Documents is { Length: > 0 } documents)
        {
            var strip = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (DocumentAttachment document in documents)
                strip.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = Brush("Line"),
                    Background = Brush("Raised"), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 3),
                    Child = new TextBlock { Text = document.Caption, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 },
                });
            body.Children.Add(strip);
        }
        if (pending)
        {
            Generation? active = _generation?.Reply == message.Id ? _generation : null;
            _streamPlaceholder = new TextBlock
            {
                Text = "Waiting for the model…", FontSize = 14, Foreground = Brush("Muted"),
            };
            _liveReply = new MarkdownView.Live(code => _ = CopyAsync(code));
            _liveReply.View.Visibility = Visibility.Collapsed;
            if (active?.Thinking == true) AddLiveThinking(body);
            body.Children.Add(_streamPlaceholder);
            body.Children.Add(_liveReply.View);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(message.Thinking)) AddSavedThinking(body, message.Thinking);
            if (message.Text.Length > 0)
                body.Children.Add(MarkdownView.Create(message.Text, user, text => _ = CopyAsync(text)));
        }
#if NOTHING_LAPTOP
        if (!pending && message.Widgets is { Length: > 0 } widgets)
            for (int index = 0; index < widgets.Length; index++)
            {
                int widgetIndex = index;
                body.Children.Add(ChatWidgetView.Create(widgets[index], checks => SaveWidgetChecks(chat, message.Id, widgetIndex, checks),
                    secondary: index > 0));
            }
        if (message.Artifact is { Length: > 0 } filename)
            body.Children.Add(ArtifactButton(filename));
        if (message.SaveableRoutine is { Steps.Length: > 0 } routine)
        {
            var saveBtn = new Button
            {
                Content = "Save as Routine", Style = StyleFor("ActionButton"),
                Background = Brush("Raised"), BorderBrush = Brush("Line"),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
                ToolTip = $"Save \"{routine.Name}\" ({routine.Steps.Length} steps) to Data\\routines\\",
            };
            AutomationProperties.SetName(saveBtn, "Save as Routine");
            saveBtn.Click += (_, _) =>
            {
                _computerUse?.Routines.Save(routine);
                saveBtn.Content = "Saved to Routines";
                saveBtn.IsEnabled = false;
                SetNotice($"Saved routine \"{routine.Name}\" ({routine.Steps.Length} steps).");
            };
            body.Children.Add(saveBtn);
        }
#endif
        if (!string.IsNullOrWhiteSpace(message.Detail))
        {
            body.Children.Add(new TextBlock
            {
                Text = message.Detail, TextWrapping = TextWrapping.Wrap, FontSize = 11.5,
                Foreground = Brush(message.State == ReplyState.Failed ? "Warning" : "Muted"),
                Margin = new Thickness(0, message.Text.Length > 0 ? 7 : 0, 0, 0),
            });
        }
        if (user)
        {
            card.Children.Add(new Border
            {
                Background = Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(9), Child = body,
            });
        }
        else card.Children.Add(body);
        return card;
    }

    private Button PhotoButton(Photo photo)
    {
        var button = new Button
        {
            Style = StyleFor("ActionButton"), Width = 95, Height = 58, Content = photo.Name,
            Padding = new Thickness(2), BorderBrush = Brush("Line"), Background = Brush("Raised"),
            Margin = new Thickness(0, 0, 7, 5), ToolTip = photo.Name, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetName(button, $"Preview {photo.Name}");
        button.Click += (_, _) => _ = OpenStoredPhotoAsync(photo);
        _ = LoadPhotoButton(photo, button, _transcriptLifetime.Token);
        return button;
    }

    private async Task LoadPhotoButton(Photo photo, Button button, CancellationToken cancellation)
    {
        try
        {
            BitmapSource preview = await ReadPhotoPreviewAsync(photo, 210, cancellation);
            if (!cancellation.IsCancellationRequested)
                button.Content = new Image { Source = preview, Stretch = Stretch.UniformToFill };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            button.Content = "Image missing";
            button.IsEnabled = false;
        }
    }

    private async Task<BitmapSource> ReadPhotoPreviewAsync(Photo photo, int width, CancellationToken cancellation = default)
    {
        await _previewDecodes.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            byte[] bytes = await _store.ReadPhotoAsync(photo, cancellation).ConfigureAwait(false);
            return await Task.Run(() => Desktop.Preview(bytes, width), cancellation).ConfigureAwait(false);
        }
        finally { _previewDecodes.Release(); }
    }

    private async Task OpenStoredPhotoAsync(Photo photo)
    {
        int request = ++_imagePreviewRequest;
        try
        {
            BitmapSource bitmap = await ReadPhotoPreviewAsync(photo, 0);
            if (!_quitting && IsVisible && request == _imagePreviewRequest) PreviewPhoto(photo, bitmap);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            if (!_quitting && IsVisible && request == _imagePreviewRequest) SetNotice("Couldn't open the image.");
        }
    }

    private Button TurnAction(string glyph, string label, Action action)
    {
        Button button = MessageAction(glyph, label, action);
        button.SetBinding(IsEnabledProperty, new Binding(nameof(TurnActionsEnabled)) { Source = this, Mode = BindingMode.OneWay });
        return button;
    }

    private static Button MessageAction(string glyph, string label, Action action, bool enabled = true)
    {
        var button = new Button
        {
            Style = StyleFor("IconButton"), Content = glyph, ToolTip = label, Width = 27, Height = 24, MinHeight = 24,
            FontSize = 12, IsEnabled = enabled,
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    private void RefreshStreamTimer()
    {
        if (IsVisible && !_compact && _generation is { Image: null }) _streamTimer.Start();
        else _streamTimer.Stop();
    }

    private async Task UpdateStreamAsync()
    {
        if (_formattingStream || Stopwatch.GetTimestamp() < _nextStreamUpdate || _liveReply is not { } reply ||
            _streamPlaceholder is not { IsLoaded: true } placeholder ||
            _generation is not { } run || _state.ActiveChat != run.Chat) return;
        MarkdownView.Live? thinking = _liveThinking;
        Expander? thinkingPanel = _thinkingPanel;
        string? thought = thinkingPanel?.IsExpanded == true && thinking is { View.IsMouseCaptureWithin: false }
            ? run.ThoughtAfter(thinking.Text.Length) : null;
        string? answer = reply.View.IsMouseCaptureWithin ? null : run.TextAfter(_liveRawTextLength);
        if (string.IsNullOrWhiteSpace(answer)) answer = null;
        if (string.IsNullOrWhiteSpace(thought)) thought = null;
        if (answer is null && thought is null) return;

        string previous = reply.Text;
        _formattingStream = true;
        try
        {
            var updates = await Task.Run(() =>
            {
                string? visible = answer;
#if NOTHING_LAPTOP
                if (visible is not null && run.InteractiveReplies)
                    visible = InteractiveReply.Read(visible, complete: false, run.AcceptJsonWidget).Text;
#endif
                return (Answer: visible is not null && visible != previous ? MarkdownView.Prepare(visible) : null,
                    Thought: thought is null ? null : MarkdownView.Prepare(thought));
            });
            if (_generation != run || _liveReply != reply || _quitting || _compact || !IsVisible || !placeholder.IsLoaded) return;

            long start = Stopwatch.GetTimestamp();
            bool scroll = IsNearEnd();
            bool changed = false;
            if (thinkingPanel?.IsExpanded == true && updates.Thought is { } formattedThought && thinking!.Update(formattedThought))
            {
                thinkingPanel.Visibility = Visibility.Visible;
                changed = true;
            }
            if (answer is not null && !reply.View.IsMouseCaptureWithin)
            {
                _liveRawTextLength = answer.Length;
                if (updates.Answer is { } formattedAnswer && reply.Update(formattedAnswer))
                {
                    reply.View.Visibility = Visibility.Visible;
                    changed = true;
                }
            }
            if (changed)
            {
                placeholder.Visibility = Visibility.Collapsed;
                if (scroll) ScrollToEnd();
            }
            // Leave time for input between expensive layout updates in very long replies.
            long elapsed = Stopwatch.GetTimestamp() - start;
            _nextStreamUpdate = start + Math.Min(Stopwatch.Frequency / 4, elapsed * 4);
        }
        finally { _formattingStream = false; }
    }

    private bool IsNearEnd() => FeedScroll.ScrollableHeight - FeedScroll.VerticalOffset < 90;
    private void ScrollToEnd()
    {
        if (_scheduledScroll is { Status: DispatcherOperationStatus.Pending }) return;
        _scheduledScroll = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FeedScroll.ScrollToEnd());
    }

    private sealed class Generation(Guid chat, Guid reply, ModelSlot? model, bool cpuOnly, bool thinking,
        InferSsdReasoning qwenReasoning, ThinkingLevel? providerThinking = null)
    {
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thought = new();
        public Guid Chat { get; } = chat;
        public Guid Reply { get; } = reply;
        public ModelSlot? Model { get; } = model;
        public ImageReply? Image { get; set; }
        public bool CpuOnly { get; } = cpuOnly;
        public bool Thinking { get; } = model?.RemoteProvider is { } rp
            ? (providerThinking ?? rp.DefaultThinking) is not (ThinkingLevel.Off or ThinkingLevel.Instant)
            : model?.UsesInferSsd == true ? qwenReasoning != InferSsdReasoning.Off : thinking;
        public InferSsdReasoning QwenReasoning { get; } = qwenReasoning;
        public ThinkingLevel? ProviderThinking { get; } = providerThinking;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public EngineStatus? Backend { get; set; }
#if NOTHING_LAPTOP
        public ToolAccess EnabledTools { get; set; }
        public bool InteractiveReplies { get; set; }
        public bool AcceptJsonWidget { get; set; }
        private readonly Dictionary<Guid, SearchActivity> _searches = [];
        private readonly Dictionary<Guid, WorkspaceActivity> _activities = [];
        public void TrackSearch(SearchActivity activity) { lock (_searches) _searches[activity.Id] = activity; }
        public void TrackActivity(WorkspaceActivity activity) { lock (_activities) _activities[activity.Id] = activity; }
        public SearchActivity[] Searches { get { lock (_searches) return _searches.Values.ToArray(); } }
        public WorkspaceActivity[]? Activities { get { lock (_activities) return _activities.Count == 0 ? null : _activities.Values.ToArray(); } }
#else
        public SearchActivity[] Searches => [];
        public WorkspaceActivity[]? Activities => null;
#endif
        public string Text { get { lock (_text) return _text.ToString(); } }
        public string? TextAfter(int length) { lock (_text) return _text.Length == length ? null : _text.ToString(); }
        public void Append(string token) { lock (_text) _text.Append(token); }
        public string Thought { get { lock (_thought) return _thought.ToString(); } }
        public string? ThoughtAfter(int length) { lock (_thought) return _thought.Length == length ? null : _thought.ToString(); }
        public void AppendThought(string token) { lock (_thought) _thought.Append(token); }
    }
}
