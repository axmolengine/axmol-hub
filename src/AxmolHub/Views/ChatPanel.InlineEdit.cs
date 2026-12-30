using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

public partial class ChatPanel
{
    /// <summary>
    /// Shared view handles for the composer toolbar chips (permission, mode indicator, model picker).
    /// Both the bottom composer and the active inline message edit composer pass through the same
    /// sync helpers so every choice stays 1:1 synchronized.
    /// </summary>
    private sealed record ComposerChoiceStrip(
        Button PermissionChip,
        Avalonia.Controls.Shapes.Path PermissionChipIcon,
        TextBlock PermissionChipLabel,
        Button ModeIndicatorButton,
        Avalonia.Controls.Shapes.Path ModeIndicatorIcon,
        TextBlock ModeIndicatorLabel,
        Button ModelPicker,
        Avalonia.Controls.Shapes.Ellipse SelectedBalanceAlertDot,
        Avalonia.Controls.Shapes.Path SelectedPoolIcon,
        TextBlock SelectedModelLabel,
        TextBlock SelectedReasoningLabel,
        StackPanel SelectedSpeedBadge,
        TextBlock SelectedSpeedLabel);

    /// <summary>
    /// The editable surface that composer gestures (+ menu, clipboard paste, drag-and-drop, attachment chips)
    /// act on. The bottom composer resolves to the session's live draft; an active inline edit resolves to its
    /// own per-turn draft so both share the exact same handlers without duplication.
    /// </summary>
    private sealed class ComposerTarget
    {
        public required TextBox Editor { get; init; }
        public required Border Frame { get; init; }
        public required WrapPanel AttachmentPanel { get; init; }
        public required Func<List<ContextAttachment>> Attachments { get; init; }
        public required Func<List<PendingPicture>> Pictures { get; init; }
        public required Func<bool> IsCurrent { get; init; }
        public required Action OnAttachmentsChanged { get; init; }
        public required Action OnPicturesChanged { get; init; }
        public bool IsBottom { get; init; }
    }

    private sealed class InlineEditDraft
    {
        public string Text = "";
        public readonly List<ContextAttachment> Attachments = [];
        public readonly List<PendingPicture> Pictures = [];
        public bool Seeded;
        public long Revision;
        public bool GoalExplicitlyCleared;
    }

    private sealed class ActiveInlineEdit
    {
        public required string SessionId { get; init; }
        public required long OccurrenceKey { get; init; }
        public required Border Row { get; init; }
        public required TextBox Editor { get; init; }
        public required InlineEditDraft Draft { get; init; }
        public required ComposerChoiceStrip Choices { get; init; }
        public required Action Close { get; init; }
        public required Action Suspend { get; init; }
    }

    private ComposerChoiceStrip? _bottomChoices;
    private ComposerTarget? _bottomTarget;
    private ActiveInlineEdit? _activeInlineEdit;
    private Control? _modelMenuAnchor;

    private ComposerTarget ResolveComposerTarget(ComposerTarget? target) => target ?? _bottomTarget!;

    private void InitializeComposerChoices()
    {
        _bottomChoices = new ComposerChoiceStrip(
            PermissionChip,
            PermissionChipIcon,
            PermissionChipLabel,
            ModeIndicatorButton,
            ModeIndicatorIcon,
            ModeIndicatorLabel,
            ModelPicker,
            SelectedBalanceAlertDot,
            SelectedPoolIcon,
            SelectedModelLabel,
            SelectedReasoningLabel,
            SelectedSpeedBadge,
            SelectedSpeedLabel);
        _bottomTarget = new ComposerTarget
        {
            Editor = InputBox,
            Frame = ComposerFrame,
            AttachmentPanel = ContextAttachmentPanel,
            Attachments = () => _contextAttachments,
            Pictures = () => _pendingPictures,
            IsCurrent = () => _chat.ActiveConversation?.Archived != true,
            OnAttachmentsChanged = () => UpdateContextRing(),
            OnPicturesChanged = () => UpdateSendState(),
            IsBottom = true,
        };
        _modelMenuAnchor = ModelPicker;

        ComposerFrame.AddHandler(PointerPressedEvent, (_, _) => CancelActiveInlineEdit(),
            RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Attaches the shared text-box right-click menu, Ctrl/Cmd+V image paste, and file drag-and-drop handlers
    /// to either the bottom composer or an in-place message edit composer.
    /// </summary>
    private void AttachComposerGestures(ComposerTarget target)
    {
        async Task PasteAsync()
        {
            if (target.Editor.IsReadOnly || !target.IsCurrent()) return;
            var epoch = _composerEpoch;
            if (!await TryPastePictureAsync(target) && epoch == _composerEpoch && target.IsCurrent())
                target.Editor.Paste();
        }

        SelectionMenu.AttachTextBox(target.Editor, PasteAsync);

        // Claim the key before awaiting the clipboard so TextBox cannot also paste the file path.
        target.Editor.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.V) return;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
            e.Handled = true;
            await PasteAsync();
        }, RoutingStrategies.Tunnel);

        // Dropping a capture or file onto the composer frame attaches it to this surface.
        DragDrop.SetAllowDrop(target.Frame, true);
        DragDrop.AddDragOverHandler(target.Frame, (_, e) =>
        {
            var carries = target.IsCurrent() && DragCarriesFiles(e);
            e.DragEffects = carries ? DragDropEffects.Copy : DragDropEffects.None;
            target.Frame.Classes.Set("drag-over", carries);
        });
        DragDrop.AddDragLeaveHandler(target.Frame, (_, _) => target.Frame.Classes.Remove("drag-over"));
        DragDrop.AddDropHandler(target.Frame, (_, e) => OnComposerDrop(target, e));
    }

    private void ResetComposerMode()
    {
        if (GoalDraftSelectedForActiveConversation)
        {
            if (_activeInlineEdit is { } active) active.Draft.GoalExplicitlyCleared = true;
            ClearGoalDraftSelection();
        }
        else if (_chat.ActiveMode is ChatModes.Ask or ChatModes.Plan)
            _chat.SelectMode(ChatModes.Agent);
        RefreshComposerChoices();
    }

    private void ApplyModelPicker(ComposerChoiceStrip strip)
    {
        if (_chat.ActiveConversation is { IsGroup: true } groupConv)
        {
            var members = groupConv.Members!;
            var primary = members.FirstOrDefault(m => m.Id == groupConv.DefaultMemberId) ?? members[0];
            var groupPoolOn = _chat.IsProviderPoolEnabledFor(groupConv.Id);
            var pool = groupPoolOn ? _chat.ResolveProviderPoolFor(primary.ProviderId, primary.ModelName) : null;
            var showPool = groupPoolOn && members.Any(m => _chat.IsInProviderPool(m.ProviderId));
            ApplyPoolPillIndicator(strip, showPool, pool);

            strip.SelectedModelLabel.Text = "@" + primary.DisplayName;
            strip.SelectedReasoningLabel.IsVisible = true;
            strip.SelectedReasoningLabel.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("ChatGroupMemberCountFormat"), members.Count);
            ToolTip.SetTip(strip.SelectedReasoningLabel, null);
            strip.SelectedSpeedBadge.IsVisible = false;
            strip.SelectedSpeedLabel.Text = "";
            ToolTip.SetTip(strip.SelectedSpeedBadge, null);
            strip.ModelPicker.IsEnabled = !groupConv.Archived;
            var baseTip = $"{primary.DisplayName} · {MemberAccessLabel(primary.Access)} · {MemberModelDisplay(primary)}";
            ToolTip.SetTip(strip.ModelPicker, showPool && pool is { TotalCount: >= 2 }
                ? $"{baseTip} · {ProviderPoolDisplay.AvailabilityBadge(pool.AvailableCount, pool.TotalCount)}"
                : baseTip);
            return;
        }
        var choices = _chat.AvailableChatModels.ToArray();
        var selected = _chat.SelectedChatModel is { } active
            ? choices.FirstOrDefault(choice =>
                choice.Provider.Id == active.Provider.Id
                && string.Equals(choice.ModelName, active.ModelName, StringComparison.OrdinalIgnoreCase))
            : null;
        strip.SelectedModelLabel.Text = selected?.ModelName ?? HubStrings.Get("NoAvailableChatModels");
        var supportsReasoning = selected is not null
            && ModelCatalog.SupportsReasoningEffort(selected.Provider, selected.ModelName);
        var routed = supportsReasoning && _chat.ActiveRouting == ChatRouting.Auto;
        var route = routed && _chat.ActiveConversation is { } session
            ? _chat.LastRouteFor(session.Id)
            : null;
        var displayedEffort = _chat.ActiveReasoningEffort;
        strip.SelectedReasoningLabel.IsVisible = supportsReasoning;
        strip.SelectedReasoningLabel.Text = !supportsReasoning ? ""
            : routed ? HubStrings.Get("ChatRoutingAutoChip")
            : ReasoningChoiceLabel(displayedEffort);
        ToolTip.SetTip(strip.SelectedReasoningLabel, routed
            ? route is { } chosen
                ? $"{chosen.Model} · {ReasoningEffortLabel(chosen.Effort)} — {chosen.Reason}"
                : HubStrings.Get("ChatRoutingAuto")
            : null);
        var speedTier = _chat.ActiveSpeedTier;
        var showSpeedBadge = selected is not null && speedTier != ChatSpeedTiers.Default;
        strip.SelectedSpeedBadge.IsVisible = showSpeedBadge;
        strip.SelectedSpeedBadge.Classes.Set("flex", speedTier == ChatSpeedTiers.Flex);
        strip.SelectedSpeedBadge.Classes.Set("fast", speedTier == ChatSpeedTiers.Fast);
        strip.SelectedSpeedBadge.Classes.Set("ultrafast", speedTier == ChatSpeedTiers.Ultrafast);
        strip.SelectedSpeedLabel.Text = showSpeedBadge ? HubStrings.Get(SpeedTierLabelKey(speedTier)) : "";
        ToolTip.SetTip(strip.SelectedSpeedBadge, showSpeedBadge ? HubStrings.Get(SpeedTierHintKey(speedTier)) : null);
        var poolEnabled = selected is not null
            && _chat.ActiveProviderPoolEnabled
            && _chat.IsInProviderPool(selected.Provider.Id);
        var poolResolution = poolEnabled ? _chat.ResolveProviderPoolForModel(selected) : null;
        ApplyPoolPillIndicator(strip, poolEnabled, poolResolution);
        UpdateBalanceAlertDot(strip, selected, poolEnabled, poolResolution);
        strip.ModelPicker.IsEnabled = choices.Length > 0;
        ToolTip.SetTip(strip.ModelPicker, selected is null
            ? HubStrings.Get("NoAvailableChatModels")
            : selected.Provider.Name + " · " + selected.ModelName);
    }

    private static void ApplyPoolPillIndicator(ComposerChoiceStrip strip, bool showPool, ProviderPoolResolution? pool)
    {
        strip.SelectedPoolIcon.IsVisible = showPool;
        strip.ModelPicker.Classes.Set("pool-active", showPool);
        if (!showPool)
        {
            ToolTip.SetTip(strip.SelectedPoolIcon, null);
            return;
        }

        var hasResolution = pool is { TotalCount: > 0 };
        var healthy = !hasResolution || (pool!.TotalCount >= 2 && pool.AvailableCount > 0);
        strip.SelectedPoolIcon.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty,
            new DynamicResourceExtension(healthy ? "Hub.Link" : "Hub.WarningText"));
        var tip = !hasResolution
            ? HubStrings.Get("ChatGroupProviderPool")
            : pool!.TotalCount >= 2 && pool.AvailableCount == 0
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("ModelPickerPoolTooltipAllCooldown"), pool.TotalCount)
                : pool.TotalCount >= 2
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        HubStrings.Get("ModelPickerPoolTooltipActive"), pool.AvailableCount, pool.TotalCount)
                    : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        HubStrings.Get("ModelPickerPoolTooltipWarning"), pool.AvailableCount);
        ToolTip.SetTip(strip.SelectedPoolIcon, tip);
    }

    private void ApplyComposerChoices(ComposerChoiceStrip strip)
    {
        var mode = _chat.ActiveMode;
        var goalSelected = GoalDraftSelectedForActiveConversation && mode == ChatModes.Agent;
        strip.ModeIndicatorButton.IsVisible = goalSelected || mode is ChatModes.Ask or ChatModes.Plan;
        var indicatorMode = goalSelected ? ChatModes.Agent : mode;
        var modeGeometry = ThemeGeometry(ComposerModeIconKey(indicatorMode));
        strip.ModeIndicatorIcon.Data = modeGeometry;
        HubActionIcon.FitBounds(strip.ModeIndicatorIcon, modeGeometry, size: 13);
        strip.ModeIndicatorLabel.Text = HubStrings.Get(goalSelected ? "ChatModeGoal" : mode switch
        {
            ChatModes.Ask => "ChatModeAsk",
            _ => "ChatModePlan",
        });
        var tip = goalSelected
            ? HubStrings.Get("ChatGoalDraftResetHint")
            : mode is ChatModes.Ask or ChatModes.Plan ? HubStrings.Get("ChatModeResetHint") : null;
        ToolTip.SetTip(strip.ModeIndicatorButton, tip);

        var permission = _chat.ActiveApprovalMode;
        strip.PermissionChipIcon.Data = ThemeGeometry(ToolApprovalIconKey(permission));
        strip.PermissionChipLabel.Text = HubStrings.Get(ToolApprovalModeKey(permission));
        strip.PermissionChip.Classes.Set("danger", permission == ToolApprovalModes.Full);
        ToolTip.SetTip(strip.PermissionChip, HubStrings.Get(ToolApprovalModeHintKey(permission)));
    }

    private void CancelActiveInlineEdit()
    {
        _activeInlineEdit?.Close();
    }

    private void SuspendActiveInlineEdit()
    {
        if (_activeInlineEdit is not { } active) return;
        active.Suspend();
    }

    private int FindTranscriptItemIndex(string sessionId, long occurrenceKey)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (item.Session == sessionId && item.Key.Occurrence == occurrenceKey && item.Turn is not null)
                return i;
        }
        return -1;
    }

    private void RefreshInlineEditDimming()
    {
        var edit = _activeInlineEdit;
        var editItemIndex = edit is not null && edit.SessionId == _renderedConversationId
            ? FindTranscriptItemIndex(edit.SessionId, edit.OccurrenceKey)
            : -1;
        var dimming = editItemIndex >= 0;

        foreach (var (_, entry) in _realizedTranscript)
            entry.Host.Classes.Set("inline-edit-dimmed", dimming && entry.Item.Ordinal > editItemIndex);

        ComposerFrame.Classes.Set("inline-edit-dimmed", dimming);
        ComposerShadow.Classes.Set("inline-edit-dimmed", dimming);
    }

    private void ApplyInlineEditDimming(VirtualTranscriptItem item, StackPanel host)
    {
        var edit = _activeInlineEdit;
        if (edit is null || edit.SessionId != _renderedConversationId)
        {
            host.Classes.Remove("inline-edit-dimmed");
            return;
        }
        var editItemIndex = FindTranscriptItemIndex(edit.SessionId, edit.OccurrenceKey);
        host.Classes.Set("inline-edit-dimmed", editItemIndex >= 0 && item.Ordinal > editItemIndex);
    }

    /// <summary>
    /// Replaces a user message row in-place with an inline composer card matching the bottom composer:
    /// synced mode/permission/model toolbar on the bottom row, shared attachment/picture paste and drop
    /// handling, circular cancel (×) and confirm (✓) buttons on the right, and visual dimming of everything
    /// below the edited message to show what confirming will drop.
    /// </summary>
    private void BeginInlineEdit(int index, Border row)
    {
        if (IsViewedStreaming || _chat.ActiveConversation is not { Archived: false } startConversation || _projection is null) return;
        if (index < 0 || index >= startConversation.Messages.Count) return;
        if (row.Classes.Contains("inline-editing")) return;

        var editSession = startConversation.Id;
        var editKey = _projection.KeyAt(index);
        if (_activeInlineEdit is { } existing
            && (existing.SessionId != editSession || existing.OccurrenceKey != editKey))
        {
            existing.Close();
        }
        // Only one inline edit draft belongs to a session at a time; starting a new edit clears any
        // suspended off-screen draft so scrolling back to it later cannot preempt the active editor.
        foreach (var stale in _inlineDrafts.Keys
            .Where(key => key.Session == editSession && key.Key != editKey)
            .ToArray())
            _inlineDrafts.Remove(stale);

        var turn = startConversation.Messages[index];
        var draftId = (editSession, editKey);
        if (!_inlineDrafts.TryGetValue(draftId, out var draft))
        {
            draft = new InlineEditDraft();
            _inlineDrafts[draftId] = draft;
        }
        if (!draft.Seeded)
        {
            draft.Seeded = true;
            draft.Text = turn.Text;
            foreach (var image in turn.Images)
            {
                var path = _chat.StoredImagePath(editSession, image.File);
                var bytes = ReadPictureBytes(path) ?? [];
                draft.Pictures.Add(new PendingPicture(bytes, image.File, image, editSession));
            }
        }

        var originalContent = row.Child;
        var hasSubsequent = index < startConversation.Messages.Count - 1;
        var closed = false;
        var confirming = false;

        var editor = new TextBox
        {
            Text = draft.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = HubStrings.Get("InputPlaceholder"),
        };
        editor.Classes.Add("message-edit");
        editor.Bind(TextBox.PlaceholderForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));

        var attachmentPanel = new WrapPanel
        {
            Classes = { "context-attachments" },
            IsVisible = false,
        };

        var confirmButton = BuildInlineConfirmButton(hasSubsequent);
        void UpdateConfirmState()
        {
            var hasText = (editor.Text ?? "").Trim().Length > 0;
            confirmButton.IsEnabled = hasText || draft.Pictures.Count > 0;
        }
        UpdateConfirmState();

        editor.PropertyChanged += (_, change) =>
        {
            if (closed || change.Property != TextBox.TextProperty) return;
            draft.Text = editor.Text ?? "";
            draft.Revision++;
            UpdateConfirmState();
        };

        void Teardown(bool dropDraft, bool restoreOriginal)
        {
            if (closed) return;
            closed = true;
            if (dropDraft) _inlineDrafts.Remove(draftId);
            row.Classes.Remove("inline-editing");
            if (restoreOriginal) row.Child = originalContent;
            if (_activeInlineEdit is { } active
                && active.SessionId == editSession && active.OccurrenceKey == editKey)
            {
                _activeInlineEdit = null;
            }
            ModelSettingsPopup.IsOpen = false;
            ModelSettingsPopup.PlacementTarget = ModelPicker;
            _modelMenuAnchor = ModelPicker;
            RefreshInlineEditDimming();
        }

        void Close() => Teardown(dropDraft: true, restoreOriginal: true);
        void Suspend() => Teardown(dropDraft: false, restoreOriginal: true);

        async Task CommitAsync()
        {
            if (closed || confirming || !confirmButton.IsEnabled) return;

            while (true)
            {
                var revision = draft.Revision;
                var edited = (editor.Text ?? "").Trim();
                var conversation = _chat.ActiveConversation;
                if ((edited.Length == 0 && draft.Pictures.Count == 0)
                    || conversation is null || conversation.Id != editSession || _projection is null
                    || !_projection.TryResolve(editKey, out var currentIndex))
                {
                    Close();
                    return;
                }

                bool? ResolveGoalOverride()
                {
                    if (_chat.ActiveMode != ChatModes.Agent) return false;
                    if (GoalDraftSelectedForActiveConversation) return true;
                    return draft.GoalExplicitlyCleared ? false : null;
                }

                var preGoalOverride = ResolveGoalOverride();
                if (_chat.ContinuationRefusalKey(conversation.Id, currentIndex, preGoalOverride) is { } preRefusal)
                {
                    AppendNotice(NoticeFor(preRefusal, conversation.Id), danger: true);
                    return;
                }

                var expectedCount = conversation.Messages.Count;
                var expectedLastId = expectedCount > 0 ? conversation.Messages[^1].Id : null;
                var laterUserTurns = CountSubsequentUserTurns(conversation, currentIndex);
                if (laterUserTurns > 0)
                {
                    confirming = true;
                    ModelSettingsPopup.IsOpen = false;
                    HubDialogResult decision;
                    try
                    {
                        var owner = TopLevel.GetTopLevel(this) as Window;
                        var body = string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            HubStrings.Get(laterUserTurns == 1
                                ? "EditHistoryConfirmBodySingle"
                                : "EditHistoryConfirmBodyFormat"),
                            laterUserTurns);
                        decision = await HubDialog.ShowAsync(
                            owner,
                            HubStrings.Get("EditHistoryConfirmTitle"),
                            body,
                            HubDialogButtons.OkCancel,
                            danger: true,
                            primaryCaption: HubStrings.Get("EditHistoryConfirmPrimary"));
                    }
                    finally
                    {
                        confirming = false;
                    }

                    if (closed) return;
                    if (decision != HubDialogResult.Ok)
                    {
                        editor.Focus();
                        return;
                    }
                    if (draft.Revision != revision)
                    {
                        AppendNotice(HubStrings.Get("ChatComposerDraftChanged"), danger: true);
                        editor.Focus();
                        return;
                    }
                }

                string? appendedContext = null;
                if (draft.Attachments.Count > 0)
                {
                    var attachmentSnapshot = draft.Attachments.ToArray();
                    confirming = true;
                    try
                    {
                        appendedContext = await ReadAttachmentContextAsync(attachmentSnapshot);
                    }
                    catch (Exception ex)
                    {
                        if (!closed) AppendNotice(HubStrings.Get("ChatAttachmentFailed") + ex.Message, danger: true);
                        return;
                    }
                    finally
                    {
                        confirming = false;
                    }
                    if (closed) return;
                    if (draft.Revision != revision)
                    {
                        AppendNotice(HubStrings.Get("ChatComposerDraftChanged"), danger: true);
                        editor.Focus();
                        return;
                    }
                }

                conversation = _chat.ActiveConversation;
                if (conversation is null || conversation.Id != editSession || _projection is null
                    || !_projection.TryResolve(editKey, out currentIndex))
                {
                    Close();
                    return;
                }

                var isGoalOverride = ResolveGoalOverride();
                if (_chat.ContinuationRefusalKey(conversation.Id, currentIndex, isGoalOverride) is { } postRefusal)
                {
                    AppendNotice(NoticeFor(postRefusal, conversation.Id), danger: true);
                    return;
                }

                // If another turn arrived while waiting on confirmation or attachment reads, re-evaluate
                // and re-confirm instead of silently truncating messages the user has not confirmed.
                var currentLastId = conversation.Messages.Count > 0 ? conversation.Messages[^1].Id : null;
                if (conversation.Messages.Count != expectedCount
                    || !string.Equals(currentLastId, expectedLastId, StringComparison.Ordinal))
                {
                    continue;
                }

                var addedPictures = PendingPictureBytes(draft.Pictures);
                var keptPictures = PendingReusedPictures(draft.Pictures);
                var sendAsGoal = isGoalOverride == true;
                if (!_chat.EditAndResend(conversation.Id, currentIndex, edited, isGoalOverride,
                        appendedContext, addedPictures, keptPictures, replacePictures: true,
                        expectedCount, expectedLastId))
                {
                    // Re-check if the transcript tail mutated under the session gate; otherwise keep editor open.
                    var latestLastId = conversation.Messages.Count > 0 ? conversation.Messages[^1].Id : null;
                    if (!IsViewedStreaming && (conversation.Messages.Count != expectedCount
                        || !string.Equals(latestLastId, expectedLastId, StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    return;
                }

                if (sendAsGoal)
                {
                    ClearGoalDraftSelection();
                    RefreshComposerChoices();
                }

                // The rebuild replaces the transcript subtree below, so detach without restoring the old pill.
                Teardown(dropDraft: true, restoreOriginal: false);
                ForgetNotice(conversation.Id);
                ForceRebuildMessages();
                if (!_chat.TryEnqueueContinuation(conversation.Id, out var refusalKey))
                    AppendNotice(NoticeFor(refusalKey, conversation.Id), danger: true);
                return;
            }
        }

        confirmButton.Click += (_, _) => _ = CommitAsync();
        var cancelButton = BuildInlineCancelButton(Close);

        var content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"),
        };

        var header = new StackPanel { Spacing = 6 };
        if (BuildReplyQuoteControl(editSession, turn) is { } quote) header.Children.Add(quote);
        if (BuildPeerOriginControl(turn) is { } origin) header.Children.Add(origin);
        if (header.Children.Count > 0)
        {
            header.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(header, 0);
            content.Children.Add(header);
        }

        Grid.SetRow(editor, 1);
        content.Children.Add(editor);

        Grid.SetRow(attachmentPanel, 2);
        content.Children.Add(attachmentPanel);

        var shadow = new Border
        {
            Classes = { "composer-shadow" },
            CornerRadius = new CornerRadius(14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false,
        };
        var frame = new Border
        {
            Classes = { "composer", "inline-composer", "focused" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ClipToBounds = true,
            Child = content,
        };

        void OnInlineDraftChanged()
        {
            draft.Revision++;
            UpdateConfirmState();
        }

        var inlineTarget = new ComposerTarget
        {
            Editor = editor,
            Frame = frame,
            AttachmentPanel = attachmentPanel,
            Attachments = () => draft.Attachments,
            Pictures = () => draft.Pictures,
            IsCurrent = () => !closed && !confirming,
            OnAttachmentsChanged = OnInlineDraftChanged,
            OnPicturesChanged = OnInlineDraftChanged,
            IsBottom = false,
        };
        AttachComposerGestures(inlineTarget);

        var (toolbar, choiceStrip) = BuildInlineComposerToolbar(inlineTarget, cancelButton, confirmButton);
        Grid.SetRow(toolbar, 3);
        content.Children.Add(toolbar);

        var host = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { shadow, frame },
        };

        // Registered on the tunnel for the same reason the bottom composer is: a TextBox with AcceptsReturn
        // marks Enter handled to insert a newline, so a plain subscriber never sees the key.
        editor.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                _ = CommitAsync();
            }
        }, RoutingStrategies.Tunnel);

        frame.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }, RoutingStrategies.Tunnel);

        row.Classes.Add("inline-editing");
        row.Child = host;

        _activeInlineEdit = new ActiveInlineEdit
        {
            SessionId = editSession,
            OccurrenceKey = editKey,
            Row = row,
            Editor = editor,
            Draft = draft,
            Choices = choiceStrip,
            Close = Close,
            Suspend = Suspend,
        };

        RenderContextAttachments(inlineTarget);
        ApplyModelPicker(choiceStrip);
        ApplyComposerChoices(choiceStrip);
        RefreshInlineEditDimming();

        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
    }

    private (Grid Toolbar, ComposerChoiceStrip Strip) BuildInlineComposerToolbar(
        ComposerTarget target, Button cancelButton, Button confirmButton)
    {
        var plusIcon = HubActionIcon.Create("Hub.Icon.Plus", size: 10, strokeThickness: 1.45);
        var plusButton = new Button
        {
            Classes = { "composer-plus" },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = plusIcon,
        };
        ToolTip.SetTip(plusButton, HubStrings.Get("ChatAddContext"));
        plusButton.Click += (_, _) => ShowMenu(BuildComposerMenu(target), plusButton);

        var permissionIcon = HubActionIcon.Create(null, size: 13, strokeThickness: 1.3, strokeKey: null);
        permissionIcon.VerticalAlignment = VerticalAlignment.Center;
        var permissionLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var permissionChip = new Button
        {
            Classes = { "chip", "permission-chip" },
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { permissionIcon, permissionLabel, BuildChipCaret() },
            },
        };
        permissionChip.Click += (_, _) => ShowMenu(BuildPermissionMenu(), permissionChip);

        var modeIcon = HubActionIcon.Create(null, size: 13, strokeThickness: 1.3);
        modeIcon.Classes.Add("mode-indicator-icon");
        modeIcon.HorizontalAlignment = HorizontalAlignment.Center;
        modeIcon.VerticalAlignment = VerticalAlignment.Center;
        var modeClose = new TextBlock
        {
            Classes = { "mode-indicator-close" },
            Text = "×",
            FontSize = 15,
            TextAlignment = TextAlignment.Center,
            Width = 14,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        modeClose.Bind(TextBlock.FontFamilyProperty, new DynamicResourceExtension("Hub.Font.Ui"));
        modeClose.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.DangerText"));
        var modeLabel = new TextBlock
        {
            Classes = { "mode-indicator-label" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(modeLabel, 1);
        var modeButton = new Button
        {
            Classes = { "mode-indicator" },
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("14,*"),
                ColumnSpacing = 6,
                Children = { modeIcon, modeClose, modeLabel },
            },
        };
        modeButton.Click += (_, _) => ResetComposerMode();

        var leftChoices = new WrapPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { plusButton, permissionChip, modeButton },
        };

        var modelLabel = new TextBlock
        {
            MaxWidth = 130,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var reasoningLabel = new TextBlock
        {
            MaxWidth = 76,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        reasoningLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        var speedIcon = HubActionIcon.Create("Hub.Icon.Speed", size: 11, strokeThickness: 1.2, strokeKey: null);
        speedIcon.VerticalAlignment = VerticalAlignment.Center;
        var speedLabel = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var speedBadge = new StackPanel
        {
            Classes = { "speed-badge" },
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Children = { speedIcon, speedLabel },
        };
        var alertDot = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        alertDot.Bind(Avalonia.Controls.Shapes.Ellipse.FillProperty, new DynamicResourceExtension("Hub.AlertDot"));
        var poolIcon = HubActionIcon.Create("Hub.Icon.ProviderPool", size: 12, strokeThickness: 1.2, strokeKey: "Hub.Link");
        poolIcon.VerticalAlignment = VerticalAlignment.Center;
        poolIcon.IsVisible = false;
        var modelPicker = new Button
        {
            Classes = { "chip", "model-picker" },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { alertDot, poolIcon, modelLabel, reasoningLabel, speedBadge, BuildChipCaret() },
            },
        };
        modelPicker.Click += (_, _) => ShowModelSettings(modelPicker);

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Children = { modelPicker, cancelButton, confirmButton },
        };
        Grid.SetColumn(rightActions, 1);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 0),
            Children = { leftChoices, rightActions },
        };

        var strip = new ComposerChoiceStrip(
            permissionChip,
            permissionIcon,
            permissionLabel,
            modeButton,
            modeIcon,
            modeLabel,
            modelPicker,
            alertDot,
            poolIcon,
            modelLabel,
            reasoningLabel,
            speedBadge,
            speedLabel);
        return (toolbar, strip);
    }

    private static int CountSubsequentUserTurns(Conversation conversation, int index)
    {
        var count = 0;
        for (var i = index + 1; i < conversation.Messages.Count; i++)
        {
            if (conversation.Messages[i].Role == ChatRoles.User) count++;
        }
        return count;
    }

    private static Avalonia.Controls.Shapes.Path BuildChipCaret() => new()
    {
        Classes = { "dropdown-caret", "chip-caret" },
    };

    private static Button BuildInlineCancelButton(Action onClick)
    {
        var glyph = HubActionIcon.Create("Hub.Icon.Close", size: 10, strokeThickness: 1.7, strokeKey: null);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var button = new Button
        {
            Content = glyph,
            Tag = "Cancel",
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "inline-edit-action", "inline-edit-cancel" },
        };
        ToolTip.SetTip(button, HubStrings.Get("Cancel"));
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Button BuildInlineConfirmButton(bool dropsSubsequent)
    {
        // Hub.Icon.MenuTick spans 16x11 (not square); matching its aspect ratio keeps Stretch="Uniform"
        // from leaving vertical slack at the bottom of the box.
        var glyph = HubActionIcon.Create("Hub.Icon.MenuTick", size: 12, strokeThickness: 1.9, strokeKey: null, height: 8.25);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.Classes.Add("send-arrow");
        var button = new Button
        {
            Content = glyph,
            Tag = "ConfirmEdit",
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "send", "inline-edit-action", "inline-edit-confirm" },
        };
        ToolTip.SetTip(button, HubStrings.Get(dropsSubsequent ? "ConfirmEditDropsAfter" : "ConfirmEdit"));
        return button;
    }

    private Border? BuildReplyQuoteControl(string conversationId, ChatTurn turn)
    {
        if (turn.ReplyToId is not { Length: > 0 } replyId
            || _chat.ActiveConversation is not { } activeConversation
            || activeConversation.Id != conversationId
            || activeConversation.Messages.FirstOrDefault(candidate => candidate.Id == replyId) is not { } cited)
            return null;

        var speaker = cited.Role == ChatRoles.User ? HubStrings.Get("ReplyUser") : HubStrings.Get("ReplyAssistant");
        return new Border
        {
            Classes = { "reply-quote" },
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Classes = { "reply-speaker" }, Text = speaker },
                    new TextBlock { Text = cited.Text, TextWrapping = TextWrapping.Wrap, MaxHeight = 54 },
                },
            },
        };
    }

    private TextBlock? BuildPeerOriginControl(ChatTurn turn)
    {
        if (turn.InjectedFrom is not { Length: > 0 } peer) return null;
        var name = _chat.SessionTitleFor(peer);
        var origin = new TextBlock
        {
            Classes = { "muted", "peer-origin" },
            Text = name is { Length: > 0 } titled
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("ChatPeerOriginFormat"), titled)
                : HubStrings.Get("ChatPeerOriginGone"),
        };
        ToolTip.SetTip(origin, peer);
        return origin;
    }
}
