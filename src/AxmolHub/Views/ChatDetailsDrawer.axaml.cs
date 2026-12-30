using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AxmolHub.Core;
using static AxmolHub.HubStrings;
using Path = Avalonia.Controls.Shapes.Path;

namespace AxmolHub;

/// <summary>
/// WeChat-inspired right-edge slide-out drawer for viewing and editing participants and settings of a normal
/// task session. Adding a second member upgrades the session to a group chat in place; removing down to
/// one member returns it to an ordinary 1-on-1 session.
/// </summary>
public partial class ChatDetailsDrawer : UserControl
{
    private static readonly (Color Background, Color Foreground)[] AvatarPalette =
    [
        (Color.Parse("#2B5B84"), Color.Parse("#EAF4FF")),
        (Color.Parse("#2D6A4F"), Color.Parse("#E6FAF0")),
        (Color.Parse("#7B4B94"), Color.Parse("#F5EAFF")),
        (Color.Parse("#9A5B25"), Color.Parse("#FFF2E2")),
        (Color.Parse("#2A6F77"), Color.Parse("#E4FAFC")),
        (Color.Parse("#8B3A4C"), Color.Parse("#FFEBF0")),
    ];

    private ChatWorkspace? _chat;
    private bool _removeMode;
    private bool _suppressEvents;
    private string? _editingMemberId;
    private string? _boundConversationId;
    private string _selectedAccess = ChatMemberAccess.Write;
    private string _selectedReasoningEffort = ChatReasoningEfforts.Default;
    private ChatWorkspace.ChatModelOption? _selectedModel;

    internal bool IsSavingMember { get; private set; }

    public ChatDetailsDrawer()
    {
        InitializeComponent();
        TitleBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitTitle(); e.Handled = true; } };
        TitleBox.LostFocus += (_, _) => CommitTitle();
        AutoRelaySwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_suppressEvents && _chat?.ActiveConversation is { IsGroup: true } conv)
                _chat.SetGroupAutoRelay(conv.Id, AutoRelaySwitch.IsChecked == true);
        };
        GroupProviderPoolSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_suppressEvents && _chat?.ActiveConversation is { IsGroup: true } conv)
                _chat.SetProviderPoolEnabled(conv.Id, GroupProviderPoolSwitch.IsChecked == true);
        };
        EditorBackButton.Click += (_, _) => ShowOverview();
        EditorCancelButton.Click += (_, _) => ShowOverview();
        EditorSaveButton.Click += (_, _) => SaveEditor();
        AccessReadButton.Click += (_, _) => SelectAccess(ChatMemberAccess.Read);
        AccessWriteButton.Click += (_, _) => SelectAccess(ChatMemberAccess.Write);
        PresetBuilderButton.Click += (_, _) => ApplyPreset("ChatPresetBuilder", ChatMemberAccess.Write);
        PresetReviewerButton.Click += (_, _) => ApplyPreset("ChatPresetReviewer", ChatMemberAccess.Read);
        PresetPlannerButton.Click += (_, _) => ApplyPreset("ChatPresetPlanner", ChatMemberAccess.Read);
        MemberModelPicker.ModelSelected += SelectModel;
        MemberModelPicker.EscapePressed += ShowOverview;
    }

    internal void Bind(ChatWorkspace chat) => _chat = chat;

    internal void RefreshAndShowOverview()
    {
        _removeMode = false;
        _editingMemberId = null;
        ShowOverview();
    }

    internal bool HandleEscape()
    {
        if (!EditorPanel.IsVisible) return false;
        if (MemberModelPicker.IsSearchFocused && !string.IsNullOrEmpty(MemberModelPicker.SearchText))
        {
            MemberModelPicker.ClearSearch(focus: true);
            return true;
        }
        ShowOverview();
        return true;
    }

    internal void CommitPendingEdits() => CommitTitle();

    private void ShowOverview()
    {
        EditorPanel.IsVisible = false;
        OverviewPanel.IsVisible = true;
        DrawerScroll.Offset = Vector.Zero;
        RebuildOverview();
    }

    private static Button BuildTile(Control visual, string label, string? tooltip = null, Action? onClick = null)
    {
        var tile = new Button
        {
            Classes = { "member-tile" },
            Content = new StackPanel
            {
                Spacing = 5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { visual, new TextBlock { Text = label, Classes = { "member-tile-name" } } },
            },
        };
        if (tooltip is not null) ToolTip.SetTip(tile, tooltip);
        if (onClick is not null) tile.Click += (_, _) => onClick();
        return tile;
    }

    private void RebuildOverview()
    {
        MemberGrid.Children.Clear();
        if (_chat is null) return;

        var conv = _chat.ActiveConversation;
        var isGroup = conv?.IsGroup == true;
        var archived = conv?.Archived == true;

        if (isGroup && conv is not null)
        {
            foreach (var member in conv.Members!)
                MemberGrid.Children.Add(BuildMemberTile(member,
                    string.Equals(member.Id, conv.DefaultMemberId, StringComparison.Ordinal), archived));
        }
        else
        {
            var current = conv is not null
                ? (_chat.AvailableChatModels.FirstOrDefault(m =>
                    m.Provider.Id == conv.ProviderId && m.ModelName == conv.ModelName) ?? _chat.SelectedChatModel)
                : _chat.SelectedChatModel;
            var label = current is not null ? GroupChatRules.ShortModelLabel(current.ModelName) : Get("Assistant");
            var tip = current is not null ? $"{current.Provider.Name} · {current.ModelName}" : label;
            MemberGrid.Children.Add(BuildTile(BuildAvatarBadge(label, size: 44, cornerRadius: 10), label, tip));
        }

        if (!archived)
        {
            if ((isGroup ? conv!.Members!.Count : 1) < GroupChatRules.MaxMembers)
                MemberGrid.Children.Add(BuildDashedActionTile(isRemove: false, () => OpenEditor(null)));
            if (isGroup)
                MemberGrid.Children.Add(BuildDashedActionTile(isRemove: true, () => { _removeMode = !_removeMode; RebuildOverview(); }));
        }

        _suppressEvents = true;
        try
        {
            TitleSectionLabel.Text = Get(isGroup ? "ChatGroupName" : "ChatSessionName");
            _boundConversationId = conv?.Id;
            TitleBox.Text = conv?.Title ?? "";
            TitleBox.IsEnabled = conv is not null && !archived;
            GroupOptionsPanel.IsVisible = isGroup;
            AutoRelaySwitch.IsChecked = conv?.GroupAutoRelay ?? true;
            AutoRelaySwitch.IsEnabled = !archived;
            GroupProviderPoolSwitch.IsChecked = conv is not null && _chat.IsProviderPoolEnabledFor(conv.Id);
            GroupProviderPoolSwitch.IsEnabled = !archived;
        }
        finally { _suppressEvents = false; }
    }

    private Button BuildMemberTile(ChatMember member, bool isDefault, bool archived)
    {
        var avatar = BuildAvatarBadge(member.DisplayName, size: 44, cornerRadius: 10);
        if (isDefault && !_removeMode)
        {
            avatar.BorderThickness = new Thickness(1.5);
            avatar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.AccentBorder"));
        }
        var host = new Grid { Width = 44, Height = 44, Children = { avatar } };
        if (_removeMode && !archived)
        {
            var badge = new Border
            {
                Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -3, -3, 0),
                Child = new TextBlock
                {
                    Text = "−", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            badge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.DangerText"));
            host.Children.Add(badge);
        }

        var modelChoice = _chat?.FindChatModel(member.ProviderId, member.ModelName);
        var providerName = modelChoice?.Provider.Name ?? member.ProviderId;
        var effortSuffix = ChatPanel.ResolveMemberEffortLabel(modelChoice, member.ReasoningEffort) is { } effort
            ? $" · {effort}"
            : "";
        var accessLabel = ChatPanel.MemberAccessLabel(member.Access);
        var tip = $"{member.DisplayName}\n{providerName} · {member.ModelName}{effortSuffix} · {accessLabel}"
            + (isDefault ? $" ({Get("ChatMemberDefaultTag")})" : "")
            + (string.IsNullOrWhiteSpace(member.RolePrompt) ? "" : "\n" + member.RolePrompt);

        return BuildTile(host, member.DisplayName, tip, () =>
        {
            if (archived || _chat?.ActiveConversation is not { } conv) return;
            if (_removeMode)
            {
                _chat.RemoveConversationMember(conv.Id, member.Id);
                if (_chat.ActiveConversation?.IsGroup != true) _removeMode = false;
                RebuildOverview();
            }
            else OpenEditor(member);
        });
    }

    private Button BuildDashedActionTile(bool isRemove, Action onClick)
    {
        var dashRect = new Rectangle
        {
            Width = 44, Height = 44, RadiusX = 10, RadiusY = 10,
            Fill = Brushes.Transparent, StrokeThickness = 1.2,
            StrokeDashArray = new AvaloniaList<double> { 3, 2.5 },
        };
        dashRect.Bind(Shape.StrokeProperty, new DynamicResourceExtension("Hub.BorderStrong"));
        var glyph = new Path
        {
            Width = 14, Height = 14, Stretch = Stretch.None,
            Data = Geometry.Parse(isRemove ? "M1.5 7H12.5" : "M7 1.5V12.5 M1.5 7H12.5"),
            Fill = Brushes.Transparent, StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.Bind(Shape.StrokeProperty, new DynamicResourceExtension("Hub.TextSecondary"));

        var tile = BuildTile(new Grid { Width = 44, Height = 44, Children = { dashRect, glyph } },
            Get(isRemove ? "ChatMemberRemove" : "ChatMemberAdd"), onClick: onClick);
        if (isRemove && _removeMode) tile.Classes.Add("active-toggle");
        return tile;
    }

    private void OpenEditor(ChatMember? member)
    {
        if (_chat is null) return;
        _removeMode = false;
        _editingMemberId = member?.Id;
        var models = _chat.AvailableChatModels;

        _selectedModel = (member is not null
            ? models.FirstOrDefault(m => m.Provider.Id == member.ProviderId
                && string.Equals(m.ModelName, member.ModelName, StringComparison.OrdinalIgnoreCase))
            : models.FirstOrDefault(m => _chat.ActiveConversation is not { } c
                || m.Provider.Id != c.ProviderId
                || !string.Equals(m.ModelName, c.ModelName, StringComparison.OrdinalIgnoreCase)))
            ?? models.FirstOrDefault();

        EditorHeading.Text = Get(member is null ? "ChatMemberAddTitle" : "ChatMemberEditTitle");
        NicknameBox.Text = member?.DisplayName ?? "";
        NicknameBox.PlaceholderText = _selectedModel is { } chosen
            ? GroupChatRules.ShortModelLabel(chosen.ModelName) : Get("ChatMemberNickname");
        SelectAccess(member?.Access ?? ChatMemberAccess.Write);
        _selectedReasoningEffort = member?.ReasoningEffort ?? ChatReasoningEfforts.Default;
        RoleBox.Text = member?.RolePrompt ?? "";
        DefaultMemberCheck.IsVisible = member is not null && _chat.ActiveConversation?.IsGroup == true;
        DefaultMemberCheck.IsChecked = member is not null
            && string.Equals(_chat.ActiveConversation?.DefaultMemberId, member.Id, StringComparison.Ordinal);
        var hasModels = models.Count > 0;
        MemberModelPicker.IsVisible = hasModels;
        MemberModelPicker.SearchText = "";

        ShowEditorError(hasModels ? null : Get("NoAvailableChatModels"));
        EditorSaveButton.IsEnabled = hasModels;
        OverviewPanel.IsVisible = false;
        EditorPanel.IsVisible = true;
        DrawerScroll.Offset = Vector.Zero;
        RefreshReasoningEffortControl();
        RefreshMemberModelPicker(scrollSelectedIntoView: true);
        if (member is null && hasModels) MemberModelPicker.FocusSearch();
    }

    private void SelectAccess(string access)
    {
        _selectedAccess = ChatMemberAccess.Normalize(access);
        AccessReadButton.Classes.Set("selected", _selectedAccess == ChatMemberAccess.Read);
        AccessWriteButton.Classes.Set("selected", _selectedAccess == ChatMemberAccess.Write);
    }

    private void ApplyPreset(string key, string access)
    {
        SelectAccess(access);
        if (string.IsNullOrWhiteSpace(NicknameBox.Text)) NicknameBox.Text = Get(key);
        RoleBox.Text = Get(key + "Prompt");
    }

    private void SelectModel(ChatWorkspace.ChatModelOption option)
    {
        _selectedModel = option;
        NicknameBox.PlaceholderText = GroupChatRules.ShortModelLabel(option.ModelName);
        RefreshReasoningEffortControl();
        RefreshMemberModelPicker();
    }

    private void RefreshReasoningEffortControl()
    {
        ReasoningEffortGrid.Children.Clear();
        ReasoningEffortGrid.ColumnDefinitions.Clear();
        if (_selectedModel is not { } chosen)
        {
            _selectedReasoningEffort = ChatReasoningEfforts.Default;
            ReasoningEffortSection.IsVisible = false;
            return;
        }

        var efforts = ModelCatalog.SelectableReasoningEfforts(chosen.Provider, chosen.ModelName);
        if (efforts.Count == 0)
        {
            _selectedReasoningEffort = ChatReasoningEfforts.Default;
            ReasoningEffortSection.IsVisible = false;
            return;
        }

        _selectedReasoningEffort = ModelCatalog.ResolveReasoningEffort(chosen.Provider, chosen.ModelName, _selectedReasoningEffort);

        for (var i = 0; i < efforts.Count; i++)
        {
            ReasoningEffortGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var effort = efforts[i];
            var segment = new Button
            {
                Classes = { "details-segment" },
                Content = ChatPanel.ReasoningSegmentLabel(effort),
                Tag = effort,
            };
            ToolTip.SetTip(segment, ChatPanel.ReasoningEffortLabel(effort));
            segment.Click += (_, _) =>
            {
                _selectedReasoningEffort = effort;
                UpdateReasoningEffortSelection();
            };
            Grid.SetColumn(segment, i);
            ReasoningEffortGrid.Children.Add(segment);
        }
        UpdateReasoningEffortSelection();
        ReasoningEffortSection.IsVisible = true;
    }

    private void UpdateReasoningEffortSelection()
    {
        foreach (var child in ReasoningEffortGrid.Children)
        {
            if (child is Button { Tag: string effort } button)
                button.Classes.Set("selected", string.Equals(effort, _selectedReasoningEffort, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RefreshMemberModelPicker(bool scrollSelectedIntoView = false)
    {
        if (_chat is null) return;
        var conv = _chat.ActiveConversation;
        var poolEnabled = conv is not null ? _chat.IsProviderPoolEnabledFor(conv.Id) : _chat.ActiveProviderPoolEnabled;
        MemberModelPicker.Refresh(_chat, _selectedModel, poolEnabled, scrollSelectedIntoView);
    }

    private void ShowEditorError(string? text)
    {
        EditorError.Text = text ?? "";
        EditorError.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void SaveEditor()
    {
        if (_chat is null || _selectedModel is not { } choice) { ShowEditorError(Get("NoAvailableChatModels")); return; }
        var nickname = NicknameBox.Text?.Trim() ?? "";
        if (nickname.Length > 0 && !GroupChatRules.ValidName(nickname)) { ShowEditorError(Get("ChatMemberNameInvalid")); return; }
        var conv = _chat.ActiveConversation;
        ChatMember? saved;
        IsSavingMember = true;
        try
        {
            saved = _chat.SaveConversationMember(conv?.Id, _editingMemberId, choice, nickname, _selectedAccess,
                _selectedReasoningEffort, RoleBox.Text,
                setDefault: _editingMemberId is not null && DefaultMemberCheck.IsChecked == true);
        }
        finally { IsSavingMember = false; }
        if (saved is null) { ShowEditorError(Get("ChatMemberSaveFailed")); return; }
        ShowOverview();
    }

    private void CommitTitle()
    {
        if (_suppressEvents || _chat?.ActiveConversation is not { Archived: false } conv
            || !string.Equals(conv.Id, _boundConversationId, StringComparison.Ordinal))
        {
            return;
        }
        var next = (TitleBox.Text ?? "").Trim();
        if (next.Length > 0 && !string.Equals(next, conv.Title, StringComparison.Ordinal))
            _chat.RenameConversation(conv.Id, next);
    }

    /// <summary>Shared compact monogram avatar used across the drawer, transcript speaker headers and @ popup.</summary>
    internal static Border BuildAvatarBadge(string name, double size = 20, double cornerRadius = 6)
    {
        var (bg, fg) = PaletteFor(name);
        var initials = MonogramFor(name);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(cornerRadius),
            Background = new SolidColorBrush(bg), ClipToBounds = true,
            Child = new TextBlock
            {
                Text = initials, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(fg),
                FontSize = Math.Max(9.5, Math.Round(size * (initials.Length > 1 ? 0.36 : 0.44), 1)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private static (Color Background, Color Foreground) PaletteFor(string name)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var ch in name.ToUpperInvariant()) hash = (hash ^ ch) * 16777619u;
            return AvatarPalette[hash % (uint)AvatarPalette.Length];
        }
    }

    private static string MonogramFor(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "AI";
        if (trimmed[0] > 0x7F) return trimmed[..1];
        var parts = trimmed.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
        return trimmed.Length >= 2
            ? string.Concat(char.ToUpperInvariant(trimmed[0]), char.ToLowerInvariant(trimmed[1]))
            : char.ToUpperInvariant(trimmed[0]).ToString();
    }
}
