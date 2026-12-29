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
    private string _selectedMode = ChatModes.Agent;
    private ChatWorkspace.ChatModelOption[] _modelOptions = [];
    private ChatWorkspace.ChatModelOption? _selectedModel;
    private ChatWorkspace.ChatModelOption? _firstVisibleModel;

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
        EditorBackButton.Click += (_, _) => ShowOverview();
        EditorCancelButton.Click += (_, _) => ShowOverview();
        EditorSaveButton.Click += (_, _) => SaveEditor();
        ModeAskButton.Click += (_, _) => SelectMode(ChatModes.Ask);
        ModePlanButton.Click += (_, _) => SelectMode(ChatModes.Plan);
        ModeAgentButton.Click += (_, _) => SelectMode(ChatModes.Agent);
        PresetBuilderButton.Click += (_, _) => ApplyPreset("ChatPresetBuilder", ChatModes.Agent);
        PresetReviewerButton.Click += (_, _) => ApplyPreset("ChatPresetReviewer", ChatModes.Plan);
        PresetPlannerButton.Click += (_, _) => ApplyPreset("ChatPresetPlanner", ChatModes.Plan);
        ModelSearchBox.TextChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            var empty = string.IsNullOrWhiteSpace(ModelSearchBox.Text);
            RenderModelList(scrollSelectedIntoView: empty);
            if (!empty) ModelListScroll.Offset = Vector.Zero;
        };
        ModelSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _firstVisibleModel is { } first)
            {
                SelectModel(first);
                e.Handled = true;
            }
        };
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
        if (ModelSearchBox.IsFocused && !string.IsNullOrEmpty(ModelSearchBox.Text))
        {
            ModelSearchBox.Text = "";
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

        var providerName = _chat?.AvailableChatModels
            .FirstOrDefault(m => m.Provider.Id == member.ProviderId)?.Provider.Name ?? member.ProviderId;
        var tip = $"{member.DisplayName}\n{providerName} · {member.ModelName} · {member.Mode}"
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
        _modelOptions = _chat.AvailableChatModels.ToArray();

        var selectedIndex = member is not null
            ? Array.FindIndex(_modelOptions, m => m.Provider.Id == member.ProviderId
                && string.Equals(m.ModelName, member.ModelName, StringComparison.OrdinalIgnoreCase))
            : Array.FindIndex(_modelOptions, m => _chat.ActiveConversation is not { } c
                || m.Provider.Id != c.ProviderId
                || !string.Equals(m.ModelName, c.ModelName, StringComparison.OrdinalIgnoreCase));
        _selectedModel = selectedIndex >= 0 ? _modelOptions[selectedIndex] : _modelOptions.FirstOrDefault();

        EditorHeading.Text = Get(member is null ? "ChatMemberAddTitle" : "ChatMemberEditTitle");
        NicknameBox.Text = member?.DisplayName ?? "";
        NicknameBox.PlaceholderText = _selectedModel is { } chosen
            ? GroupChatRules.ShortModelLabel(chosen.ModelName) : Get("ChatMemberNickname");
        SelectMode(member?.Mode ?? _chat.ActiveConversation?.Mode ?? ChatModes.Agent);
        RoleBox.Text = member?.RolePrompt ?? "";
        DefaultMemberCheck.IsVisible = member is not null && _chat.ActiveConversation?.IsGroup == true;
        DefaultMemberCheck.IsChecked = member is not null
            && string.Equals(_chat.ActiveConversation?.DefaultMemberId, member.Id, StringComparison.Ordinal);
        var hasModels = _modelOptions.Length > 0;
        ModelSearchBox.IsVisible = hasModels;
        ModelSearchDivider.IsVisible = hasModels;
        _suppressEvents = true;
        try
        {
            ModelSearchBox.Text = "";
        }
        finally { _suppressEvents = false; }

        ShowEditorError(hasModels ? null : Get("NoAvailableChatModels"));
        EditorSaveButton.IsEnabled = hasModels;
        OverviewPanel.IsVisible = false;
        EditorPanel.IsVisible = true;
        DrawerScroll.Offset = Vector.Zero;
        RenderModelList(scrollSelectedIntoView: true);
        if (member is null && hasModels)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (EditorPanel.IsVisible) ModelSearchBox.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private void SelectMode(string mode)
    {
        _selectedMode = ChatSessionCoordinator.NormalizeMode(mode);
        ModeAskButton.Classes.Set("selected", _selectedMode == ChatModes.Ask);
        ModePlanButton.Classes.Set("selected", _selectedMode == ChatModes.Plan);
        ModeAgentButton.Classes.Set("selected", _selectedMode == ChatModes.Agent);
    }

    private void ApplyPreset(string key, string mode)
    {
        SelectMode(mode);
        if (string.IsNullOrWhiteSpace(NicknameBox.Text)) NicknameBox.Text = Get(key);
        RoleBox.Text = Get(key + "Prompt");
    }

    private void SelectModel(ChatWorkspace.ChatModelOption option)
    {
        _selectedModel = option;
        NicknameBox.PlaceholderText = GroupChatRules.ShortModelLabel(option.ModelName);
        RenderModelList();
    }

    private static bool MatchesModelQuery(ChatWorkspace.ChatModelOption option, string query)
    {
        if (query.Length == 0) return true;
        foreach (var token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!option.ModelName.Contains(token, StringComparison.OrdinalIgnoreCase)
                && !option.Provider.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private void RenderModelList(bool scrollSelectedIntoView = false)
    {
        ModelList.Children.Clear();
        _firstVisibleModel = null;
        var query = (ModelSearchBox.Text ?? "").Trim();
        Button? selectedButton = null;
        foreach (var option in _modelOptions)
        {
            if (!MatchesModelQuery(option, query)) continue;
            _firstVisibleModel ??= option;
            var isSelected = _selectedModel is not null
                && _selectedModel.Provider.Id == option.Provider.Id
                && string.Equals(_selectedModel.ModelName, option.ModelName, StringComparison.OrdinalIgnoreCase);
            var modelLabel = new TextBlock
            {
                Text = option.ModelName, FontSize = 12,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            };
            modelLabel.Bind(TextBlock.ForegroundProperty,
                new DynamicResourceExtension(isSelected ? "Hub.TextPrimary" : "Hub.TextSecondary"));
            var providerLabel = new TextBlock
            {
                Text = option.Provider.Name, FontSize = 11, MaxWidth = 88,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            };
            providerLabel.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
            Grid.SetColumn(providerLabel, 1);

            var button = new Button
            {
                Classes = { "details-model-row" },
                Content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, Children = { modelLabel, providerLabel } },
            };
            if (isSelected)
            {
                button.Classes.Add("selected");
                selectedButton = button;
            }
            var captured = option;
            button.Click += (_, _) => SelectModel(captured);
            ModelList.Children.Add(button);
        }

        if (ModelList.Children.Count == 0 && query.Length > 0)
        {
            var clearBtn = new Button
            {
                Content = Get("ModelPickerClearSearch"),
                Classes = { "quiet", "compact" },
                HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(10, 4),
            };
            clearBtn.Click += (_, _) =>
            {
                ModelSearchBox.Text = "";
                ModelSearchBox.Focus();
            };
            ModelList.Children.Add(new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 18, 0, 18),
                Children =
                {
                    new TextBlock
                    {
                        Text = Get("ModelPickerEmptySearch"),
                        Classes = { "muted" },
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    clearBtn,
                },
            });
        }

        if (scrollSelectedIntoView && selectedButton is not null)
        {
            var target = selectedButton;
            Dispatcher.UIThread.Post(() =>
            {
                if (!EditorPanel.IsVisible || !ModelList.Children.Contains(target)) return;
                ModelListScroll.UpdateLayout();
                if (target.TranslatePoint(new Point(0, 0), ModelList) is not { } pos) return;
                var maxOffset = Math.Max(0, ModelListScroll.Extent.Height - ModelListScroll.Viewport.Height);
                var targetY = pos.Y - (ModelListScroll.Viewport.Height - target.Bounds.Height) / 2;
                ModelListScroll.Offset = new Vector(0, Math.Clamp(targetY, 0, maxOffset));
            }, DispatcherPriority.Loaded);
        }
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
        var existing = _editingMemberId is null ? null : conv?.Members?.FirstOrDefault(m => m.Id == _editingMemberId);
        ChatMember? saved;
        IsSavingMember = true;
        try
        {
            saved = _chat.SaveConversationMember(conv?.Id, _editingMemberId, choice, nickname, _selectedMode,
                existing?.ReasoningEffort ?? ChatReasoningEfforts.Default, RoleBox.Text,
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
