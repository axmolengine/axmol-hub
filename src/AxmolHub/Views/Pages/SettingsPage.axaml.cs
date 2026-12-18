using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
// GetLogicalDescendants (not GetVisualDescendants) on purpose: the model section is read for a group that may
// not be attached to a visual root yet, and the visual walk returns an empty collection in that case — which
// turns "the check found nothing" into "the check passed".
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The settings page (WPF's <c>SettingsPage</c>).
///
/// Beyond "porting the settings over", it also carries a verification duty: **does localization
/// actually take effect**. Switching language requires reloading the resource dictionary in place
/// and updating **already-existing controls**' text — this can't be judged by reading code (whether
/// Avalonia's <c>DynamicResource</c> re-resolves when the resource dictionary changes can only be
/// verified empirically), so <c>--verify-shell</c> really switches the language once and reads back
/// the controls' text.
///
/// Switching the data root is handled by the shell (<see cref="MainWindow.SwitchDataRootAsync"/>): it
/// only rebuilds the workspace and pages, **not the window** — so this doesn't depend on the shell
/// shape. The page here only "asks the user for a directory".
/// </summary>
public partial class SettingsPage : UserControl
{
    private readonly HubWorkspace _workspace;
    private readonly PreferencesStore _preferencesStore;
    private readonly HubPreferences _preferences;
    private readonly ChatWorkspace _chat;
    private readonly Action<string> _openFolder;

    /// <summary>After a language change the shell must recompute its own **imperative** copy (title, bottom-left version line).</summary>
    private readonly Action _languageChanged;

    /// <summary>Asks the shell to switch the data root. Returns whether it actually switched.</summary>
    private readonly Func<string, bool, Task<bool>> _switchDataRoot;

    /// <summary>Asks the shell to switch the theme (persist → apply → revert on failure). Returns null on
    /// success, the error message on failure. The shell owns the sequence: the bottom menu's appearance
    /// items drive the same path, so the picker must not grow a second copy of it.</summary>
    private readonly Func<string, string?> _applyTheme;

    /// <summary>Asks the shell to dismiss the settings overlay and open a conversation in the assistant view.</summary>
    private readonly Action<string>? _openConversation;

    /// <summary>Suppresses <c>SelectionChanged</c> during initialization: the WPF version likewise had a <c>preferencesReady</c> gate.</summary>
    private bool _ready;

    /// <summary>Keeps workspace notifications from rebuilding the editor picker during its own selection event.</summary>
    private bool _savingEditorSelection;

    /// <summary>True while a manual check is running: it owns the status line, so
    /// <see cref="RenderUpdateState"/> must not clobber it. The download needs no such flag — its phase
    /// lives in <see cref="UpdateService"/> and <see cref="RenderUpdateState"/> reads it from there.</summary>
    private bool _checking;

    /// <summary>Whether this page is currently subscribed to <see cref="UpdateService.Changed"/>
    /// (hooked while on screen only).</summary>
    private bool _updateHooked;

    private readonly List<(ModelProvider Provider, Control Card)> _providerCards = [];

    // ── Provider draft state (v3) ──
    // A provider's edit view is a draft that lives *inside* its group, and an "add model" / "add custom
    // endpoint" draft is always the first child of its list. While any draft is open, ChatWorkspace.Changed
    // must not rebuild the groups — that would tear apart the very TextBox being typed in (the historical
    // inline-edit bug). The rebuild is deferred and applied when the draft closes.

    /// <summary>The id of the provider whose *provider* edit draft is open (the pencil beside its name),
    /// or <c>null</c> when none.</summary>
    private string? _editingProviderId;
    private readonly HashSet<string> _removingProviders = new(StringComparer.Ordinal);

    /// <summary>The id of the provider whose *model* draft (add row or context-window edit) is open, or
    /// <c>null</c> when none. Deliberately a second id rather than a reuse of
    /// <see cref="_editingProviderId"/>: a model draft is placed inside that provider's model list, and
    /// the group's header must stay the collapsed one — sharing the id replaced the header with the
    /// "Edit provider" form, so pressing a model's pencil showed two forms at once, both with a default
    /// Save button, both closed by one Cancel.</summary>
    private string? _modelDraftProviderId;

    /// <summary>Whether an "add custom endpoint" draft is open at the top of the provider list.</summary>
    private bool _addingProvider;
    private Task? _addProviderCommitTask;

    /// <summary>The name of the model being edited, or <c>null</c> for an add draft or no model draft.</summary>
    private string? _editingModelName;

    // Keep the live row across provider rebuilds so uncommitted token and reasoning inputs survive.
    private Control? _modelDraftRow;

    /// <summary>True while any draft is open, which suspends the group rebuild (see the note above).</summary>
    private bool DraftOpen => _editingProviderId is not null || _addingProvider || _modelDraftProviderId is not null;

    /// <summary>Set when a rebuild was skipped while a draft was open; applied when the draft closes.</summary>
    private bool _pendingReload;

    /// <summary>Catalog entry tooltips stay suppressed across provider-card rebuilds while the picker is open.</summary>
    private bool _modelCatalogOpen;

    private const string AcpCheckingState = "checking";
    private readonly Dictionary<string, CancellationToken> _probingAcpProviders = new(StringComparer.Ordinal);
    private CancellationTokenSource? _acpProbeCts;

    /// <summary>For the XAML loader and design-time preview (missing it raises AVLN3001).</summary>
    public SettingsPage()
    {
        _workspace = null!;
        _preferencesStore = null!;
        _preferences = new HubPreferences();
        _chat = null!;
        _openFolder = _ => { };
        _languageChanged = () => { };
        _switchDataRoot = (_, _) => Task.FromResult(false);
        _applyTheme = _ => null;

        InitializeComponent();
        PopulateLanguageItems();
    }

    public SettingsPage(
        HubWorkspace workspace,
        PreferencesStore preferencesStore,
        HubPreferences preferences,
        ChatWorkspace chat,
        Action<string> openFolder,
        Action languageChanged,
        Func<string, bool, Task<bool>> switchDataRoot,
        Func<string, string?> applyTheme,
        Action<string>? openConversation = null)
    {
        _workspace = workspace;
        _preferencesStore = preferencesStore;
        _preferences = preferences;
        _chat = chat;
        _openFolder = openFolder;
        _languageChanged = languageChanged;
        _switchDataRoot = switchDataRoot;
        _applyTheme = applyTheme;
        _openConversation = openConversation;

        InitializeComponent();
        PopulateLanguageItems();

        _workspace.Changed += Reload;

        LanguagePicker.SelectionChanged += (_, _) => OnLanguageChanged();
        ThemePicker.SelectionChanged += (_, _) => OnThemeChanged();
        DownloadSourcePicker.SelectionChanged += (_, _) => OnDownloadSourceChanged();
        ToolApprovalPicker.SelectionChanged += (_, _) => OnToolApprovalChanged();
        DefaultSpeedTierPicker.SelectionChanged += (_, _) => OnDefaultSpeedTierChanged();
        // The revoke-all button is the one escape from a grant the user cannot find the card for any more — the
        // session that made it may be long archived, while the trust it wrote is still answering for every session.
        RevokeAllTrustedToolsButton.Click += (_, _) => RevokeAllTrusted();
        RevokeAllTrustedCommandsButton.Click += (_, _) => RevokeAllTrustedCommands();
        RevokeAllTrustedComputerAppsButton.Click += (_, _) => RevokeAllTrustedComputerApps();
        UpdateChannelPicker.SelectionChanged += (_, _) => OnUpdateChannelChanged();
        CustomDownloadSourceBox.TextChanged += (_, _) => OnCustomDownloadSourceTextChanged();
        CustomDownloadSourceBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            ApplyCustomDownloadSource();
        };
        ApplyCustomDownloadSourceButton.Click += (_, _) => ApplyCustomDownloadSource();
        ChooseDataDirectoryButton.Click += async (_, _) => await ChooseDataDirectoryAsync();
        ChooseProjectDirectoryButton.Click += async (_, _) => await ChooseProjectDirectoryAsync();
        OpenDataFolderButton.Click += (_, _) => _openFolder(_workspace.Store.Root);
        BrowseEditorButton.Click += async (_, _) => await BrowseEditorAsync();
        DetectEditorButton.Click += (_, _) =>
        {
            _workspace.RefreshDetectedEditors();
            RenderEditors();
        };
        EditorPicker.SelectionChanged += (_, _) => OnEditorChanged();
        // One button, two jobs, decided by the phase the card is rendering (see RenderUpdateState): a check
        // while nothing is downloaded, and the restart once the bytes have landed — the same restart, through
        // the same armed gate, as the sidebar's update pill.
        CheckForUpdatesButton.Click += async (_, _) => await OnUpdateActionClickedAsync();
        AutoDownloadCheck.IsCheckedChanged += (_, _) => OnAutoDownloadChanged();
        SpawnCheck.IsCheckedChanged += (_, _) => OnSpawnChanged();
        SpawnLimitSlider.ValueChanged += (_, _) => OnSpawnLimitChanged();
        AskQuestionsCheck.IsCheckedChanged += (_, _) => OnAskQuestionsChanged();
        RequireNetworkApprovalCheck.IsCheckedChanged += (_, _) => OnRequireNetworkApprovalChanged();
        WebAllowedDomainsBox.LostFocus += (_, _) => OnWebAllowedDomainsChanged();
        WebAllowedDomainsBox.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            OnWebAllowedDomainsChanged();
            e.Handled = true;
        };
        WebFetchCheck.IsCheckedChanged += (_, _) => OnWebFetchChanged();
        WebSearchCheck.IsCheckedChanged += (_, _) => OnWebSearchChanged();
        WebSearchProviderPicker.SelectionChanged += (_, _) => OnWebSearchProviderChanged();
        SaveWebSearchApiKeyButton.Click += (_, _) => ApplyWebSearchApiKey(clear: false);
        ClearWebSearchApiKeyButton.Click += (_, _) => ApplyWebSearchApiKey(clear: true);
        WebSearchApiKeyBox.TextChanged += (_, _) => UpdateWebSearchApplyButton();
        WebSearchApiKeyBox.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter || !SaveWebSearchApiKeyButton.IsEnabled) return;
            ApplyWebSearchApiKey(clear: false);
            e.Handled = true;
        };
        ShowThinkingCheck.IsCheckedChanged += (_, _) => OnShowThinkingChanged();
        CommitSummaryPrefixesBox.LostFocus += (_, _) => OnCommitSummaryPrefixesChanged();
        GitHubPushSignOutButton.Click += (_, _) =>
        {
            var result = _chat.SignOutGitHubPush();
            if (TopLevel.GetTopLevel(this) is MainWindow window) window.ShowFeedback(result);
        };
        WireMacSystemPermissions();
        WireProviders();
        WireArchivedSessions();
        InitializeCategories();

        // The update card is a *view* of the shared UpdateService, so a check started elsewhere (the shell's
        // startup check) shows up here live. The download's **progress** is still not this page's to report —
        // that is the strip's queue slot, which measures it — but its **phase** is, because this card is where
        // the user pressed 「检查更新」: it says where the bytes are going, and it turns its own button into the
        // restart once they have landed. Hooked while the page is on screen only: a cached page that has been
        // navigated away shouldn't keep rendering.
        AttachedToVisualTree += (_, _) =>
        {
            HookUpdateService();
            HookMacSystemPermissions();
            StartAcpProbes();
            _chat.GitHubPushSignInChanged += RefreshGitHubPushSignIn;
            _chat.Changed += RebuildArchivedSessionsIfVisible;
            RefreshGitHubPushSignIn();
            RebuildArchivedSessionsIfVisible();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            FinalizeDownloadSourceDraft();
            OnWebAllowedDomainsChanged();
            _archivedScopeMenu?.Hide();
            _chat.GitHubPushSignInChanged -= RefreshGitHubPushSignIn;
            _chat.Changed -= RebuildArchivedSessionsIfVisible;
            UnhookUpdateService();
            UnhookMacSystemPermissions();
            CancelAcpProbes();
        };

        // DataRootNote's copy goes through XAML's {DynamicResource}; **don't** assign it imperatively here:
        // an imperative value won't change on language switch, and the self-check reads this control's text to judge whether localization works.
        Reload();
    }

    // ───────────────────────── The category rail ─────────────────────────

    /// <summary>The row the card opens on when nobody asked for a specific one.</summary>
    internal const string DefaultCategory = "appearance";

    /// <summary>Every category the rail can land on, in rail order. The shell holds the deep-link string, so
    /// this is the one list both sides agree on — a key that is not here is not a category.</summary>
    internal static readonly string[] CategoryKeys =
        ["appearance", "providers", "permission", "archived", "engine", "storage", "updates", "editors"];

    internal static bool IsCategory(string? key)
        => key is { Length: > 0 } && Array.IndexOf(CategoryKeys, key) >= 0;

    /// <summary>The rail's rows and the pane each one shows, paired in code rather than by naming convention:
    /// a row that opens nothing, or a pane nobody can reach, is exactly the mistake a convention hides.</summary>
    private (string Key, RadioButton Row, Control Pane)[] _categories = [];

    private string _selectedCategory = DefaultCategory;

    private void InitializeCategories()
    {
        _categories =
        [
            ("appearance", CatAppearance, PaneAppearance),
            ("providers", CatProviders, PaneProviders),
            ("permission", CatPermission, PanePermission),
            ("archived", CatArchived, PaneArchived),
            ("engine", CatEngine, PaneEngine),
            ("storage", CatStorage, PaneStorage),
            ("updates", CatUpdates, PaneUpdates),
            ("editors", CatEditors, PaneEditors),
        ];

        foreach (var (key, row, _) in _categories)
        {
            row.Click += (_, _) => SelectCategory(key);
        }

        SelectCategory(_selectedCategory);
    }

    /// <summary>Shows one group and hides the others. The rail's checked state is set here rather than left
    /// to the toggle: a raised <c>Click</c> does not flip a ToggleButton (measured, and the reason the shell's
    /// own checks drive rows through this method), and a row that reads checked while its pane is hidden is a
    /// worse answer than one that reads unchecked.</summary>
    internal void SelectCategory(string key)
    {
        if (!IsCategory(key))
        {
            key = DefaultCategory;
        }

        if (_selectedCategory == "engine" && key != "engine")
        {
            FinalizeDownloadSourceDraft();
        }
        if (_selectedCategory == "archived" && key != "archived")
        {
            _archivedScopeMenu?.Hide();
        }

        _selectedCategory = key;
        if (_categories.Length == 0)
        {
            // Constructed before the rail was paired — the constructor's own Reload lands here.
            return;
        }

        foreach (var (candidate, row, pane) in _categories)
        {
            var shown = candidate == key;
            row.IsChecked = shown;
            pane.IsVisible = shown;
        }
        DetailScroll.IsVisible = key != "archived";

        if (key == "permission")
        {
            RefreshMacSystemPermissions();
            RefreshGitHubPushSignIn();
        }
        else if (key == "providers")
        {
            StartAcpProbes();
        }
        else if (key == "archived")
        {
            RebuildArchivedSessions();
        }

        // Every group starts from its own top rather than inheriting a scrolled offset from the previous tab.
        DetailScroll.Offset = default;
        ArchivedScroll.Offset = default;
    }

    internal void FocusSelectedCategory(Control? fallback = null)
    {
        var row = _categories.FirstOrDefault(entry => entry.Key == _selectedCategory).Row;
        if (row is { Focusable: true, IsEffectivelyVisible: true })
        {
            row.Focus();
            return;
        }

        if (fallback is { Focusable: true, IsEffectivelyVisible: true })
        {
            fallback.Focus();
        }
    }

    internal void FocusSettingTarget(string? controlName, Control? fallback = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsEffectivelyVisible) return;
            if (!string.IsNullOrWhiteSpace(controlName))
            {
                var target = this.FindControl<Control>(controlName);
                if (target is { IsEffectivelyVisible: true })
                {
                    target.BringIntoView();
                    if (target.Focusable && target.IsEnabled)
                    {
                        target.Focus();
                        return;
                    }
                }
            }

            FocusSelectedCategory(fallback);
        }, DispatcherPriority.Loaded);
    }

    private void RefreshGitHubPushSignIn()
        => GitHubPushCredentialsGroup.IsVisible = _selectedCategory == "permission" && _chat.HasGitHubPushSignIn();

    /// <summary>Whether any picker in the card has its dropdown up. The shell's Escape handler asks, because a
    /// dropdown is its own top-level: the key belongs to the list the reader is looking at, not to the card
    /// behind it.</summary>
    internal bool HasOpenDropDown
        => _archivedScopeMenu?.IsOpen == true
           || this.GetLogicalDescendants().OfType<ComboBox>().Any(box => box.IsDropDownOpen);

    /// <summary>The currently selected language tag. Unknown/none fall back to the default language (same rule as <see cref="HubTexts.Normalize"/>).</summary>
    internal string SelectedLanguage
        => LanguagePicker.SelectedItem is ComboBoxItem { Tag: string tag } && HubTexts.IsSupported(tag)
            ? tag
            : HubTexts.DefaultLanguage;

    /// <summary>The currently selected theme. Unknown/none fall back to following the system (same rule as <see cref="HubTheme.Normalize"/>).</summary>
    internal string SelectedTheme
        => ThemePicker.SelectedItem is ComboBoxItem { Tag: string tag } && HubTheme.IsSupported(tag)
            ? HubTheme.Normalize(tag)
            : HubTheme.DefaultTheme;

    internal void Reload()
    {
        if (_workspace is null)
        {
            return;
        }

        _ready = false;
        try
        {
            // A language switch discards any open draft rather than transplanting half-typed input across a
            // locale boundary. Clearing the flags first lets ReloadProviders below rebuild from scratch.
            CloseDraft();

            LocalizeThemeItems();
            LocalizeDownloadSourceItems();
            LocalizeToolApprovalItems();
            LocalizeSpeedTierItems();
            LocalizeWebSearchProviderItems();
            // The ledger is rebuilt rather than re-bound, for the same reason the provider groups are: every row
            // carries the key its revoke button has to write back, and the empty line is a property of all three
            // lists together.
            RebuildTrustedGrants();
            LocalizeUpdateChannelItems();
            SelectLanguage(HubStrings.Language);
            SelectTheme(_preferences.Theme);
            SelectDownloadSource(_preferences.DownloadSource);
            SelectToolApproval(_preferences.ToolApprovalMode);
            SelectDefaultSpeedTier(_preferences.DefaultSpeedTier);
            SelectUpdateChannel(HubReleaseInfo.IsPrereleaseBuild ? UpdateChannels.Preview : _preferences.UpdateChannel);
            UpdateChannelPicker.IsEnabled = !HubReleaseInfo.IsPrereleaseBuild;
            CustomDownloadSourceBox.Text = _preferences.CustomDownloadSource ?? "";
            SetCustomDownloadSourceStatus(false, "");
            UpdateCustomDownloadSourceUi();
            DataLocation.Text = _workspace.Store.Root;
            DefaultProjectLocation.Text = _workspace.ProjectDirectory;

            var state = _workspace.State;
            var engine = state.Engines.FirstOrDefault(candidate => candidate.Path == state.DefaultEnginePath);
            DefaultEngine.Text = engine?.ToString() ?? HubStrings.Get("NoDefault");
            if (!_savingEditorSelection)
            {
                RenderEditors();
            }
            // The current-version line is read from the assembly; it is not localizable copy, so it
            // is safe to assign imperatively here and won't need a language-switch refresh.
            CurrentVersionLine.Text = HubStrings.Get("CurrentVersion") + "  v" +
                (typeof(SettingsPage).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
            // The auto-download switch mirrors the preference. Assigning it here doesn't re-save:
            // _ready is false for the whole reload (the same gate the dropdowns rely on). It is
            // disabled on a dev/portable copy, where there is nothing to auto-update.
            AutoDownloadCheck.IsChecked = _preferences.AutoDownloadUpdates;
            AutoDownloadCheck.IsEnabled = UpdateService.Instance.IsInstalled;
            SpawnCheck.IsChecked = _preferences.AllowSpawnedSessions;
            var spawnLimit = SpawnRules.ClampLimit(_preferences.MaxSpawnedSessionsPerRun);
            SpawnLimitSlider.Value = spawnLimit;
            SpawnLimitPanel.IsEnabled = _preferences.AllowSpawnedSessions;
            UpdateSpawnLimitLabel(spawnLimit);
            AskQuestionsCheck.IsChecked = _preferences.AllowAssistantQuestions;
            RequireNetworkApprovalCheck.IsChecked = _preferences.RequireNetworkApproval;
            WebAllowedDomainsPanel.IsEnabled = _preferences.RequireNetworkApproval;
            WebAllowedDomainsBox.Text = string.Join(", ", WebDomainAllowlist.Normalize(_preferences.WebAllowedDomains));
            WebFetchCheck.IsChecked = _preferences.AllowOutboundWebFetch;
            var webSearchEnabled = _preferences.AllowHostedWebSearch || _preferences.AllowDeepSeekWebApi;
            WebSearchCheck.IsChecked = webSearchEnabled;
            WebSearchConfigPanel.IsEnabled = webSearchEnabled;
            SelectWebSearchProvider(_preferences.WebSearchProvider);
            UpdateWebSearchProviderUi(clearStatus: true);
            ShowThinkingCheck.IsChecked = _preferences.ShowThinking;
            CommitSummaryPrefixesBox.Text = string.Join(", ", CommitSummary.NormalizePrefixes(_preferences.CommitSummaryPrefixes));
            // Re-render the update card from the last known check: this re-localizes the status line
            // on a language switch (it is written imperatively) and reflects a check the shell already
            // ran at startup (the update dot and this card share UpdateService.Last).
            RefreshMacSystemPermissions();
            RenderUpdateState();
            ReloadProviders();
            RebuildArchivedSessionsIfVisible();
        }
        finally
        {
            _ready = true;
        }
    }

    /// <summary>
    /// Selects an item by the tag the dropdown item itself declares. If not found, selects the first item — never leaves an empty "nothing selected" state.
    /// Verification code calls it directly — same idea as navigation using <c>NavSettings.IsChecked = true</c>:
    /// go through the real event path rather than bypassing the event to mutate internal state.
    /// </summary>
    internal void SelectLanguage(string language)
    {
        var index = 0;
        foreach (var item in LanguagePicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == HubTexts.Normalize(language))
            {
                LanguagePicker.SelectedIndex = index;
                return;
            }

            index++;
        }

        LanguagePicker.SelectedIndex = 0;
    }

    /// <summary>
    /// Writes the three download-source labels from the text table. Imperative for the same reason as
    /// <see cref="LocalizeThemeItems"/>: <c>DynamicResource</c> on a ComboBoxItem inside <c>Items</c>
    /// resolves empty, and <see cref="Reload"/> runs on every language switch.
    /// </summary>
    private void LocalizeDownloadSourceItems()
    {
        foreach (var item in DownloadSourcePicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } source && DownloadSources.IsKnown(tag))
            {
                source.Content = HubStrings.Get(DownloadSources.TextKey(tag));
            }
        }
    }

    /// <summary>The download-source tags declared in XAML, in order. Same contract as <see cref="DeclaredThemes"/>.</summary>
    internal string[] DeclaredDownloadSources
        => DownloadSourcePicker.Items.OfType<ComboBoxItem>().Select(item => item.Tag as string ?? "").ToArray();

    /// <summary>The selected download source; unknown tags fall back to the official host (same rule as <see cref="DownloadSources.Normalize"/>).</summary>
    internal string SelectedDownloadSource
        => DownloadSourcePicker.SelectedItem is ComboBoxItem { Tag: string tag } && DownloadSources.IsKnown(tag)
            ? DownloadSources.Normalize(tag)
            : DownloadSources.GitHubId;

    /// <summary>Selects a source by the tag the item declares; not found → the first (GitHub).</summary>
    internal void SelectDownloadSource(string source)
    {
        var index = 0;
        foreach (var item in DownloadSourcePicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == DownloadSources.Normalize(source))
            {
                DownloadSourcePicker.SelectedIndex = index;
                return;
            }

            index++;
        }

        DownloadSourcePicker.SelectedIndex = 0;
    }

    /// <summary>
    /// Handles download-source selection changes. Built-in sources persist immediately and hide the custom
    /// URL panel. Selecting <see cref="DownloadSources.CustomId"/> reveals the panel without modal popups or
    /// snapping back: if a valid custom URL is already present it activates immediately; otherwise persistence
    /// waits until the user enters a valid URL so an unusable custom source is never written to preferences.
    /// </summary>
    private void OnDownloadSourceChanged()
    {
        if (!_ready) return;

        var source = SelectedDownloadSource;
        SetCustomDownloadSourceStatus(false, "");

        if (source == DownloadSources.CustomId)
        {
            UpdateCustomDownloadSourceUi();
            var custom = CustomText;
            if (DownloadSources.Validate(source, custom) is null)
            {
                if (source != _preferences.DownloadSource || custom != (_preferences.CustomDownloadSource ?? ""))
                {
                    SaveDownloadSource(source, custom);
                }

                UpdateCustomDownloadSourceUi();
            }
            else
            {
                Dispatcher.UIThread.Post(() => CustomDownloadSourceBox.Focus());
            }

            return;
        }

        if (source != _preferences.DownloadSource)
        {
            SaveDownloadSource(source, _preferences.CustomDownloadSource);
        }

        // Discard any uncommitted custom draft when switching to a built-in source so re-selecting Custom
        // later restores the last saved URL instead of a half-edited string.
        _ready = false;
        CustomDownloadSourceBox.Text = _preferences.CustomDownloadSource ?? "";
        _ready = true;
        UpdateCustomDownloadSourceUi();
    }

    private void OnCustomDownloadSourceTextChanged()
    {
        if (!_ready) return;
        SetCustomDownloadSourceStatus(false, "");
        UpdateCustomDownloadSourceUi();
    }

    private void ApplyCustomDownloadSource()
    {
        if (!_ready || SelectedDownloadSource != DownloadSources.CustomId) return;

        var custom = CustomText;
        if (DownloadSources.Validate(DownloadSources.CustomId, custom) is { } problem)
        {
            SetCustomDownloadSourceStatus(true, HubStrings.Get(problem));
            return;
        }

        var changed = _preferences.DownloadSource != DownloadSources.CustomId
            || custom != (_preferences.CustomDownloadSource ?? "");
        if (changed)
        {
            SaveDownloadSource(DownloadSources.CustomId, custom);
        }

        if (CustomDownloadSourceBox.Text != custom)
        {
            _ready = false;
            CustomDownloadSourceBox.Text = custom;
            _ready = true;
        }

        UpdateCustomDownloadSourceUi();
        if (changed)
        {
            SetCustomDownloadSourceStatus(false, HubStrings.Get("CustomDownloadSourceSaved"));
        }
    }

    /// <summary>
    /// Reconciles an open custom-source draft when leaving the engine category or closing the settings card:
    /// a valid draft is saved so nothing the user typed is silently lost; an empty or invalid draft is dropped
    /// and the controls revert to the active persisted source.
    /// </summary>
    private void FinalizeDownloadSourceDraft()
    {
        if (_workspace is null || SelectedDownloadSource != DownloadSources.CustomId) return;

        var custom = CustomText;
        if (DownloadSources.Validate(DownloadSources.CustomId, custom) is null)
        {
            if (_preferences.DownloadSource != DownloadSources.CustomId
                || custom != (_preferences.CustomDownloadSource ?? ""))
            {
                SaveDownloadSource(DownloadSources.CustomId, custom);
            }
        }

        _ready = false;
        SelectDownloadSource(_preferences.DownloadSource);
        CustomDownloadSourceBox.Text = _preferences.CustomDownloadSource ?? "";
        _ready = true;
        SetCustomDownloadSourceStatus(false, "");
        UpdateCustomDownloadSourceUi();
    }

    private void UpdateCustomDownloadSourceUi()
    {
        var isCustom = SelectedDownloadSource == DownloadSources.CustomId;
        CustomDownloadSourcePanel.IsVisible = isCustom;
        var pending = isCustom && (_preferences.DownloadSource != DownloadSources.CustomId
            || CustomText != (_preferences.CustomDownloadSource ?? ""));
        ApplyCustomDownloadSourceButton.IsEnabled = pending;
        ApplyCustomDownloadSourceButton.Classes.Set("primary", pending);
    }

    private void SetCustomDownloadSourceStatus(bool error, string text)
    {
        CustomDownloadSourceStatus.Text = text;
        CustomDownloadSourceStatus.Classes.Set("muted", !error);
        CustomDownloadSourceStatus.Classes.Set("danger", error);
        CustomDownloadSourceStatus.IsVisible = text.Length > 0;
    }

    private void SaveDownloadSource(string source, string? custom)
    {
        var trimmed = (custom ?? "").Trim();
        _preferences.DownloadSource = source;
        _preferences.CustomDownloadSource = trimmed.Length == 0 ? null : trimmed;
        _preferencesStore.Save(_preferences);
    }

    private string CustomText => (CustomDownloadSourceBox.Text ?? "").Trim();

    /// <summary>
    /// Writes the three permission-mode labels, and each mode's own explanation as a tooltip on that item.
    /// Imperative for the same measured reason as <see cref="LocalizeThemeItems"/>: a ComboBoxItem inside
    /// <c>Items</c> is not attached to the logical tree until the dropdown opens, so <c>DynamicResource</c>
    /// resolves empty. Only <c>Content</c> and the item's tooltip are touched, so this cannot re-enter
    /// <see cref="OnToolApprovalChanged"/>.
    ///
    /// <para>The hints come from <see cref="ChatPanel.ToolApprovalModeHintKey"/> rather than from copy of its own:
    /// the composer's compact menu describes the same three tiers, and two spellings of "what auto-approve lets
    /// through" is how the page and the menu start disagreeing about the gate.</para>
    /// </summary>
    private void LocalizeToolApprovalItems()
    {
        foreach (var item in ToolApprovalPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } mode && IsToolApprovalMode(tag))
            {
                mode.Content = HubStrings.Get(ChatPanel.ToolApprovalModeKey(tag));
                ToolTip.SetTip(mode, HubStrings.Get(ChatPanel.ToolApprovalModeHintKey(tag)));
            }
        }
    }

    private static bool IsToolApprovalMode(string tag)
        => tag is ToolApprovalModes.Ask or ToolApprovalModes.Auto or ToolApprovalModes.Full;

    internal void SelectToolApproval(string mode)
    {
        var normalized = ToolApprovalModes.Normalize(mode);
        var index = 0;
        foreach (var item in ToolApprovalPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == normalized)
            {
                ToolApprovalPicker.SelectedIndex = index;
                return;
            }

            index++;
        }

        ToolApprovalPicker.SelectedIndex = 0;
    }

    private void LocalizeSpeedTierItems()
    {
        foreach (var item in DefaultSpeedTierPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } tierItem && ChatSpeedTiers.TryParse(tag, out var normalized))
            {
                var label = HubStrings.Get(ChatPanel.SpeedTierLabelKey(normalized));
                if (ChatPanel.SpeedTierCostBadgeKey(normalized) is { } badgeKey)
                    label += " · " + HubStrings.Get(badgeKey);
                tierItem.Content = label;
                ToolTip.SetTip(tierItem, HubStrings.Get(ChatPanel.SpeedTierHintKey(normalized)));
            }
        }
    }

    internal void SelectDefaultSpeedTier(string tier)
    {
        var normalized = ChatSpeedTiers.Normalize(tier);
        var index = 0;
        foreach (var item in DefaultSpeedTierPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == normalized)
            {
                DefaultSpeedTierPicker.SelectedIndex = index;
                return;
            }
            index++;
        }
        DefaultSpeedTierPicker.SelectedIndex = 0;
    }

    private void LocalizeUpdateChannelItems()
    {
        foreach (var item in UpdateChannelPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } channel && UpdateChannels.IsSupported(tag))
            {
                channel.Content = HubStrings.Get(tag == UpdateChannels.Preview
                    ? "UpdateChannelPreview"
                    : "UpdateChannelStable");
            }
        }
    }

    internal string SelectedUpdateChannel
        => UpdateChannelPicker.SelectedItem is ComboBoxItem { Tag: string tag } && UpdateChannels.IsSupported(tag)
            ? UpdateChannels.Normalize(tag)
            : UpdateChannels.DefaultChannel;

    internal void SelectUpdateChannel(string channel)
    {
        var normalized = UpdateChannels.Normalize(channel);
        var index = 0;
        foreach (var item in UpdateChannelPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == normalized)
            {
                UpdateChannelPicker.SelectedIndex = index;
                return;
            }

            index++;
        }

        UpdateChannelPicker.SelectedIndex = 0;
    }

    private void OnUpdateChannelChanged()
    {
        if (!_ready || HubReleaseInfo.IsPrereleaseBuild) return;

        var channel = SelectedUpdateChannel;
        if (channel == _preferences.UpdateChannel) return;

        _preferences.UpdateChannel = channel;
        _preferencesStore.Save(_preferences);
        UpdateService.Instance.UpdateChannel = channel;
    }

    private void OnToolApprovalChanged()
    {
        if (!_ready) return;

        // One owner for the write. The assistant already reads this setting, offers the same change on the
        // composer's own menu row, and records the move in the activity log; a second path here would be a second
        // meaning for "the default moved", and the one that skips the audit line is the one that leaves a mystery
        // in the log the next time a call asks — or stops asking — for a reason nobody can read back.
        _chat.SetDefaultApprovalMode(SelectedToolApprovalMode);
    }

    private void OnDefaultSpeedTierChanged()
    {
        if (!_ready) return;
        _chat.SetDefaultSpeedTier(SelectedDefaultSpeedTier);
    }

    /// <summary>
    /// The app-wide trust ledger: three lists, one heading and one line that speaks for all of them. Built in code
    /// because each row's revoke button has to carry the key it belongs to — the same reason
    /// <see cref="RebuildProviderGroups"/> is not a bound template.
    ///
    /// <para>One renderer for the three lists rather than one per list: "nothing is granted yet" is a property of the
    /// whole ledger, so a list that drew its own empty line could only speak for itself while the other two happened
    /// to be empty as well. It is also what lets a group leave the page entirely — a heading and a revoke-all button
    /// over no rows is a control that does nothing, and three of those read as three settings that failed to
    /// render.</para>
    ///
    /// <para>No per-row tier annotation: which card a grant came from is a fact about a session's sandbox, and this
    /// page has no session in front of it. What a grant does and does not cover is said once, on the ledger's
    /// heading, where it is true for every row.</para>
    /// </summary>
    private void RebuildTrustedGrants()
    {
        TrustedToolList.Children.Clear();
        TrustedCommandList.Children.Clear();
        TrustedComputerAppList.Children.Clear();
        if (_chat is null) return;

        foreach (var tool in _chat.TrustedTools)
        {
            TrustedToolList.Children.Add(TrustRow(tool, TrustGrantRowTag.Tool, () => RevokeTrusted(tool)));
        }

        foreach (var verb in _chat.TrustedCommands)
        {
            TrustedCommandList.Children.Add(TrustRow(verb, TrustGrantRowTag.Command, () => RevokeTrustedCommand(verb)));
        }

        foreach (var app in _chat.TrustedComputerApps)
        {
            TrustedComputerAppList.Children.Add(TrustRow(app.ExecutablePath, TrustGrantRowTag.ComputerApp, () => RevokeTrustedComputerApp(app)));
        }

        ShowTrustGroup(TrustedToolGroup, TrustedToolList);
        ShowTrustGroup(TrustedCommandGroup, TrustedCommandList);
        ShowTrustGroup(TrustedComputerAppGroup, TrustedComputerAppList);
        TrustGrantsEmptyLine.IsVisible = TrustedToolList.Children.Count == 0
            && TrustedCommandList.Children.Count == 0
            && TrustedComputerAppList.Children.Count == 0;
    }

    /// <summary>One grant, as a row: the key the settings file stores, and the button that takes exactly it back.</summary>
    private static Grid TrustRow(string key, object tag, Action revoke)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Tag = tag };
        row.Children.Add(new TextBlock
        {
            Text = key,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        var button = new Button
        {
            Classes = { "compact", "quiet" },
            Content = HubStrings.Get("RevokeTrustedTool"),
            Margin = new Thickness(0),
            Tag = key,
        };
        button.Click += (_, _) => revoke();
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        return row;
    }

    /// <summary>An empty list takes its heading and its revoke-all button off the page with it.</summary>
    private static void ShowTrustGroup(Control group, StackPanel list) => group.IsVisible = list.Children.Count > 0;

    private void RevokeTrusted(string tool)
    {
        if (_chat.RevokeTrustedTool(tool)) RebuildTrustedGrants();
    }

    private void RevokeAllTrusted()
    {
        if (_chat.RevokeAllTrustedTools()) RebuildTrustedGrants();
    }

    private void RevokeTrustedCommand(string key)
    {
        if (_chat.RevokeTrustedCommand(key)) RebuildTrustedGrants();
    }

    private void RevokeAllTrustedCommands()
    {
        if (_chat.RevokeAllTrustedCommands()) RebuildTrustedGrants();
    }

    private void RevokeTrustedComputerApp(ComputerApplication app)
    {
        if (_chat.RevokeTrustedComputerApp(app)) RebuildTrustedGrants();
    }

    private void RevokeAllTrustedComputerApps()
    {
        if (_chat.RevokeAllTrustedComputerApps()) RebuildTrustedGrants();
    }

    private bool _macPermissionsHooked;
    private bool _macPermissionResetting;
    private bool _macNotificationRequesting;
    private int _macNotificationRefreshVersion;
    private MacNotificationPermissionStatus? _lastMacNotificationStatus;

    private void WireMacSystemPermissions()
    {
        if (!OperatingSystem.IsMacOS()) return;
        MacSystemPermissionsGroup.IsVisible = true;
        MacPermissionsRecheckButton.Click += (_, _) =>
        {
            SetMacPermissionsStatus(false, "");
            RefreshMacSystemPermissions();
        };
        MacScreenSettingsButton.Click += async (_, _) => await OpenMacPermissionSettingsAsync(MacOsComputerPermission.ScreenRecording);
        MacAccessibilitySettingsButton.Click += async (_, _) => await OpenMacPermissionSettingsAsync(MacOsComputerPermission.Accessibility);
        MacScreenResetButton.Click += async (_, _) => await ResetMacPermissionAsync(MacOsComputerPermission.ScreenRecording);
        MacAccessibilityResetButton.Click += async (_, _) => await ResetMacPermissionAsync(MacOsComputerPermission.Accessibility);
        MacNotificationSettingsButton.Click += async (_, _) => await OpenMacNotificationSettingsAsync();
        MacNotificationRequestButton.Click += async (_, _) => await RequestMacNotificationPermissionAsync();
    }

    private void HookMacSystemPermissions()
    {
        if (!OperatingSystem.IsMacOS() || _macPermissionsHooked) return;
        _macPermissionsHooked = true;
        MacOsComputerPermissions.Changed += OnMacPermissionsChanged;
        MacUserNotifications.AuthorizationChanged += OnMacPermissionsChanged;
        RefreshMacSystemPermissions();
    }

    private void UnhookMacSystemPermissions()
    {
        if (!_macPermissionsHooked) return;
        _macPermissionsHooked = false;
        MacOsComputerPermissions.Changed -= OnMacPermissionsChanged;
        MacUserNotifications.AuthorizationChanged -= OnMacPermissionsChanged;
    }

    private void OnMacPermissionsChanged() => Dispatcher.UIThread.Post(RefreshMacSystemPermissions);

    internal void RefreshMacSystemPermissions()
    {
        if (!OperatingSystem.IsMacOS() || MacSystemPermissionsGroup is null) return;
        MacSystemPermissionsGroup.IsVisible = true;
        UpdateMacPermissionState(MacScreenPermissionState, MacOsComputerPermissions.IsGranted(MacOsComputerPermission.ScreenRecording));
        UpdateMacPermissionState(MacAccessibilityPermissionState, MacOsComputerPermissions.IsGranted(MacOsComputerPermission.Accessibility));
        if (_lastMacNotificationStatus is { } cached)
            ApplyMacNotificationState(cached);
        _ = RefreshMacNotificationPermissionAsync();
    }

    private async Task RefreshMacNotificationPermissionAsync()
    {
        var version = ++_macNotificationRefreshVersion;
        var status = await MacUserNotifications.GetPermissionStatusAsync();
        if (version != _macNotificationRefreshVersion) return;
        ApplyMacNotificationState(status);
    }

    private void ApplyMacNotificationState(MacNotificationPermissionStatus status)
    {
        _lastMacNotificationStatus = status;
        var granted = status == MacNotificationPermissionStatus.Authorized;
        MacNotificationPermissionState.Text = HubStrings.Get(status switch
        {
            MacNotificationPermissionStatus.Authorized => "MacPermissionGranted",
            MacNotificationPermissionStatus.Unavailable => "MacPermissionUnavailable",
            _ => "MacPermissionNotGranted",
        });
        MacNotificationPermissionState.Bind(TextBlock.ForegroundProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                granted ? "Hub.Success" : "Hub.TextTertiary"));
        MacNotificationRequestButton.IsEnabled = !granted && !_macNotificationRequesting;
    }

    private static void UpdateMacPermissionState(TextBlock label, bool granted)
    {
        label.Text = HubStrings.Get(granted ? "MacPermissionGranted" : "MacPermissionNotGranted");
        label.Bind(TextBlock.ForegroundProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                granted ? "Hub.Success" : "Hub.TextTertiary"));
    }

    private async Task OpenMacPermissionSettingsAsync(MacOsComputerPermission permission)
    {
        if (!await MacOsComputerPermissions.OpenSystemSettingsAsync(permission))
            SetMacPermissionsStatus(true, HubStrings.Get("MacComputerSettingsFailed"));
    }

    private async Task OpenMacNotificationSettingsAsync()
    {
        if (!await MacUserNotifications.OpenSystemSettingsAsync())
            SetMacPermissionsStatus(true, HubStrings.Get("MacPermissionNotificationSettingsFailed"));
    }

    private async Task RequestMacNotificationPermissionAsync()
    {
        if (!OperatingSystem.IsMacOS() || _macNotificationRequesting) return;
        _macNotificationRequesting = true;
        MacNotificationRequestButton.IsEnabled = false;
        try
        {
            var current = await MacUserNotifications.GetPermissionStatusAsync();
            if (current == MacNotificationPermissionStatus.Unavailable)
            {
                ApplyMacNotificationState(current);
                SetMacPermissionsStatus(true, HubStrings.Get("MacPermissionNotificationNotBundled"));
                return;
            }
            if (current == MacNotificationPermissionStatus.Authorized)
            {
                ApplyMacNotificationState(current);
                SetMacPermissionsStatus(false, "");
                return;
            }
            if (current == MacNotificationPermissionStatus.Denied)
            {
                // macOS never re-prompts once denied; open System Settings -> Notifications directly.
                ApplyMacNotificationState(current);
                var opened = await MacUserNotifications.OpenSystemSettingsAsync();
                SetMacPermissionsStatus(!opened, HubStrings.Get(opened
                    ? "MacPermissionNotificationDenied"
                    : "MacPermissionNotificationSettingsFailed"));
                return;
            }

            SetMacPermissionsStatus(false, HubStrings.Get("MacPermissionNotificationRequesting"));
            var result = await MacUserNotifications.RequestPermissionAsync();
            ApplyMacNotificationState(result);
            if (result == MacNotificationPermissionStatus.Authorized)
                SetMacPermissionsStatus(false, "");
            else if (result == MacNotificationPermissionStatus.Unavailable)
                SetMacPermissionsStatus(true, HubStrings.Get("MacPermissionNotificationNotBundled"));
            else
                SetMacPermissionsStatus(false, HubStrings.Get("MacPermissionNotificationDenied"));
        }
        finally
        {
            _macNotificationRequesting = false;
            RefreshMacSystemPermissions();
        }
    }

    private async Task ResetMacPermissionAsync(MacOsComputerPermission permission)
    {
        if (!OperatingSystem.IsMacOS() || _macPermissionResetting) return;
        _macPermissionResetting = true;
        MacScreenResetButton.IsEnabled = false;
        MacAccessibilityResetButton.IsEnabled = false;
        SetMacPermissionsStatus(false, HubStrings.Get("MacPermissionResetting"));
        try
        {
            var result = await MacOsComputerPermissions.ResetAsync(permission);
            var name = HubStrings.Get(permission == MacOsComputerPermission.ScreenRecording
                ? "MacPermissionScreenRecording" : "MacPermissionAccessibility");
            if (result.NotBundled)
            {
                SetMacPermissionsStatus(true, HubStrings.Get("MacPermissionResetNotBundled"));
                return;
            }
            if (!result.Succeeded)
            {
                SetMacPermissionsStatus(true, string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("MacPermissionResetFailedFormat"),
                    name, result.Error ?? ""));
                return;
            }

            // Re-register with TCC and open the matching System Settings pane so the user can re-enable access.
            MacOsComputerPermissions.Request(permission);
            RefreshMacSystemPermissions();
            var opened = await MacOsComputerPermissions.OpenSystemSettingsAsync(permission);
            SetMacPermissionsStatus(!opened, opened
                ? string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    HubStrings.Get("MacPermissionResetDoneFormat"),
                    name, result.BundleIdentifier)
                : HubStrings.Get("MacComputerSettingsFailed"));
        }
        finally
        {
            _macPermissionResetting = false;
            MacScreenResetButton.IsEnabled = true;
            MacAccessibilityResetButton.IsEnabled = true;
            RefreshMacSystemPermissions();
        }
    }

    private void SetMacPermissionsStatus(bool error, string text)
    {
        MacPermissionsStatusLine.Text = text;
        MacPermissionsStatusLine.Classes.Set("muted", !error);
        MacPermissionsStatusLine.Classes.Set("danger", error);
        MacPermissionsStatusLine.IsVisible = text.Length > 0;
    }

    /// <summary>The <c>Tag</c> a ledger row carries, one per list. What the self-checks count a row by lives here,
    /// so a row and the count of it cannot disagree about the string — it used to be spelled three times over, two
    /// of them as literals in the check surface.</summary>
    private static class TrustGrantRowTag
    {
        internal const string Tool = "trusted-tool-row";
        internal const string Command = "trusted-command-row";
        internal const string ComputerApp = "trusted-computer-app-row";
    }

    /// <summary>Copy key for a theme value. Kept next to the values so adding a theme can't leave its label behind.</summary>
    internal static string ThemeTextKey(string theme) => HubTheme.Normalize(theme) switch
    {
        HubTheme.Light => "ThemeLight",
        HubTheme.Dark => "ThemeDark",
        _ => "ThemeSystem",
    };

    /// <summary>
    /// The languages the interface speaks and the name each one is called by its own speakers, derived
    /// directly from <see cref="HubTexts.SupportedLanguages"/> (<c>Localization/languages.json</c>). Both the
    /// bottom appearance menu and <see cref="LanguagePicker"/> read this single source of truth so adding a
    /// locale requires no UI edits. Display names are **not** localized: they are here for people who cannot
    /// read the current UI.
    /// </summary>
    internal static readonly (string Tag, string Display)[] LanguageChoices =
        HubTexts.SupportedLanguages.Select(language => (language.Code, language.NativeName)).ToArray();

    private void PopulateLanguageItems()
    {
        LanguagePicker.Items.Clear();
        foreach (var (tag, display) in LanguageChoices)
        {
            LanguagePicker.Items.Add(new ComboBoxItem { Content = display, Tag = tag });
        }
    }

    /// <summary>
    /// Writes the three labels from the text table. It is imperative **on purpose**: a ComboBoxItem
    /// inside <c>Items</c> is not attached to the logical tree until the dropdown opens, and
    /// <c>DynamicResource</c> resolves through the resource host it is attached to — measured here,
    /// all three labels silently came back empty. Reload runs on every language switch
    /// (see <c>MainWindow.ApplyLanguage</c>), which is what keeps them in the current language.
    /// Only the <c>Content</c> is touched, never the selection, so this can't re-enter
    /// <see cref="OnThemeChanged"/>.
    /// </summary>
    private void LocalizeThemeItems()
    {
        foreach (var item in ThemePicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } theme && HubTheme.IsSupported(tag))
            {
                theme.Content = HubStrings.Get(ThemeTextKey(tag));
            }
        }
    }

    /// <summary>
    /// Selects a theme item by the tag the item itself declares; not found → the first item (following
    /// the system), never an empty "nothing selected" state. Same contract as <see cref="SelectLanguage"/>.
    /// </summary>
    internal void SelectTheme(string theme)
    {
        var index = 0;
        foreach (var item in ThemePicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == HubTheme.Normalize(theme))
            {
                ThemePicker.SelectedIndex = index;
                return;
            }

            index++;
        }

        ThemePicker.SelectedIndex = 0;
    }

    /// <summary>Updates the theme dropdown without firing <see cref="OnThemeChanged"/>, used when the shell
    /// switches theme from outside the settings overlay (e.g. the bottom appearance menu).</summary>
    internal void SyncThemeSelection(string theme)
    {
        var wasReady = _ready;
        _ready = false;
        try
        {
            SelectTheme(theme);
        }
        finally
        {
            _ready = wasReady;
        }
    }

    /// <summary>
    /// Switches language: write settings → reload the resource dictionary → existing controls follow with new text.
    ///
    /// The order can't be reversed: reload the dictionary before writing settings, otherwise a failed write leaves "UI switched language but settings not saved",
    /// reverting on the next launch and looking like a lost setting.
    ///
    /// Notify the shell after reloading: the shell and pages have **imperatively** written copy that DynamicResource doesn't cover.
    /// </summary>
    private void OnLanguageChanged()
    {
        if (!_ready)
        {
            return;
        }

        var previous = HubStrings.Language;
        var language = SelectedLanguage;
        if (language == previous)
        {
            return;
        }

        try
        {
            _preferences.Language = language;
            _preferencesStore.Save(_preferences);

            // Reload in place: DynamicResource re-resolves when the resource dictionary changes, so
            // already-built controls (and other windows) also swap text — no window rebuild needed.
            HubStrings.Apply(language, Application.Current!);
            _languageChanged();
        }
        catch (Exception ex)
        {
            // On failure, revert the UI, otherwise it would show a language that disagrees with the settings file.
            _ready = false;
            _preferences.Language = previous;
            HubStrings.Apply(previous, Application.Current!);
            SelectLanguage(previous);
            _ready = true;
            _ = HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, HubStrings.Get("OperationFailed"), ex.Message);
        }
    }

    /// <summary>
    /// Switches theme through the shell (<see cref="MainWindow.UseTheme"/>), which owns the
    /// persist → apply → revert sequence — the bottom menu's appearance items share it.
    ///
    /// The page's own job is only the picker: on failure put the selection back, otherwise the
    /// dropdown would show a theme that isn't in effect.
    /// </summary>
    private void OnThemeChanged()
    {
        if (!_ready)
        {
            return;
        }

        var previous = ThemeService.Current;
        var theme = SelectedTheme;
        if (theme == previous)
        {
            return;
        }

        var error = _applyTheme(theme);
        if (error is null)
        {
            return;
        }

        _ready = false;
        SelectTheme(previous);
        _ready = true;
        _ = HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, HubStrings.Get("OperationFailed"), error);
    }

    private async Task ChooseDataDirectoryAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
        {
            return;
        }

        var picked = await Pickers.PickFolderAsync(top, HubStrings.Get("Select data directory"));
        if (picked.Outcome != PickOutcome.Picked)
        {
            if (picked.Outcome == PickOutcome.NotLocal)
            {
                await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), HubStrings.Get("LocalPathRequired"));
            }

            return;
        }

        try
        {
            // After a successful switch **this page instance is discarded** (the shell clears the page cache and rebuilds),
            // so here we must not touch any of our own controls: that would read an already-disposed workspace.
            // The success path ends here; only the failure path needs a dialog — and this page is still alive then.
            // The whole workspace is rebuilt on switch (page cache cleared), so confirm first: it is the one
            // "Browse" on this page that really re-homes Hub rather than just storing a path.
            var (choices, migrate) = BuildDataRootChoices(picked.Path!);
            if (await HubDialog.ShowAsync(top as Window, HubStrings.Get("DataDirectory"), "",
                    HubDialogButtons.OkCancel, options: choices,
                    primaryCaption: HubStrings.Get("MigrateAndSwitch")) != HubDialogResult.Ok)
            {
                return;
            }

            await _switchDataRoot(picked.Path!, migrate.IsChecked == true);
        }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), ex.Message);
        }
    }

    private static (Control Choices, RadioButton Migrate) BuildDataRootChoices(string targetPath)
    {
        var root = new StackPanel { Spacing = 12 };

        var destination = new StackPanel { Spacing = 6 };
        destination.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("DataRootDestination"),
            Classes = { "muted" },
        });
        var pathPlate = new Border
        {
            Classes = { "dialog-path" },
            Child = new TextBlock
            {
                Text = targetPath,
                FontFamily = CodeSurface.Mono,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        ToolTip.SetTip(pathPlate, targetPath);
        destination.Children.Add(pathPlate);
        root.Children.Add(destination);

        RadioButton Choice(string name, string titleKey, string detailKey, bool selected, string? badgeKey = null)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = HubStrings.Get(titleKey),
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (badgeKey is not null)
            {
                header.Children.Add(new Border
                {
                    Classes = { "choice-badge" },
                    Child = new TextBlock
                    {
                        Text = HubStrings.Get(badgeKey),
                        Classes = { "muted" },
                        FontSize = 11,
                    },
                });
            }

            var content = new StackPanel { Spacing = 4 };
            content.Children.Add(header);
            content.Children.Add(new TextBlock
            {
                Text = HubStrings.Get(detailKey),
                Classes = { "muted" },
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
            });
            return new RadioButton
            {
                Name = name,
                GroupName = "DataRootMode",
                IsChecked = selected,
                Classes = { "choice-card" },
                Content = content,
            };
        }

        var cards = new StackPanel { Spacing = 8 };
        var migrate = Choice("MigrateDataChoice", "MigrateDataChoice", "MigrateDataDetail", true, "Default");
        var switchOnly = Choice("SwitchDataOnlyChoice", "SwitchDataOnlyChoice", "SwitchDataOnlyDetail", false);
        migrate.IsCheckedChanged += (_, _) =>
        {
            if (TopLevel.GetTopLevel(migrate) is HubDialog dialog)
            {
                dialog.SetPrimaryCaption(HubStrings.Get(migrate.IsChecked == true ? "MigrateAndSwitch" : "SwitchOnly"));
            }
        };
        cards.Children.Add(migrate);
        cards.Children.Add(switchOnly);
        root.Children.Add(cards);

        root.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("DataRootFixedSettings"),
            Classes = { "muted" },
            FontSize = 11.5,
            LineHeight = 17,
            TextWrapping = TextWrapping.Wrap,
        });
        return (root, migrate);
    }

    private async Task ChooseProjectDirectoryAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
        {
            return;
        }

        var picked = await Pickers.PickFolderAsync(top, HubStrings.Get("Select default project directory"));
        if (picked.Outcome != PickOutcome.Picked)
        {
            if (picked.Outcome == PickOutcome.NotLocal)
            {
                await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), HubStrings.Get("LocalPathRequired"));
            }

            return;
        }

        try
        {
            // Unlike the data root, the project parent directory **only stores a path, no switch**: it carries no state, so switching needs no window rebuild.
            // Persistence and validation both happen in the workspace; on failure it rolls the preference back to the previous value.
            _workspace.SetProjectDirectory(picked.Path!);
            Reload();
        }
        catch (Exception ex)
        {
            await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), ex.Message);
        }
    }

    /// <summary>
    /// Draws the one editor row: what was detected here, plus the current choice when detection cannot see it (a
    /// hand-picked application, or one installed where the catalog does not look). Showing that row is what makes
    /// the page say what will actually be launched instead of an empty dropdown over a working setting.
    ///
    /// Imperative for the same reason <see cref="LocalizeThemeItems"/> is: a <see cref="ComboBoxItem"/> in
    /// <c>Items</c> is not attached to the logical tree until the dropdown opens, so a <c>DynamicResource</c>
    /// there resolves to nothing. The rows are product names — not localized copy — except the placeholder
    /// and the "nothing found" line, which every <see cref="Reload"/> repaints.
    /// </summary>
    private void RenderEditors()
    {
        EditorPicker.Items.Clear();
        EditorPicker.PlaceholderText = HubStrings.Get("NotSelected");

        // One row per path. The saved choice wins over the one detection found — an older install, or a place the
        // catalog does not look, is exactly what "Browse…" was for — and a saved editor that is gone is not shown at
        // all, because the row is a promise that the press will launch something.
        var saved = CodeEditors.Bind(_workspace.State.CodeEditor);
        var rows = _workspace.DetectedEditors
            .Where(candidate => saved is null || !string.Equals(candidate.Path, saved.Path, StringComparison.Ordinal))
            .ToList();
        if (saved is not null)
        {
            rows.Insert(0, saved);
        }

        // With no usable global choice, the first detected editor is the fallback.
        var selected = saved ?? rows.FirstOrDefault();
        foreach (var binding in rows)
        {
            var item = new ComboBoxItem { Content = HubStrings.EditorName(binding), Tag = new CodeEditor(binding.Preset.Id, binding.Path) };
            EditorPicker.Items.Add(item);
            if (selected is not null && string.Equals(binding.Path, selected.Path, StringComparison.Ordinal))
            {
                EditorPicker.SelectedItem = item;
            }
        }

        EditorLocation.Text = selected?.Preset.Id == CodeEditors.BuiltInId ? HubStrings.Get("BuiltInEditorLocation")
            : selected?.Path ?? HubStrings.Get("NoEditorFound");
    }

    private async void OnEditorChanged()
    {
        if (!_ready || EditorPicker.SelectedItem is not ComboBoxItem { Tag: CodeEditor editor })
        {
            return;
        }

        await ChooseEditorAsync(editor);
    }

    /// <summary>Makes an editor the default, and says so when the path could not be launched.</summary>
    private async Task ChooseEditorAsync(CodeEditor editor)
    {
        _savingEditorSelection = true;
        bool selected;
        try
        {
            // SelectEditorAsync notifies the workspace synchronously. Reload still updates the page, but leaves this
            // picker intact until its SelectionChanged handler has finished.
            selected = await _workspace.SelectEditorAsync(editor.Id, editor.Path);
        }
        finally
        {
            _savingEditorSelection = false;
        }

        if (selected)
        {
            var binding = CodeEditors.Bind(editor);
            EditorLocation.Text = binding?.Preset.Id == CodeEditors.BuiltInId ? HubStrings.Get("BuiltInEditorLocation")
                : binding?.Path ?? editor.Path;
            return;
        }

        // A rejected choice needs the old value restored. Suppress the selection event caused by rebuilding rows.
        var wasReady = _ready;
        _ready = false;
        try
        {
            RenderEditors();
        }
        finally
        {
            _ready = wasReady;
        }

        await HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, HubStrings.Get("OperationFailed"),
            HubStrings.Get("NoEditorFound") + "\n" + editor.Path);
    }

    /// <summary>
    /// Points at an application the catalog does not know. What an editor *is* differs per host — a bundle on
    /// macOS, an executable elsewhere — and <see cref="Pickers.PickEditorAsync"/> is the one place that answer
    /// lives; whether the result can be launched is <see cref="CodeEditors.Bind"/>'s question.
    /// </summary>
    private async Task BrowseEditorAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
        {
            return;
        }

        try
        {
            var picked = await Pickers.PickEditorAsync(top, HubStrings.Get("SelectEditor"));
            _workspace.Log.Write($"Editor picker: {picked.Outcome} · {picked.Path ?? "(no path)"}");
            if (picked.Outcome != PickOutcome.Picked)
            {
                if (picked.Outcome == PickOutcome.NotLocal)
                {
                    await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), HubStrings.Get("LocalPathRequired"));
                }

                return;
            }

            await ChooseEditorAsync(new CodeEditor(CodeEditors.CustomId, picked.Path!));
        }
        catch (Exception ex)
        {
            // An exception in an async event handler disappears into the dispatcher, which reads exactly like "the
            // button does nothing". A picker that fails has to say so, in the log and on screen.
            _workspace.Log.Write("Editor picker failed: " + ex);
            await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), ex.Message);
        }
    }

    /// <summary>
    /// Persists the "auto-download" choice and, when it is switched on with an update already known,
    /// starts the background download right away — otherwise the choice would not take effect until the
    /// next check, which reads as "the checkbox does nothing".
    /// </summary>
    /// <summary>Spawning is turned off by default and the tool says so when a model asks, so this switch is the
    /// only entrance it has — which is also why it lives beside the permission mode rather than hidden in a
    /// provider row: it is a decision about what the assistant may do on this machine, not about which model to use.</summary>
    private void OnSpawnChanged()
    {
        var value = SpawnCheck.IsChecked == true;
        SpawnLimitPanel.IsEnabled = value;
        if (!_ready) return;
        if (value == _preferences.AllowSpawnedSessions) return;
        _preferences.AllowSpawnedSessions = value;
        _preferencesStore.Save(_preferences);
    }

    private void OnSpawnLimitChanged()
    {
        var value = SpawnRules.ClampLimit((int)Math.Round(SpawnLimitSlider.Value));
        UpdateSpawnLimitLabel(value);
        if (!_ready) return;
        if (value == _preferences.MaxSpawnedSessionsPerRun) return;
        _preferences.MaxSpawnedSessionsPerRun = value;
        _preferencesStore.Save(_preferences);
    }

    private void UpdateSpawnLimitLabel(int value)
    {
        SpawnLimitValue.Text = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            HubStrings.Get("MaxSpawnSessionsValueFormat"),
            value);
    }

    private void OnAskQuestionsChanged()
    {
        if (!_ready) return;
        var value = AskQuestionsCheck.IsChecked == true;
        if (value == _preferences.AllowAssistantQuestions) return;
        _preferences.AllowAssistantQuestions = value;
        _preferencesStore.Save(_preferences);
    }

    private void OnRequireNetworkApprovalChanged()
    {
        if (!_ready) return;
        var value = RequireNetworkApprovalCheck.IsChecked == true;
        WebAllowedDomainsPanel.IsEnabled = value;
        if (value == _preferences.RequireNetworkApproval) return;
        _preferences.RequireNetworkApproval = value;
        _preferencesStore.Save(_preferences);
        _chat.NotifyAppSettingsChanged();
    }

    private void OnWebAllowedDomainsChanged()
    {
        if (!_ready) return;
        var parsed = WebDomainAllowlist.Parse(WebAllowedDomainsBox.Text);
        var formatted = string.Join(", ", parsed);
        var changed = !_preferences.WebAllowedDomains.SequenceEqual(parsed, StringComparer.OrdinalIgnoreCase);
        _preferences.WebAllowedDomains = parsed;
        WebAllowedDomainsBox.Text = formatted;
        if (!changed) return;
        _preferencesStore.Save(_preferences);
        _chat.NotifyAppSettingsChanged();
    }

    /// <summary>Outbound fetching ships <b>on</b>, unlike spawning, so this checkbox is an exit rather than an
    /// entrance: its job is to let a person say "nothing this machine reads goes out without me deciding". The
    /// assistant's own refusal names this setting when it is off, which is the only reason the switch and the
    /// sentence can not drift apart.</summary>
    private void OnWebFetchChanged()
    {
        if (!_ready) return;
        var value = WebFetchCheck.IsChecked == true;
        if (value == _preferences.AllowOutboundWebFetch) return;
        _preferences.AllowOutboundWebFetch = value;
        _preferencesStore.Save(_preferences);
    }

    /// <summary>One global switch enables the configured provider's search route. Keep both legacy preference
    /// fields in sync so existing installations migrate without changing their current choice.</summary>
    private void OnWebSearchChanged()
    {
        if (!_ready) return;
        var value = WebSearchCheck.IsChecked == true;
        WebSearchConfigPanel.IsEnabled = value;
        if (value == (_preferences.AllowHostedWebSearch || _preferences.AllowDeepSeekWebApi)
            && _preferences.AllowHostedWebSearch == value && _preferences.AllowDeepSeekWebApi == value) return;
        _preferences.AllowHostedWebSearch = value;
        _preferences.AllowDeepSeekWebApi = value;
        _preferencesStore.Save(_preferences);
    }

    private void LocalizeWebSearchProviderItems()
    {
        foreach (var item in WebSearchProviderPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } option && tag == WebSearchProviders.Auto)
                option.Content = HubStrings.Get("WebSearchProviderAuto");
        }
    }

    private string SelectedWebSearchProvider
        => WebSearchProviderPicker.SelectedItem is ComboBoxItem { Tag: string tag }
            ? WebSearchProviders.Normalize(tag)
            : WebSearchProviders.Auto;

    private void SelectWebSearchProvider(string provider)
    {
        var normalized = WebSearchProviders.Normalize(provider);
        var index = 0;
        foreach (var item in WebSearchProviderPicker.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == normalized)
            {
                WebSearchProviderPicker.SelectedIndex = index;
                return;
            }
            index++;
        }
        WebSearchProviderPicker.SelectedIndex = 0;
    }

    private void OnWebSearchProviderChanged()
    {
        if (!_ready) return;
        var selected = SelectedWebSearchProvider;
        if (!string.Equals(selected, _preferences.WebSearchProvider, StringComparison.Ordinal))
        {
            _preferences.WebSearchProvider = selected;
            _preferencesStore.Save(_preferences);
            _chat.ResetLocalWebSearchCooldown(selected == WebSearchProviders.Auto ? null : selected);
        }
        UpdateWebSearchProviderUi(clearStatus: true);
    }

    private void UpdateWebSearchProviderUi(bool clearStatus)
    {
        var selected = SelectedWebSearchProvider;
        var isAuto = selected == WebSearchProviders.Auto;
        WebSearchAutoSummary.IsVisible = isAuto;
        WebSearchApiKeyPanel.IsVisible = !isAuto;
        if (clearStatus) SetWebSearchApiKeyStatus(false, "");

        if (isAuto)
        {
            var configured = WebSearchProviders.All
                .Where(p => _chat.HasWebSearchApiKey(p.Id))
                .Select(p => p.DisplayName).ToArray();
            WebSearchAutoSummary.Text = configured.Length == 0
                ? HubStrings.Get("WebSearchAutoSummaryKeyless")
                : string.Format(HubStrings.Get("WebSearchAutoSummaryWithKeys"), string.Join(", ", configured));
            return;
        }

        var displayName = WebSearchProviders.Find(selected)?.DisplayName ?? selected;
        var hasKey = _chat.HasWebSearchApiKey(selected);
        var canStore = _chat.CanStoreSecrets;

        WebSearchApiKeyTitle.Text = string.Format(HubStrings.Get("WebSearchApiKeyTitle"), displayName);
        WebSearchApiKeyState.Text = !canStore
            ? HubStrings.Get("WebSearchApiKeyStorageUnavailable")
            : hasKey
                ? string.Format(HubStrings.Get("WebSearchApiKeyConfigured"), displayName)
                : HubStrings.Get("WebSearchApiKeyKeyless");
        WebSearchApiKeyBox.Text = "";
        WebSearchApiKeyBox.IsEnabled = canStore;
        ClearWebSearchApiKeyButton.IsVisible = canStore && hasKey;
        UpdateWebSearchApplyButton();
    }

    private void UpdateWebSearchApplyButton()
    {
        var pending = _chat.CanStoreSecrets && !string.IsNullOrWhiteSpace(WebSearchApiKeyBox.Text);
        SaveWebSearchApiKeyButton.IsEnabled = pending;
        SaveWebSearchApiKeyButton.Classes.Set("primary", pending);
    }

    private void ApplyWebSearchApiKey(bool clear)
    {
        if (!_ready || WebSearchProviders.Find(SelectedWebSearchProvider) is not { } info) return;
        var key = (WebSearchApiKeyBox.Text ?? "").Trim();
        if (!clear && key.Length == 0) return;
        if (!clear && !_chat.CanStoreSecrets)
        {
            SetWebSearchApiKeyStatus(true, HubStrings.Get("WebSearchApiKeyStorageUnavailable"));
            return;
        }
        try
        {
            if (clear) _chat.ClearWebSearchApiKey(info.Id);
            else _chat.SaveWebSearchApiKey(info.Id, key);
            UpdateWebSearchProviderUi(clearStatus: false);
            SetWebSearchApiKeyStatus(false, string.Format(
                HubStrings.Get(clear ? "WebSearchApiKeyCleared" : "WebSearchApiKeySaved"), info.DisplayName));
        }
        catch (Exception ex) when (ex is SecretStoreException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetWebSearchApiKeyStatus(true, string.Format(HubStrings.Get("WebSearchApiKeySaveFailed"), ex.Message));
        }
    }

    private void SetWebSearchApiKeyStatus(bool error, string text)
    {
        WebSearchApiKeyStatus.Text = text;
        WebSearchApiKeyStatus.Classes.Set("muted", !error);
        WebSearchApiKeyStatus.Classes.Set("danger", error);
        WebSearchApiKeyStatus.IsVisible = text.Length > 0;
    }

    /// <summary>The one switch on this pane that changes pixels already on screen, so it cannot stop at the file.
    /// The assistant page is cached and its renderer only lays down turns past the last one it painted — a flip
    /// that only wrote the setting would sit there looking broken until the person started a new conversation.
    /// The notice is what makes the turns already in the transcript redraw.</summary>
    private void OnShowThinkingChanged()
    {
        if (!_ready) return;
        var value = ShowThinkingCheck.IsChecked == true;
        if (value == _preferences.ShowThinking) return;
        _preferences.ShowThinking = value;
        _preferencesStore.Save(_preferences);
        _chat.NotifyAppSettingsChanged();
    }

    private void OnCommitSummaryPrefixesChanged()
    {
        if (!_ready) return;
        var parsed = CommitSummary.NormalizePrefixes((CommitSummaryPrefixesBox.Text ?? "")
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        _preferences.CommitSummaryPrefixes = [.. parsed];
        CommitSummaryPrefixesBox.Text = string.Join(", ", parsed);
        _preferencesStore.Save(_preferences);
        _chat.NotifyAppSettingsChanged();
    }

    private void OnAutoDownloadChanged()
    {
        if (!_ready)
        {
            return;
        }

        var value = AutoDownloadCheck.IsChecked == true;
        if (value == _preferences.AutoDownloadUpdates)
        {
            return;
        }

        _preferences.AutoDownloadUpdates = value;
        _preferencesStore.Save(_preferences);
        UpdateService.Instance.AutoDownload = value;
        if (value)
        {
            UpdateService.Instance.StartPendingDownload();
        }
    }

    /// <summary>Live-renders the card whenever the shared update state changes (check result or download
    /// progress). The event can be raised from the download thread, so marshal before touching controls.</summary>
    private void OnUpdateChanged() => Dispatcher.UIThread.Post(RenderUpdateState);

    private void HookUpdateService()
    {
        if (_updateHooked)
        {
            return;
        }

        _updateHooked = true;
        UpdateService.Instance.Changed += OnUpdateChanged;
        RenderUpdateState();
    }

    private void UnhookUpdateService()
    {
        if (!_updateHooked)
        {
            return;
        }

        _updateHooked = false;
        UpdateService.Instance.Changed -= OnUpdateChanged;
    }

    /// <summary>
    /// The update card's one press follows the phase: check, download, then restart. Download and restart
    /// reuse the sidebar's service entry points, including the shared armed second tap for a busy restart.
    /// </summary>
    private async Task OnUpdateActionClickedAsync()
    {
        var service = UpdateService.Instance;
        if (_checking || service.Download == UpdateService.DownloadState.Downloading)
        {
            return;
        }

        if (IsRestartPending(service.Last, service.Download))
        {
            service.PressUpdateRestart();
            return;
        }

        if (service.Last is { Result: UpdateService.CheckResult.UpdateAvailable })
        {
            service.StartPendingDownload();
            return;
        }

        await CheckForUpdatesAsync();
    }

    /// <summary>
    /// The settings-page "Check for updates" entry point. Unlike the silent startup check, this one
    /// surfaces every outcome: the button is clicked *because* the user wants a visible answer.
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        // The status line doubles as a "busy" indicator; the button goes dark for the duration so a second
        // click can't stack a second network round-trip on top of the first.
        _checking = true;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateStatusLine.Text = HubStrings.Get("CheckingUpdate");
        try
        {
            await UpdateService.Instance.CheckAsync();
        }
        finally
        {
            // The renderer owns the button's enabled state from here (see RenderUpdateState): the busy flag is
            // one of the two reasons it can be dark, so clearing it is what lets the renderer decide again.
            _checking = false;
            RenderUpdateState();
        }
    }

    /// <summary>Whether the card owes a restart: an update is pending and its bytes have landed.
    /// A cancelled, failed or never-started transfer instead offers the download again.</summary>
    private static bool IsRestartPending(UpdateService.CheckOutcome? last, UpdateService.DownloadState download)
        => last is { Result: UpdateService.CheckResult.UpdateAvailable }
           && download == UpdateService.DownloadState.Ready;

    /// <summary>The card's phase-dependent label, testable without a real transfer. Download and restart
    /// reuse the sidebar's action keys so both surfaces name the same press consistently.</summary>
    internal static string UpdateCardLabelKey(
        UpdateService.CheckOutcome? last, UpdateService.DownloadState download, bool armed)
        => last is { Result: UpdateService.CheckResult.UpdateAvailable }
            ? download switch
            {
                UpdateService.DownloadState.Ready => armed ? "TaskRestartArmed" : "TaskRestartAction",
                _ => "TaskDownloadAction",
            }
            : "CheckForUpdates";

    /// <summary>The card's phase line: where the transfer is, or that nobody has started it. Null means the line
    /// is not shown at all — an up-to-date or unchecked card has nothing to add to the result line above, and
    /// the ready phase is the button's own sentence rather than a second one.</summary>
    internal static string? UpdateCardHintKey(
        UpdateService.CheckOutcome? last, UpdateService.DownloadState download)
        => last is { Result: UpdateService.CheckResult.UpdateAvailable }
            ? download switch
            {
                UpdateService.DownloadState.Downloading => "UpdateDownloadingHint",
                UpdateService.DownloadState.Ready => null,
                _ => "UpdatePendingDownloadHint",
            }
            : null;

    /// <summary>
    /// Renders the card from <see cref="UpdateService"/>: the check result, the phase line under it, and what the
    /// card's one button is for right now. Called when the page is shown, on <see cref="UpdateService.Changed"/>,
    /// and after a manual check, so a check started elsewhere (the shell's startup check) shows up here too and
    /// the words re-localize on a language switch.
    ///
    /// <para>What is deliberately <b>not</b> on this card: the download's progress, its percentage and its cancel
    /// — the strip's queue slot measures the transfer and its popover cancels it, because this page can be
    /// navigated away from while the bytes are moving, and an update whose end nobody can see is an update nobody
    /// can restart. What <b>is</b> here is which phase that transfer is in and what the user owes it, because this
    /// card is where they asked: the result line names the version and keeps naming it through every phase, the
    /// phase line says where the bytes are, and the button becomes the restart the moment there is one to press.</para>
    /// </summary>
    private void RenderUpdateState()
    {
        // A manual check owns the status line while it runs; don't overwrite "checking…".
        if (_checking)
        {
            return;
        }

        var service = UpdateService.Instance;

        var last = service.Last;
        UpdateStatusLine.Text = last?.Result switch
        {
            UpdateService.CheckResult.UpdateAvailable => string.Format(HubStrings.Get("UpdateReady"), service.PendingVersion),
            UpdateService.CheckResult.UpToDate => HubStrings.Get("UpdateUpToDate"),
            UpdateService.CheckResult.NotInstalled => HubStrings.Get("UpdateNotInstalled"),
            UpdateService.CheckResult.Failed => HubStrings.Get("UpdateFailed"),
            _ => HubStrings.Get("UpdateCheckHint"),
        };

        var hintKey = UpdateCardHintKey(last, service.Download);
        UpdateHintLine.Text = hintKey is null ? "" : HubStrings.Get(hintKey);
        UpdateHintLine.IsVisible = hintKey is not null;

        // One button follows the phase: check while no update is known, download while bytes are pending,
        // restart once they have landed. It stays visible but disabled during a check or transfer.
        var restartPending = IsRestartPending(last, service.Download);
        CheckForUpdatesButton.Content = HubStrings.Get(UpdateCardLabelKey(last, service.Download, service.RestartArmed));
        CheckForUpdatesButton.Classes.Set("primary", restartPending);
        CheckForUpdatesButton.IsVisible = true;
        CheckForUpdatesButton.IsEnabled = !_checking
            && service.Download != UpdateService.DownloadState.Downloading;
    }

    /// <summary>
    /// The provider card's own status line. Separate from the update card's on purpose: they report on
    /// unrelated subsystems, and a page can only register one control per <c>x:Name</c>.
    ///
    /// <para>Text, ink and visibility are set together rather than by separate calls: the line is hidden while
    /// empty, so a caller that assigned the text after asking it to re-style would leave it invisible — a
    /// failure that looks exactly like "the operation did nothing".</para>
    /// </summary>
    private void SetProviderStatus(bool error, string text)
    {
        ProviderStatusLine.Text = text;
        ProviderStatusLine.Classes.Set("muted", !error);
        ProviderStatusLine.Classes.Set("danger", error);
        ProviderStatusLine.IsVisible = text.Length > 0;
    }

    private static bool IsProviderStorageError(Exception ex) => ex is SecretStoreException or IOException or UnauthorizedAccessException
        or InvalidOperationException or InvalidDataException or JsonException or TimeoutException or PlatformNotSupportedException
        or System.Security.Cryptography.CryptographicException or ArgumentException;

    // ───────────────────────── Model providers ─────────────────────────
    //
    // This block used to live in the assistant drawer and moved here when the assistant became a full page:
    // the conversation page keeps the model picker, and endpoint/model management — adding, enabling,
    // removing, keying — happens in Settings ▸ Models. GitHub Copilot draws the same separation.
    //
    // Adding a custom provider remains the only path to a local model, so the logic is unchanged; only its
    // host moved.

    private void WireProviders()
    {
        AddProviderButton.Click += async (_, _) => await AddProviderAsync();
        ProviderSearchBox.TextChanged += (_, _) => FilterProviderCards();
        ProviderSearchBox.KeyDown += (_, e) =>
        {
            // The filter is live; Enter here must not activate an open draft's default Save button.
            if (e.Key == Key.Enter) e.Handled = true;
        };
    }

    private void FilterProviderCards()
    {
        var query = (ProviderSearchBox.Text ?? "").Trim();
        var hasMatch = false;
        foreach (var (provider, card) in _providerCards)
        {
            var matches = provider.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                          || provider.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
            card.IsVisible = matches || provider.Id == _editingProviderId || provider.Id == _modelDraftProviderId;
            hasMatch |= matches;
        }

        ProviderSearchEmpty.IsVisible = query.Length > 0 && _providerCards.Count > 0 && !hasMatch;
    }

    /// <summary>
    /// Rebuilds the provider group list. Called from <see cref="Reload"/>, which is the only place that needs
    /// to: the rows carry no persistent state of their own — they are a rendering of <c>ChatWorkspace</c> — so
    /// a language switch and a data change are the same operation.
    /// </summary>
    private void ReloadProviders()
    {
        if (_chat is null) return;

        // A draft is live input; rebuilding under it destroys the control being typed in. Defer the rebuild
        // and apply it when the draft closes. Reload (a language switch) is the one caller that must not be
        // deferred: it calls CloseDraft() first, so by the time it reaches here no draft is open.
        if (DraftOpen)
        {
            _pendingReload = true;
            return;
        }

        AddProviderButton.Content = HubStrings.Get("AddProvider");
        RebuildProviderGroups();
    }

    /// <summary>
    /// Renders one group per configured provider. Large model lists start collapsed; smaller lists remain
    /// expanded so the short, useful ones still take one glance.
    ///
    /// <para>Built in code rather than bound: each group owns handlers that close over the provider they
    /// belong to (which credential to rotate, which model to mark), and a bound template would need a
    /// view-model per row for four controls. The cost of code-building is that a language switch has to
    /// rebuild rather than re-bind, which is why <see cref="Reload"/> calls straight in here.</para>
    /// </summary>
    private void RebuildProviderGroups()
    {
        if (_editingProviderId is { } editing && _chat?.Providers.Any(p => p.Id == editing) != true) _editingProviderId = null;
        if (_modelDraftProviderId is { } draftId && _chat?.Providers.Any(p => p.Id == draftId) != true) ClearModelDraft();
        if (_editingModelName is { } name && _chat?.Providers
                .FirstOrDefault(provider => provider.Id == _modelDraftProviderId)?.Models
                .Any(model => string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase)) != true)
        {
            ClearModelDraft();
        }

        // A surviving draft is inserted into the rebuilt list, not recreated from saved settings.
        if (_modelDraftRow is { Parent: Panel list } draft) list.Children.Remove(draft);
        ProviderGroupList.Children.Clear();
        _providerCards.Clear();
        ProviderSearchEmpty.IsVisible = false;
        if (_chat is null) return;

        // The add-custom-endpoint draft is always the first child, above every provider — the form is placed
        // where the eye already is, and it never scrolls out from under the user who just opened it.
        if (_addingProvider)
        {
            ProviderGroupList.Children.Add(BuildAddProviderDraft());
        }

        if (_chat.RecoveredProviderFile is { } backup)
            ProviderGroupList.Children.Add(new TextBlock { Text = HubStrings.Get("ProviderConfigRecovered") + " " + backup,
                Classes = { "danger" }, TextWrapping = TextWrapping.Wrap });

        if (_chat.Providers.Count == 0 && !_addingProvider)
        {
            var empty = new StackPanel { Spacing = 6 };
            empty.Children.Add(new TextBlock
            {
                Text = HubStrings.Get("NoProvider"),
                Classes = { "muted" },
                TextWrapping = TextWrapping.Wrap,
            });
            empty.Children.Add(new TextBlock
            {
                Text = HubStrings.Get("NoProviderGuide"),
                Classes = { "muted" },
                TextWrapping = TextWrapping.Wrap,
            });
            ProviderGroupList.Children.Add(empty);
            return;
        }

        foreach (var provider in _chat.Providers)
        {
            var card = BuildProviderGroup(provider);
            _providerCards.Add((provider, card));
            ProviderGroupList.Children.Add(card);
        }
        FilterProviderCards();

        // One line for the whole card rather than one per provider: which backend holds the keys is a fact about
        // this machine, not about OrcaRouter. Windows says nothing, because DPAPI is the promise every install
        // already got; the file tier and an unreadable blob both speak up, because there "stored in the OS
        // credential store" would be an overstatement the user could act on.
        if (BuildSecretBackendLine(_chat.SecretBackend) is { } backend)
        {
            ProviderGroupList.Children.Add(backend);
            if (_chat.SecretBackend.Kind == SecretStoreKind.Keychain && _chat.SecretBackend.DegradedReason is not null)
            {
                var retry = new Button { Content = HubStrings.Get("TaskRetry"), Classes = { "compact" } };
                retry.Click += (_, _) =>
                {
                    try { _chat.RetrySecretReads(); RebuildProviderGroups(); }
                    catch (SecretStoreException exception) { SetProviderStatus(true, exception.Message); }
                };
                ProviderGroupList.Children.Add(retry);
            }
        }
    }

    /// <summary>
    /// The line that names where keys actually go, or <c>null</c> when the tier needs no explaining.
    /// Static and descriptor-driven on purpose: the same function renders the real card and the verification
    /// hook, so an assertion about the file tier's wording is an assertion about what the page would show.
    /// </summary>
    private static Control? BuildSecretBackendLine(SecretStoreDescriptor backend)
    {
        if (backend.DegradedReason is { Length: > 0 } degraded)
        {
            return new TextBlock
            {
                Text = HubStrings.Get("AuthSecretBackendDegraded") + degraded,
                Classes = { "danger" },
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Tag = SectionTags.SecretBackend,
            };
        }

        // Only the file tier explains itself. DPAPI is the promise every Windows install already got, a None
        // descriptor already surfaces through the auth dialog's own refusal, and repeating either here would be
        // a second label for information the screen carries once already.
        if (backend.Kind is not (SecretStoreKind.EncryptedFile or SecretStoreKind.Keychain)) return null;

        return new TextBlock
        {
            Text = HubStrings.Get(backend.Kind == SecretStoreKind.Keychain ? "AuthSecretBackendKeychain" : "AuthSecretBackendFile"),
            Classes = { "muted" },
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Tag = SectionTags.SecretBackend,
        };
    }

    /// <summary>
    /// One provider group: a collapsed one-line header by default, or the in-place edit draft when the pencil is
    /// pressed. The model section is shown in <b>both</b> states — collapsing hides the edit form, not the
    /// model list, because the list is what a person glances at to answer "what can I call here?".
    ///
    /// <para>There is deliberately no "browse but not edit" expanded state: the only reason to open a provider
    /// is to change it, so the pencil opens the draft directly and a stale read-only layout never has to be kept
    /// in sync with the draft.</para>
    /// </summary>
    private Control BuildProviderGroup(ModelProvider provider)
    {
        var editing = _editingProviderId == provider.Id;
        var content = new StackPanel { Spacing = 12 };

        content.Children.Add(editing ? BuildEditDraft(provider) : BuildCollapsedHeader(provider));

        // Identity row is separated from the model list by a hairline, so the card reads as two bands.
        content.Children.Add(new Border
        {
            Height = 1,
            Background = BrushOrNull("Hub.BorderSubtle"),
            Tag = SectionTags.ProviderHeaderDivider,
            Margin = new Thickness(0, 2),
        });

        // The model section is present in both states; only the edit form is gated on the draft.
        content.Children.Add(BuildModelSection(provider));

        if (provider.IsAcp && BuildAcpIssueRow(provider) is { } acpIssue)
        {
            content.Children.Add(acpIssue);
        }

        if (!provider.CanAuthenticate && !provider.IsAcp)
        {
            content.Children.Add(new TextBlock
            {
                Text = HubStrings.Get("ProviderNoCredential"),
                Classes = { "muted" },
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Tag = SectionTags.NoCredential,
            });
        }

        if (provider.Affiliate)
        {
            content.Children.Add(BuildAffiliateSection(provider));
        }

        // Outlined card: the list of providers has to read as a list. Tag stays the provider id so the
        // self-check can find the group by id.
        return new Border
        {
            Classes = { "provider-card" },
            Tag = provider.Id,
            Child = content,
        };
    }

    /// <summary>
    /// The collapsed one-line header: name (with source/current/disabled pills), the auth status mark, the
    /// state-dependent auth action, and the always-visible pencil and trash icons.
    /// </summary>
    private Control BuildCollapsedHeader(ModelProvider provider)
    {
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock
        {
            Text = provider.Name,
            FontWeight = FontWeight.SemiBold,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        title.Children.Add(Pill(
            HubStrings.Get(provider.IsCustom ? "ProviderCustomTag" : "ProviderBuiltInTag"),
            brush: null));

        if (!provider.Enabled)
        {
            title.Children.Add(Pill(HubStrings.Get("ProviderDisabledTag"),
                BrushOrNull("Hub.DangerBorder"), BrushOrNull("Hub.DangerText")));
        }
        else if (_chat?.ActiveProvider?.Id == provider.Id)
        {
            title.Children.Add(Pill(HubStrings.Get("ProviderInUse"), BrushOrNull("Hub.AccentSoft"),
                BrushOrNull("Hub.TextOnAccent")));
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // Status mark is always painted: green + words when callable, grey + words otherwise. Colour never
        // carries the state alone.
        actions.Children.Add(BuildLinkedStatusMark(provider));

        // The single auth control. Its label is the state: 鉴权 when not linked, 断开鉴权 when linked.
        // Method inputs never live on this page — the button opens the bound method's dialog.
        if (provider.CanAuthenticate)
        {
            var linked = IsLinked(provider);
            var auth = BuildHeaderAction(HubStrings.Get(linked ? "DisconnectProvider" : "Authenticate"));
            auth.Tag = SectionTags.AuthButton;
            auth.Click += async (_, _) =>
            {
                if (linked) await DisconnectProviderAsync(provider);
                else await AuthenticateProviderAsync(provider);
            };
            actions.Children.Add(auth);
            if (provider.IsOpenAiOAuth && provider.Credential?.Secret is not null && !linked)
            {
                var clear = BuildHeaderAction(HubStrings.Get("DisconnectProvider"));
                clear.Click += async (_, _) => await DisconnectProviderAsync(provider);
                actions.Children.Add(clear);
            }
            if (provider.IsOpenAiPlan && provider.Credential is { } planCredential)
            {
                var resume = BuildHeaderAction(HubStrings.Get("OpenAiResumePlan"));
                resume.Click += (_, _) => { planCredential.PlanUsagePaused = false; resume.IsVisible = false; };
                resume.IsVisible = planCredential.PlanUsagePaused;
                actions.Children.Add(resume);
                actions.AttachedToVisualTree += (_, _) => resume.IsVisible = planCredential.PlanUsagePaused;
            }
            if (provider.IsOpenAiPlan && linked && !OpenAiTokens.Decode(provider.Credential!.Secret!).HasPlanUsage)
            {
                var enable = BuildHeaderAction(HubStrings.Get("OpenAiEnablePlan"));
                enable.Click += async (_, _) => await SignInAsync(provider, enable);
                actions.Children.Add(enable);
            }
        }

        if (provider.IsAcp)
        {
            var acpState = EffectiveAcpState(provider);
            if (acpState == AcpProbeStates.Ready)
            {
                if (provider.AcpStatus?.SupportsLogout == true)
                {
                    var disconnect = BuildHeaderAction(HubStrings.Get("DisconnectProvider"));
                    disconnect.Tag = SectionTags.AuthButton;
                    disconnect.Click += async (_, _) => await DisconnectAcpAsync(provider, disconnect);
                    actions.Children.Add(disconnect);
                }
            }
            else if (acpState != AcpProbeStates.MissingCli)
            {
                var signIn = BuildHeaderAction(HubStrings.Get("Authenticate"));
                signIn.Tag = SectionTags.AuthButton;
                signIn.IsEnabled = acpState != AcpCheckingState;
                signIn.Click += async (_, _) => await SignInAcpAsync(provider, signIn);
                actions.Children.Add(signIn);
            }
        }

        if (provider.IsCustom || provider.IsAcp || provider.EditablePresetBaseUrl is not null)
        {
            var edit = new Button
            {
                Content = BuildEditIcon(),
                Classes = { "quiet", "icon-square" },
                VerticalAlignment = VerticalAlignment.Center,
                Tag = SectionTags.EditProvider,
            };
            var editLabel = HubStrings.Get("EditProvider");
            ToolTip.SetTip(edit, editLabel);
            Avalonia.Automation.AutomationProperties.SetName(edit, editLabel);
            edit.Click += (_, _) => OpenEditDraft(provider);
            actions.Children.Add(edit);
        }

        var remove = new Button
        {
            Content = BuildRemoveIcon(),
            Classes = { "quiet", "icon-square" },
            VerticalAlignment = VerticalAlignment.Center,
            Tag = SectionTags.RemoveProvider,
        };
        ToolTip.SetTip(remove, HubStrings.Get("RemoveProviderIcon"));
        remove.Click += async (_, _) => await RemoveProviderAsync(provider);
        actions.Children.Add(remove);

        // The wire this provider's model is sent on, under the name: the one place a claim about the endpoint
        // becomes visible before a 400 has to explain it. The value comes from ChatClientFactory, not from a copy
        // of the rule here — a settings row that promises a wire the request will not use is worse than none.
        var heading = new StackPanel { Spacing = 2 };
        heading.Children.Add(title);
        heading.Children.Add(new TextBlock
        {
            Text = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("ProviderWireFormat"),
                AgentWirePath(provider)),
            Classes = { "muted" },
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Tag = SectionTags.Wire,
        });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Classes = { "provider-row" } };
        Grid.SetColumn(heading, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(heading);
        grid.Children.Add(actions);
        return grid;
    }

    /// <summary>
    /// A text action on a provider header: the house compact plate at the 11px a crowded header needs. The
    /// trailing margin the base theme gives every button is zeroed here, because the cluster it lands in
    /// already spaces its children — the doubled gap was what made the row look loose, and the 32px default
    /// floor is what made a two-word label a tall slab beside the square icon plates.
    /// </summary>
    private static Button BuildHeaderAction(string text)
        => new()
        {
            Content = text,
            Classes = { "quiet", "compact" },
            FontSize = 11,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };

    /// <summary>
    /// The path this provider's selected model will be posted to, resolved by the same function the client factory
    /// uses at send time (<c>ChatClientFactory.ProtocolFor</c>) and then turned into the path it is called on.
    /// </summary>
    private static string AgentWirePath(ModelProvider provider)
        => AxmolHub.Agent.ChatClientFactory.PathOf(
            AxmolHub.Agent.ChatClientFactory.ProtocolFor(provider, provider.Model));

    /// <summary>The brush key for a provider's status dot: green when callable, tertiary otherwise.</summary>
    private static string ProviderStatusBrushKey(ModelProvider provider)
        => provider.IsCallReady ? "Hub.Success" : "Hub.TextTertiary";

    /// <summary>
    /// Custom providers share the add form. Editable presets expose only their supported override.
    /// </summary>
    private Control BuildEditDraft(ModelProvider provider)
    {
        if (provider.IsCustom) return BuildCustomProviderDraft(provider);

        var stack = new StackPanel { Spacing = 8, Tag = SectionTags.ProviderDraft };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("EditProviderTitle"),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(Pill(HubStrings.Get("ProviderBuiltInTag"), brush: null));
        titleRow.Children.Add(BuildLinkedStatusMark(provider));
        stack.Children.Add(titleRow);

        var fields = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1*,1*"),
            RowDefinitions = new RowDefinitions("Auto"),
            ColumnSpacing = 12,
        };

        var name = new TextBox { Text = provider.Name, IsReadOnly = true, Classes = { "muted" } };
        fields.Children.Add(BuildField(HubStrings.Get("ProviderName"), name));
        Grid.SetColumn(fields.Children[^1], 0);
        Grid.SetRow(fields.Children[^1], 0);

        TextBox? baseUrl = null;
        TextBox? acpCommand = null;
        if (provider.IsAcp)
        {
            acpCommand = new TextBox
            {
                Text = provider.AcpCommandOverride ?? "",
                PlaceholderText = provider.Acp?.Command ?? "",
            };
            fields.Children.Add(BuildField(
                HubStrings.Get("ProviderAcpCommand"),
                acpCommand,
                HubStrings.Get("ProviderAcpCommandHint")));
        }
        else
        {
            baseUrl = new TextBox
            {
                Text = provider.BaseUrlOverride ?? "",
                PlaceholderText = provider.EditablePresetBaseUrl ?? "",
            };
            fields.Children.Add(BuildField(
                HubStrings.Get("ProviderBaseUrl"), baseUrl, HubStrings.Get("ProviderPresetBaseUrlHint")));
        }
        Grid.SetColumn(fields.Children[^1], 1);
        Grid.SetRow(fields.Children[^1], 0);

        stack.Children.Add(fields);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var cancel = new Button { Content = HubStrings.Get("Cancel"), Classes = { "compact", "quiet" }, Margin = new Thickness(0) };
        cancel.Click += (_, _) => CloseDraft();
        var save = new Button { Content = HubStrings.Get("Save"), Classes = { "compact", "primary" }, Margin = new Thickness(0), IsDefault = true };
        save.Click += (_, _) => CommitEditDraft(provider, baseUrl?.Text ?? "", acpCommand is null ? null : acpCommand.Text ?? "");
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        stack.Children.Add(buttons);

        return stack;
    }

    /// <summary>Wraps one full-width labelled field in a provider draft.</summary>
    private static Control BuildField(string label, Control box, string? hint = null)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Classes = { "muted" },
            FontSize = 11,
        });
        stack.Children.Add(box);
        if (hint is not null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                Classes = { "muted" },
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return stack;
    }

    /// <summary>The linked-state mark in words + glyph, the three states the dot compresses into colour.</summary>
    private Control BuildLinkedStatusMark(ModelProvider provider)
    {
        if (provider.IsAcp)
        {
            var acpState = EffectiveAcpState(provider);
            var acpReady = acpState == AcpProbeStates.Ready;
            var acpStatus = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            acpStatus.Children.Add(acpReady ? BuildCheckIcon() : BuildUnlinkedIcon());
            var acpLabel = new TextBlock
            {
                Text = HubStrings.Get(acpState switch
                {
                    AcpProbeStates.MissingCli => "AcpStatusMissingCli",
                    AcpProbeStates.Ready => "ProviderConnected",
                    AcpCheckingState => "AcpStatusChecking",
                    "detected" => "AcpStatusDetected",
                    _ => "ProviderNotConnected",
                }),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            acpLabel.Bind(TextBlock.ForegroundProperty,
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                    acpReady ? "Hub.Success" : "Hub.TextTertiary"));
            acpStatus.Children.Add(acpLabel);
            return acpStatus;
        }

        var linked = IsLinked(provider);
        var keyless = !provider.CanAuthenticate;
        var authenticated = !provider.NeedsOpenAiRelogin && (keyless || linked);

        var status = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.Children.Add(authenticated ? BuildCheckIcon() : BuildUnlinkedIcon());

        var label = new TextBlock
        {
            Text = HubStrings.Get(
                provider.NeedsOpenAiRelogin ? "OpenAiLegacyRelogin"
                    : linked ? "ProviderConnected"
                    : keyless ? "ProviderKeylessReady"
                    : "ProviderNotConnected"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(TextBlock.ForegroundProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
                authenticated ? "Hub.Success" : "Hub.TextTertiary"));
        status.Children.Add(label);
        return status;
    }

    private Control BuildAddProviderDraft() => BuildCustomProviderDraft();

    /// <summary>One custom endpoint form for adding and editing, with a full-width row per setting.</summary>
    private Control BuildCustomProviderDraft(ModelProvider? provider = null)
    {
        var stack = new StackPanel
        {
            Spacing = 12,
            Tag = provider is null ? SectionTags.AddProviderDraft : SectionTags.ProviderDraft,
        };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = HubStrings.Get(provider is null ? "AddCustomProvider" : "EditProviderTitle"),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (provider is not null)
            titleRow.Children.Add(BuildLinkedStatusMark(provider));
        stack.Children.Add(titleRow);

        var name = new TextBox
        {
            Name = "ProviderDraftName",
            Tag = SectionTags.AddDraftName,
            Text = provider?.Name,
            PlaceholderText = HubStrings.Get("ProviderDisplayNameHint"),
        };
        var baseUrl = new TextBox
        {
            Name = "ProviderDraftBaseUrl",
            Tag = SectionTags.AddDraftBaseUrl,
            Text = provider?.BaseUrl,
            PlaceholderText = "https://api.example.com/v1",
        };
        var selectedProtocol = provider is null ? ModelProtocols.Chat
            : AxmolHub.Agent.ChatClientFactory.ProtocolFor(provider, provider.Model);
        var wire = new ComboBox
        {
            Name = "ProviderDraftWire",
            Tag = SectionTags.AddDraftWire,
            SelectedIndex = selectedProtocol switch
            {
                ModelProtocols.Chat => 0,
                ModelProtocols.Responses => 1,
                ModelProtocols.Messages => 2,
                ModelProtocols.Gemini => 3,
                _ => -1,
            },
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = HubStrings.Get("ProviderWireChat"), Tag = ModelProtocols.Chat },
                new ComboBoxItem { Content = HubStrings.Get("ProviderWireResponses"), Tag = ModelProtocols.Responses },
                new ComboBoxItem { Content = HubStrings.Get("ProviderWireMessages"), Tag = ModelProtocols.Messages },
                new ComboBoxItem { Content = HubStrings.Get("ProviderWireGemini"), Tag = ModelProtocols.Gemini },
            },
        };
        var apiKey = new TextBox
        {
            Name = "ProviderDraftKey",
            Tag = SectionTags.AddDraftKey,
            PasswordChar = '•',
            PlaceholderText = provider is null ? "sk-…" : "Replace key",
            Classes = { "password" },
        };
        var customHeaders = new TextBox
        {
            Name = "ProviderDraftHeaders",
            Tag = SectionTags.AddDraftHeaders,
            Text = provider?.CustomHeaders.Count > 0 ? JsonSerializer.Serialize(provider.CustomHeaders) : "",
            PlaceholderText = "{}",
        };

        stack.Children.Add(BuildField(HubStrings.Get("ProviderName"), name, HubStrings.Get("ProviderDisplayNameHint")));
        stack.Children.Add(BuildField(HubStrings.Get("ProviderBaseUrl"), baseUrl, HubStrings.Get("ProviderBaseUrlHint")));
        stack.Children.Add(BuildField(HubStrings.Get("ProviderWireApi"), wire, HubStrings.Get("ProviderWireApiHint")));
        stack.Children.Add(BuildField(HubStrings.Get("ProviderApiKeyOptional"), apiKey,
            HubStrings.Get(provider is null ? "ProviderApiKeyHint" : "ProviderApiKeyEditHint")));
        stack.Children.Add(BuildField(HubStrings.Get("ProviderCustomHeaders"), customHeaders, HubStrings.Get("ProviderCustomHeadersHint")));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var cancel = new Button { Content = HubStrings.Get("Cancel"), Classes = { "compact", "quiet" }, Margin = new Thickness(0) };
        cancel.Click += (_, _) => CloseDraft();
        var save = new Button
        {
            Content = HubStrings.Get(provider is null ? "AddProviderAction" : "Save"),
            Classes = { "compact", "primary" },
            Margin = new Thickness(0),
            IsDefault = true,
            Tag = SectionTags.AddDraftSave,
        };
        save.Click += async (_, _) =>
        {
            if (provider is null)
            {
                _addProviderCommitTask = CommitCustomProviderDraft(null, name, baseUrl, wire, apiKey, customHeaders);
                await _addProviderCommitTask;
            }
            else
            {
                await CommitCustomProviderDraft(provider, name, baseUrl, wire, apiKey, customHeaders);
            }
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        stack.Children.Add(buttons);

        void RefreshDraft()
        {
            var problem = ChatWorkspace.ValidateDraft(name.Text ?? "", baseUrl.Text ?? "", customHeaders.Text);
            if (problem is null && wire.SelectedItem is not ComboBoxItem { Tag: string })
                problem = "ProviderWireApiInvalid";
            save.IsEnabled = problem is null;
            var entered = !string.IsNullOrWhiteSpace(name.Text) || !string.IsNullOrWhiteSpace(baseUrl.Text)
                          || !string.IsNullOrWhiteSpace(customHeaders.Text);
            if (problem is not null && entered)
                SetProviderStatus(true, HubStrings.Get(problem));
            else
                SetProviderStatus(false, "");
        }

        name.TextChanged += (_, _) => RefreshDraft();
        baseUrl.TextChanged += (_, _) => RefreshDraft();
        customHeaders.TextChanged += (_, _) => RefreshDraft();
        wire.SelectionChanged += (_, _) => RefreshDraft();
        RefreshDraft();
        return stack;
    }

    private async Task CommitCustomProviderDraft(
        ModelProvider? provider,
        TextBox name,
        TextBox baseUrl,
        ComboBox wire,
        TextBox apiKey,
        TextBox customHeaders)
    {
        if (_chat is null) return;
        if (!ChatProviderCoordinator.TryParseCustomHeaders(customHeaders.Text, out var parsedHeaders))
        {
            SetProviderStatus(true, HubStrings.Get("ProviderCustomHeadersInvalid"));
            return;
        }

        if (wire.SelectedItem is not ComboBoxItem { Tag: string protocol })
        {
            SetProviderStatus(true, HubStrings.Get("ProviderWireApiInvalid"));
            return;
        }
        var secret = string.IsNullOrWhiteSpace(apiKey.Text) ? null : apiKey.Text;
        ModelProvider? created;
        try
        {
            if (provider is not null)
            {
                if (!_chat.UpdateProvider(provider.Id, name.Text ?? "", baseUrl.Text ?? "", provider.Model,
                        secret, out var editProblem, protocol, parsedHeaders))
                {
                    SetProviderStatus(true, HubStrings.Get(editProblem ?? "ProviderSaveFailed"));
                    return;
                }
                SetProviderStatus(false, HubStrings.Get("ProviderEditSaved"));
                CloseDraft();
                return;
            }

            created = _chat.AddProvider(
                name.Text ?? "", baseUrl.Text ?? "", "", secret, out var problem, protocol, parsedHeaders);
            if (created is null)
            {
                SetProviderStatus(true, HubStrings.Get(problem ?? "ProviderSaveFailed"));
                return;
            }
        }
        catch (Exception ex) when (IsProviderStorageError(ex))
        {
            SetProviderStatus(true, HubStrings.Get("ProviderSaveFailed") + " " + ex.Message);
            return;
        }

        SetProviderStatus(false, HubStrings.Get("ProviderAdded"));
        CloseDraft();
        // Let the endpoint answer whether it needs a key. A failed catalog request leaves the provider saved.
        await RefreshModelsAsync(created);
    }

    /// <summary>
    /// Whether a provider counts as linked: it has a saved credential <b>whose secret is really there</b>.
    ///
    /// <para>Source-agnostic by design. The account model made a pasted key and a browser sign-in the same
    /// shape, so asking "how did this credential arrive?" here would undo that — and would show "not
    /// connected" for a provider that plainly works.</para>
    ///
    /// <para>The secret rather than the record is what the mark claims. A credential is a row in
    /// <c>credentials.json</c>; the key itself lives in the OS store and is read back at load, and when that read
    /// comes up empty the provider cannot be called. Showing 已鉴权 for that state made the settings page and the
    /// conversation disagree — the row said connected, the send answered "authenticate first".</para>
    /// </summary>
    private bool IsLinked(ModelProvider provider)
        => !provider.NeedsOpenAiRelogin && _chat?.CredentialFor(provider.Id)?.HasSecret == true;

    /// <summary>Opens the edit draft for a provider, replacing its collapsed header. Any model draft goes
    /// away with it: one draft at a time is what makes the page-wide flags readable, and Cancel/Save close
    /// both regardless of which form was pressed.</summary>
    private void OpenEditDraft(ModelProvider provider)
    {
        _editingProviderId = provider.Id;
        _addingProvider = false;
        ClearModelDraft();
        RebuildProviderGroups();
    }

    private void ClearModelDraft()
    {
        _modelDraftProviderId = null;
        _editingModelName = null;
        _modelDraftRow = null;
    }

    /// <summary>
    /// Closes every open draft and applies any deferred rebuild. Called on cancel, save, Escape, and — from
    /// <see cref="Reload"/> — before a language-switch rebuild that must discard the draft.
    ///
    /// <para>A close is only observable through a rebuild: <see cref="BuildProviderGroup"/> swaps the draft
    /// for the collapsed header purely from the flags, so returning without one would leave the form on
    /// screen after cancel or save. The deferred reload rides the same pass.</para>
    /// </summary>
    private void CloseDraft()
    {
        var wasOpen = DraftOpen;
        _editingProviderId = null;
        _addingProvider = false;
        ClearModelDraft();
        if (wasOpen || _pendingReload)
        {
            _pendingReload = false;
            AddProviderButton.Content = HubStrings.Get("AddProvider");
            RebuildProviderGroups();
        }
    }

    /// <summary>
    /// Applies the built-in edit draft without touching its stored credential. Custom endpoints use
    /// <see cref="CommitCustomProviderDraft"/> for their additional fields.
    /// </summary>
    private void CommitEditDraft(ModelProvider provider, string baseUrl, string? acpCommand)
    {
        if (_chat is null) return;

        // Keep the existing default-model name; this page no longer edits it.
        if (!_chat.UpdateProvider(provider.Id, provider.Name, baseUrl, provider.Model, "", out var problem,
                acpCommandOverride: acpCommand))
        {
            SetProviderStatus(true, HubStrings.Get(problem ?? "ProviderSaveFailed"));
            return;
        }
        SetProviderStatus(false, HubStrings.Get("ProviderEditSaved"));
        CloseDraft();
        if (provider.IsAcp) StartAcpProbes(onlyUnprobed: true);
    }

    private void SetProviderEnabled(string providerId, bool enabled)
    {
        if (_chat?.SetProviderEnabled(providerId, enabled) == true)
        {
            RebuildProviderGroups();
        }
    }


    /// <summary>
    /// The enabled model sub-list. Always rendered, even before authentication, so a person can add a model
    /// by hand. Configured opt-outs appear only in the catalog and can be enabled again there.
    ///
    /// <para>The header states only the model count. Which model a conversation runs is not this page's job.</para>
    /// </summary>
    private Control BuildModelSection(ModelProvider provider)
    {
        // Tagged so the self-check can find this section by role instead of by position: an index-based walk
        // silently reads the wrong node the moment the layout gains a row, and then reports a failure that
        // has nothing to do with what broke.
        var section = new StackPanel { Spacing = 6, Tag = SectionTags.Models };
        var enabledModels = provider.Models.Where(model => model.Enabled).ToList();

        // A long list starts collapsed, but a draft opened in it forces it back open: a form folded into a
        // hidden container is a form nobody can fill or cancel, and while it is "open" the deferred rebuild
        // never runs either.
        var expanded = enabledModels.Count <= 10 || _modelDraftProviderId == provider.Id;
        var listContent = new StackPanel { Spacing = 6, IsVisible = expanded, Tag = SectionTags.ModelList };
        var toggleContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var disclosure = new Avalonia.Controls.Shapes.Path
        {
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M6 9L12 15L18 9"),
            Stroke = BrushOrNull("Hub.TextSecondary"),
            StrokeThickness = 1.8,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new RotateTransform(expanded ? 180 : 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        disclosure.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextSecondary"));
        toggleContent.Children.Add(disclosure);

        var toggleText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        toggleText.Children.Add(new TextBlock
        {
            Text = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                HubStrings.Get("ModelsCount"),
                enabledModels.Count),
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
        });
        toggleContent.Children.Add(toggleText);

        // The dedicated collapse-header ControlTheme, not Fluent's default: Fluent paints a :checked
        // ToggleButton with a full accent slab from inside its own template, which no style setter or local
        // Background value could remove (observed on the screenshot). Replacing the theme removes the slab
        // at the source and keeps the header a quiet text row with a hover surface. TryFindResource, not the
        // Resources indexer: the indexer does not walk merged dictionaries, so the key lives in the
        // HubControls include and the indexer returns null — a silent fall-back to the accent slab.
        object? collapseHeaderThemeRaw = null;
        Application.Current?.TryFindResource("HubCollapseHeader", null, out collapseHeaderThemeRaw);
        var collapseHeaderTheme = collapseHeaderThemeRaw as ControlTheme;
        var toggle = new ToggleButton
        {
            Content = toggleContent,
            Theme = collapseHeaderTheme as ControlTheme,
            IsChecked = expanded,
            Padding = new Thickness(4, 2),
            Margin = new Thickness(-4, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = SectionTags.ToggleModelList,
        };
        ToolTip.SetTip(toggle, HubStrings.Get("ToggleModelList"));
        toggle.IsCheckedChanged += (_, _) =>
        {
            expanded = toggle.IsChecked == true;
            listContent.IsVisible = expanded;
            disclosure.RenderTransform = new RotateTransform(expanded ? 180 : 0);
        };

        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        heading.Children.Add(toggle);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var catalog = new Button
        {
            Content = BuildSearchIcon(),
            Classes = { "quiet", "icon-square" },
            VerticalAlignment = VerticalAlignment.Center,
            Tag = SectionTags.ModelCatalog,
        };
        ToolTip.SetTip(catalog, HubStrings.Get("OpenModelCatalog"));
        ToolTip.SetServiceEnabled(catalog, !_modelCatalogOpen);
        ToolTip.AddToolTipOpeningHandler(catalog, (_, e) => e.Cancel = _modelCatalogOpen);
        catalog.Click += async (_, _) => await OpenModelCatalogAsync(provider, catalog);
        actions.Children.Add(catalog);

        var add = new Button
        {
            Content = BuildAddIcon(),
            Classes = { "quiet", "icon-square" },
            VerticalAlignment = VerticalAlignment.Center,
            Tag = SectionTags.AddModelButton,
        };
        ToolTip.SetTip(add, HubStrings.Get("AddModel"));
        add.Click += async (_, _) => await AddModelAsync(provider);
        actions.Children.Add(add);

        // Rightmost: the one action that empties the list. Disabled rather than hidden when there is
        // nothing to remove, so the toolbar keeps a stable shape across empty and populated states.
        var removeAll = new Button
        {
            Content = BuildClearListIcon(),
            Classes = { "quiet", "icon-square" },
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = enabledModels.Count > 0,
            Tag = SectionTags.RemoveAllModels,
        };
        ToolTip.SetTip(removeAll, HubStrings.Get("ModelsRemoveAll"));
        removeAll.Click += async (_, _) => await RemoveAllModelsAsync(provider);
        actions.Children.Add(removeAll);

        Grid.SetColumn(actions, 1);
        heading.Children.Add(actions);
        section.Children.Add(heading);

        // The model draft belongs only to its provider — without the id gate every group would render a copy.
        // Add drafts lead the list; an edit draft replaces its model row in place. _modelDraftProviderId answers
        // "whose model draft is this"; it is not _editingProviderId, which owns the provider edit form.
        var modelDraftOpen = _modelDraftProviderId == provider.Id;
        if (enabledModels.Count == 0 && !modelDraftOpen)
        {
            // Empty state is one quiet line. The toolbar already carries ＋ 手动添加 and 🔍 浏览目录 —
            // a second 「添加模型」 or an auth CTA here would be the same actions twice. Unauthenticated
            // providers say what to do; the header 鉴权 button is the only entry, and a successful auth
            // fetches the catalog by itself.
            var empty = new StackPanel { Spacing = 8, Tag = SectionTags.ModelsEmpty };
            empty.Children.Add(new TextBlock
            {
                Text = (provider.IsAcp
                        ? EffectiveAcpState(provider) == AcpProbeStates.Ready
                        : IsLinked(provider) || !provider.RequiresCredential)
                    ? HubStrings.Get("NoEnabledModels")
                    : HubStrings.Get("ModelsAuthHint"),
                Classes = { "muted" },
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });

            listContent.Children.Add(empty);
            section.Children.Add(listContent);
            return section;
        }

        var editingModel = modelDraftOpen && _editingModelName is not null;
        if (modelDraftOpen && !editingModel)
        {
            listContent.Children.Add(_modelDraftRow ??= BuildModelDraftRow(provider));
        }

        foreach (var model in enabledModels)
        {
            if (editingModel && string.Equals(model.Name, _editingModelName, StringComparison.OrdinalIgnoreCase))
            {
                listContent.Children.Add(_modelDraftRow ??= BuildModelDraftRow(provider));
                continue;
            }

            listContent.Children.Add(BuildModelRow(provider, model));
        }

        section.Children.Add(listContent);
        return section;
    }

    /// <summary>The add/edit-model draft row. Adds appear at the start of the list; edits replace the selected
    /// model row in place. Edits keep context and reasoning changes in a draft until Save.</summary>
    private Control BuildModelDraftRow(ModelProvider provider)
    {
        var stack = new StackPanel { Spacing = 4, Tag = SectionTags.ModelDraft };

        var editing = _editingModelName is not null;
        var name = editing ? _editingModelName! : "";

        var input = new TextBox
        {
            Text = name,
            IsReadOnly = editing,
            PlaceholderText = HubStrings.Get("ModelNamePlaceholder"),
        };
        if (editing) input.Classes.Add("muted");
        // The input joins the tree only through the inline row below — adding it to the stack here as well
        // gave it a second parent and threw "already has a visual parent" mid-rebuild, which is what froze
        // the settings card on the first pencil press.

        // The token field is built here but appended after the row, so the stack reads name-row first and
        // the context-window field second (the docstring's "second field").
        Control? tokensField = null;
        Control? reasoningField = null;
        Func<List<string>?>? reasoningDraft = null;
        TextBox? tokens = null;
        if (editing)
        {
            var (current, _, _) = _chat!.ContextWindowFor(provider.Id, name);
            tokens = new TextBox
            {
                Text = current.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            tokensField = BuildField(HubStrings.Get("ModelContextEditHint"), tokens);
            reasoningField = BuildReasoningDraft(provider, name, out reasoningDraft);
        }

        // Single-line fields and buttons share the theme's control height. A grid stretches the buttons
        // to the input's row edge without adding per-control heights or padding overrides.
        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        var cancel = new Button
        {
            Content = HubStrings.Get("Cancel"),
            Classes = { "quiet" },
            MinWidth = 72,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        cancel.Click += (_, _) => CloseDraft();
        var confirm = new Button
        {
            Content = HubStrings.Get(editing ? "Save" : "Add"),
            Classes = { "primary" },
            IsDefault = true,
            MinWidth = 72,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        confirm.Click += (_, _) =>
        {
            if (editing) CommitModelEditDraft(provider, name, tokens!, reasoningDraft!());
            else CommitModelDraft(provider, input);
        };
        // Both buttons land in column 0 unless told otherwise: a Grid stacks overlapping children there, so the
        // later-added "保存" painted straight over "取消" and the row looked as if the cancel had been deleted.
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        Grid.SetColumn(cancel, 0);
        Grid.SetColumn(confirm, 1);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        // The TextBox theme carries a 6px top margin — the gap a field wants under the label above it. This
        // row has no label above it, so the margin only pushed the input's box 3px below the buttons' centre.
        input.Margin = new Thickness(0);
        buttons.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(input, 0);
        Grid.SetColumn(buttons, 1);
        row.Children.Add(input);
        row.Children.Add(buttons);

        stack.Children.Add(row);
        if (tokensField is not null) stack.Children.Add(tokensField);
        if (reasoningField is not null) stack.Children.Add(reasoningField);
        return stack;
    }

    private Control BuildReasoningDraft(ModelProvider provider, string name, out Func<List<string>?> readDraft)
    {
        var model = provider.Models.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        var detected = ModelCatalog.DetectedReasoningEfforts(provider, name).ToList();
        var selected = new List<string>(model?.ReasoningEfforts ?? detected);
        var mode = new ComboBox
        {
            Name = "ModelReasoningMode",
            ItemsSource = new[] { HubStrings.Get("ModelReasoningDetected"), HubStrings.Get("ModelReasoningCustom") },
            SelectedIndex = model?.ReasoningEfforts is null ? 0 : 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var choices = new WrapPanel { Name = "ModelReasoningChoices" };
        var preview = new TextBlock { Name = "ModelReasoningPreview", TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };
        var levels = new[] { "low", "medium", "high", "xhigh", "max", "ultra" };
        void Refresh()
        {
            choices.IsVisible = mode.SelectedIndex == 1;
            var active = mode.SelectedIndex == 1 ? selected : detected;
            preview.Text = active.Count > 0 ? string.Join(" → ", active) : HubStrings.Get("ChatReasoningUnavailable");
        }
        foreach (var level in levels)
        {
            var checkbox = new CheckBox
            {
                Content = level,
                Name = "ModelReasoning_" + level,
                IsChecked = selected.Contains(level),
                Margin = new Thickness(0, 0, 16, 0),
            };
            checkbox.IsCheckedChanged += (_, _) =>
            {
                if (checkbox.IsChecked == true && !selected.Contains(level))
                {
                    var index = selected.FindIndex(item => Array.IndexOf(levels, item) > Array.IndexOf(levels, level));
                    selected.Insert(index < 0 ? selected.Count : index, level);
                }
                else if (checkbox.IsChecked != true) selected.Remove(level);
                Refresh();
            };
            choices.Children.Add(checkbox);
        }
        var restore = new Button { Content = HubStrings.Get("ModelReasoningRestore"), Classes = { "quiet" } };
        restore.Click += (_, _) => mode.SelectedIndex = 0;
        mode.SelectionChanged += (_, _) => Refresh();
        readDraft = () => mode.SelectedIndex == 1 ? new List<string>(selected) : null;
        var fields = new StackPanel { Spacing = 6 };
        fields.Children.Add(mode);
        fields.Children.Add(choices);
        fields.Children.Add(preview);
        fields.Children.Add(restore);
        Refresh();
        return BuildField(HubStrings.Get("ModelReasoningLevels"), fields);
    }

    private void CommitModelDraft(ModelProvider provider, TextBox input)
    {
        if (_chat is null) return;

        var name = input.Text ?? "";
        if (name.Trim().Length == 0)
        {
            SetProviderStatus(true, HubStrings.Get("ModelNameRequired"));
            return;
        }

        if (_chat.AddModel(provider.Id, name) is null)
        {
            SetProviderStatus(true, HubStrings.Get("ModelDuplicated"));
            return;
        }

        SetProviderStatus(false, HubStrings.Get("ModelAdded"));
        CloseDraft();
    }

    /// <summary>Opens the configuration draft for a model (the pencil on a model row). It writes the
    /// <b>model</b>-draft id only — the group's header stays collapsed.</summary>
    private void OpenModelEditDraft(ModelProvider provider, ProviderModel model)
    {
        ClearModelDraft();
        _modelDraftProviderId = provider.Id;
        _editingModelName = model.Name;
        RebuildProviderGroups();
    }

    private void CommitModelEditDraft(ModelProvider provider, string name, TextBox tokens, List<string>? efforts)
    {
        if (_chat is null) return;
        if (efforts is { Count: 0 })
        {
            SetProviderStatus(true, HubStrings.Get("ModelReasoningRequired"));
            return;
        }

        int? parsed = null;
        if (int.TryParse((tokens.Text ?? "").Trim(), out var value) && value > 0)
        {
            parsed = value;
        }

        if (!_chat.SetModelReasoningEfforts(provider.Id, name, efforts))
        {
            SetProviderStatus(true, HubStrings.Get("ModelMissing"));
            return;
        }
        _chat.SetModelContextTokens(provider.Id, name, parsed);
        SetProviderStatus(false, HubStrings.Get("ProviderEditSaved"));
        CloseDraft();
    }

    /// <summary>
    /// Whether the provider's model catalog may be fetched.
    ///
    /// <para>True for a provider that needs no credential or one that holds a credential. False for a provider
    /// that needs one and does not have it — the request would come back 401.</para>
    ///
    /// <para>Lives here rather than in <see cref="ChatWorkspace"/> because it is a <b>presentation</b>
    /// decision: the fetch itself is legal without a key (the endpoint decides), and a future caller that
    /// wants to try anyway should not have to fight a UI-layer guard.</para>
    /// </summary>
    private bool CanListModels(ModelProvider provider)
        => provider.IsAcp
            ? EffectiveAcpState(provider) != AcpProbeStates.MissingCli
            : !provider.RequiresCredential || IsLinked(provider);

    /// <summary>
    /// The window this model is treated as having, stated once as a number. Where that number came from lives in
    /// the tooltip, not in a suffix: the same source tag already rides the chat's usage line, so repeating it
    /// here would say one thing twice on a page that is only explaining a capability.
    ///
    /// <para>There is deliberately <b>no</b> box on this row. The one it replaces parsed on <c>TextChanged</c>
    /// and wrote through <see cref="ChatWorkspace.SetModelContextTokens"/>, whose <c>Changed</c> event rebuilds
    /// every provider group — so the first keystroke tore down the very text box being typed in. A number that
    /// is wrong is corrected in <c>ai/providers.json</c>, which is what the tooltip now names; the model
    /// property and its precedence in <see cref="ContextBudget"/> are untouched, so that file remains a real
    /// path rather than a documented-looking one.</para>
    /// </summary>
    private Control BuildModelContextRow(ModelProvider provider, ProviderModel model)
    {
        var (tokens, _, source) = _chat!.ContextWindowFor(provider.Id, model.Name);
        var line = new TextBlock
        {
            Classes = { "muted" },
            VerticalAlignment = VerticalAlignment.Center,
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("ModelContextFormat"), tokens.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
            Tag = SectionTags.ModelContext,
        };
        ToolTip.SetTip(line, string.Format(System.Globalization.CultureInfo.CurrentCulture,
            HubStrings.Get("ModelContextSourceHint"), HubStrings.Get(ContextBudget.SourceLabelKey(source))));
        return line;
    }

    private Control BuildModelRow(ModelProvider provider, ProviderModel model)
    {
        // List membership is the activation set: every row here is selectable in a conversation. No enable
        // toggle and no "in use" marker — those answered a question this page does not ask.
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = model.Name,
            VerticalAlignment = VerticalAlignment.Center,
        });
        text.Children.Add(BuildModelContextRow(provider, model));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "reveal" },
        };

        // Model capabilities are configured here; the composer only chooses a tier from this configuration.
        var edit = new Button
        {
            Content = BuildEditIcon(),
            Classes = { "quiet", "icon-square" },
        };
        ToolTip.SetTip(edit, HubStrings.Get("ModelEditTitle"));
        edit.Click += (_, _) => OpenModelEditDraft(provider, model);
        actions.Children.Add(edit);

        var remove = new Button
        {
            Content = BuildRemoveIcon(),
            Classes = { "quiet", "icon-square" },
        };
        ToolTip.SetTip(remove, HubStrings.Get("ModelRemove"));
        remove.Click += async (_, _) => await RemoveModelAsync(provider, model);
        actions.Children.Add(remove);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        // Outlined card so the model list reads as a list; the fill is Hub.Surface (bound, not a captured
        // null brush). Hover only lifts the fill.
        var row = new Border
        {
            Padding = new Thickness(12, 4),
            Tag = SectionTags.ModelRow,
            Classes = { "model-row", "provider-row" },
            Child = grid,
        };
        return row;
    }

    private Control BuildAffiliateSection(ModelProvider provider)
    {
        var stack = new StackPanel { Spacing = 4 };
        var disclosure = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            HubStrings.Get("AffiliateDisclosure"),
            provider.Name);
        _affiliateTextForCheck = disclosure;
        stack.Children.Add(new TextBlock
        {
            Text = disclosure,
            Classes = { "muted" },
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });

        var referral = new Button
        {
            Content = HubStrings.Get("ViewReferral"),
            Classes = { "quiet" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 3),
            FontSize = 11,
        };
        referral.Click += (_, _) => OpenReferral(provider);
        stack.Children.Add(referral);

        var box = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Tag = SectionTags.Affiliate,
            Child = stack,
        };
        // Same reason as the model rows: a static BrushOrNull can capture null before attach.
        box.Bind(Border.BackgroundProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.Surface"));
        return box;
    }

    /// <summary>A small rounded label ("内置", "使用中"), used instead of colour alone to carry meaning.</summary>
    private static Control Pill(string text, IBrush? brush, IBrush? foreground = null)
        => new Border
        {
            Background = brush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = foreground,
            },
        };

    /// <summary>
    /// The remove affordance, drawn rather than typed: a trash outline on a 12×12 canvas. Generated instead of
    /// pulling in an icon font, so the button has no asset dependency and scales cleanly with the theme
    /// foreground.
    /// </summary>
    /// <summary>
    /// The remove affordance, drawn rather than typed: a trash outline on a 12×12 canvas. Generated instead of
    /// pulling in an icon font, so the button has no asset dependency.
    ///
    /// <para>The stroke is taken from the same theme brush the muted text uses: Avalonia's <c>Shape.Stroke</c>
    /// does <b>not</b> inherit <c>Foreground</c> (unlike a <c>Path</c> inside a control template), so leaving
    /// it unset renders nothing at all — a silent blank button, which is exactly the kind of failure this
    /// project's self-checks exist to catch.</para>
    /// </summary>
    private Control BuildRemoveIcon()
    {
        // A trash outline drawn as a single Path geometry. Generated instead of pulling in an icon font or an
        // asset, so the button has no external dependency.
        //
        // The stroke is bound with DynamicResource rather than read once through BrushOrNull: these rows are
        // built inside RebuildProviderGroups, which Reload calls while the page may not yet be attached to a
        // resource host — a one-off lookup returns null there and the icon renders as an invisible shape
        // inside a visible button. A binding re-resolves once the control is attached, and again on a theme
        // switch, which is what the rest of the page relies on.
        var path = new Avalonia.Controls.Shapes.Path
        {
            // Lid, handle, body, two slots.
            Data = Avalonia.Media.Geometry.Parse(
                "M1.5,2.5 H10.5 M4.5,1.2 H7.5 M2.5,2.5 H9.5 V11 H2.5 Z M5,4.8 V8.8 M7,4.8 V8.8"),
            StrokeThickness = 1.2,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextSecondary"));

        return new Viewbox { Width = 12, Height = 12, Child = path };
    }

    /// <summary>
    /// The edit affordance: a pencil outline. Same construction as the other icons — generated geometry, stroke
    /// bound through DynamicResource so it re-resolves on theme/language switch rather than going blank.
    /// </summary>
    private Control BuildEditIcon()
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse(
                "M10.5,2.2 L11.8,3.5 L4.6,10.7 L2.9,11.1 L3.3,9.4 Z M9.4,3.3 L10.7,4.6"),
            StrokeThickness = 1.2,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextSecondary"));
        return new Viewbox { Width = 12, Height = 12, Child = path };
    }

    private Control BuildSearchIcon()
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse(
                "M8,4.75 C8,6.55 6.55,8 4.75,8 C2.95,8 1.5,6.55 1.5,4.75 C1.5,2.95 2.95,1.5 4.75,1.5 C6.55,1.5 8,2.95 8,4.75 M7.25,7.25 L11,11"),
            StrokeThickness = 1.5,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextSecondary"));
        return new Viewbox { Width = 14, Height = 14, Child = path };
    }

    private Control BuildAddIcon()
    {
        var icon = HubActionIcon.Create("Hub.Icon.Plus");
        icon.Width = 14;
        icon.Height = 14;
        icon.StrokeThickness = 1.7;
        return icon;
    }

    /// <summary>
    /// The remove-all icon: a list (three short strokes) crossed by a small ×. A plain trash would read as
    /// "remove this row" — the same glyph the per-row button already uses — so the list-plus-cross shape
    /// carries the "the whole list" meaning. Same construction rules as the other icons: generated geometry,
    /// stroke bound through DynamicResource.
    /// </summary>
    private Control BuildClearListIcon()
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse(
                "M1.5,2.5 H6.5 M1.5,6 H6.5 M1.5,9.5 H6.5 M8,4 L11.5,7.5 M11.5,4 L8,7.5"),
            StrokeThickness = 1.4,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextSecondary"));
        return new Viewbox { Width = 14, Height = 14, Child = path };
    }

    private static Border BuildProviderHeaderDivider()
    {
        var divider = new Border
        {
            Height = 1,
            Tag = SectionTags.ProviderHeaderDivider,
        };
        divider.Bind(Border.BackgroundProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.BorderSubtle"));
        return divider;
    }

    /// <summary>
    /// The linked state mark: a tick in the success green. Same construction rules as the remove icon — a
    /// <c>Path</c> whose stroke is bound, because an unset <c>Shape.Stroke</c> draws nothing and the failure is
    /// silent.
    /// </summary>
    private Control BuildCheckIcon()
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse("M1.5,6.5 L4.6,9.6 L11,2.6"),
            StrokeThickness = 1.8,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.Success"));
        return new Viewbox { Width = 12, Height = 12, Child = path };
    }

    /// <summary>
    /// The not-linked mark: a broken link (a gap between two short strokes) in the tertiary ink.
    ///
    /// <para>Deliberately a different <i>shape</i>, not just a different colour: a grey tick would read as
    /// "disabled but connected", which is the opposite of what the state says.</para>
    /// </summary>
    private Control BuildUnlinkedIcon()
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse("M1.5,6 H4.6 M7.4,6 H10.5 M6.1,4.4 L5.9,7.6"),
            StrokeThickness = 1.6,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.TextTertiary"));
        return new Viewbox { Width = 12, Height = 12, Child = path };
    }

    /// <summary>
    /// Looks a theme brush up by key, returning <c>null</c> when it is absent.
    ///
    /// <c>FindResource</c> returns <c>Avalonia.UnsetValueType</c> for a missing key, and a direct cast to
    /// <see cref="IBrush"/> then throws <c>InvalidCastException</c> at runtime — with no compiler warning,
    /// because the cast is legal for the declared type. A missing key would otherwise take down the whole
    /// settings page the first time a row was drawn.
    /// </summary>
    private IBrush? BrushOrNull(string key)
        => this.TryFindResource(key, out var value) ? value as IBrush : null;

    /// <summary>
    /// Fetches the provider's model list and repaints.
    ///
    /// <para>A fetch that fails reports the reason and <b>leaves the existing list alone</b>, so the section
    /// does not collapse to empty on a network blip. A fetch that succeeds with zero models says so
    /// explicitly rather than letting the empty state speak for itself.</para>
    /// </summary>
    private async Task<ModelFetchResult> RefreshModelsAsync(ModelProvider provider)
    {
        if (_chat is null) return ModelFetchResult.Unreachable("The chat workspace is unavailable.");

        SetProviderStatus(false, HubStrings.Get("ModelsRefreshing"));

        try
        {
            var result = await _chat.RefreshModelsAsync(provider.Id);
            if (!result.Reachable)
            {
                SetProviderStatus(true, HubStrings.Get("ModelsFetchFailed") + " " + result.Problem);
                return result;
            }

            SetProviderStatus(false, result.Models.Count == 0
                ? HubStrings.Get("ModelsFetchedEmpty")
                : string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    HubStrings.Get("ModelsFetched"),
                    result.Models.Count));
            return result;
        }
        finally
        {
            RebuildProviderGroups();
        }
    }

    private async Task OpenModelCatalogAsync(ModelProvider provider, Button entry)
    {
        if (_chat is null || _modelCatalogOpen) return;
        _modelCatalogOpen = true;
        SetCatalogToolTipsEnabled(false);
        try
        {
            await CreateModelCatalogWindow(provider).ShowAsync(Owner());
        }
        finally
        {
            _modelCatalogOpen = false;
            // Refresh or activation may have detached the original entry. Restore it as well as the
            // live entries; any replacement is constructed from the same open-state flag.
            ToolTip.SetServiceEnabled(entry, true);
            SetCatalogToolTipsEnabled(true);
            RebuildProviderGroups();
        }
    }

    private void SetCatalogToolTipsEnabled(bool enabled)
    {
        foreach (var button in ProviderGroupList.GetLogicalDescendants().OfType<Button>()
                     .Where(button => button.Tag as string == SectionTags.ModelCatalog))
        {
            if (!enabled) ToolTip.SetIsOpen(button, false);
            ToolTip.SetServiceEnabled(button, enabled);
        }
    }

    private ModelCatalogWindow CreateModelCatalogWindow(ModelProvider provider)
        => ModelCatalogWindow.Create(
            provider,
            () => _chat.CachedModels(provider.Id),
            name => provider.Models.Any(model =>
                string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase) && model.Enabled),
            name => _chat.EnableCatalogModel(provider.Id, name),
            () => RefreshModelsAsync(provider),
            CanListModels(provider));

    private async Task AddModelAsync(ModelProvider provider)
    {
        if (_chat is null) return;

        // The draft row replaces the old PromptWindow modal: it stays where the list is, and it is always the
        // first row so the input never scrolls out from under the person who just clicked "add".
        ClearModelDraft();
        _modelDraftProviderId = provider.Id;
        RebuildProviderGroups();
        await Task.CompletedTask;
    }

    private async Task RemoveModelAsync(ModelProvider provider, ProviderModel model)
    {
        if (_chat is null) return;

        if (Owner() is { } owner)
        {
            var confirmed = await HubDialog.ShowAsync(
                owner,
                HubStrings.Get("ModelRemove"),
                model.Name + "\n\n" + HubStrings.Get("ModelRemoveConfirm"),
                HubDialogButtons.OkCancel);
            if (confirmed != HubDialogResult.Ok) return;
        }

        if (_chat.RemoveModel(provider.Id, model.Name))
        {
            SetProviderStatus(false, HubStrings.Get("ModelRemoved"));
            RebuildProviderGroups();
        }
    }

    /// <summary>
    /// Empties one provider's enabled-model list. Same confirm-first shape as the single-row removal:
    /// the click is one icon away from "add", and a misclick that costs the whole list is not recoverable
    /// by one more click.
    /// </summary>
    private async Task RemoveAllModelsAsync(ModelProvider provider)
    {
        if (_chat is null) return;
        var count = provider.Models.Count(model => model.Enabled);
        if (count == 0) return;

        if (Owner() is { } owner)
        {
            var confirmed = await HubDialog.ShowAsync(
                owner,
                HubStrings.Get("ModelsRemoveAll"),
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    HubStrings.Get("ModelsRemoveAllConfirm"),
                    count),
                HubDialogButtons.OkCancel);
            if (confirmed != HubDialogResult.Ok) return;
        }

        var removed = _chat.RemoveAllModels(provider.Id);
        if (removed > 0)
        {
            SetProviderStatus(false, string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                HubStrings.Get("ModelsRemovedAll"),
                removed));
            RebuildProviderGroups();
        }
    }

    private async Task SignInAsync(ModelProvider provider, Button? button)
    {
        if (_chat is null || !provider.SupportsOAuth || OpenAiLoginLayer.IsVisible) return;

        SetProviderStatus(false, HubStrings.Get("AuthOAuthPending"));
        if (button is not null) button.IsEnabled = false;

        // A device-code sign-in needs a surface for the code and a way to be cancelled; the loopback flow needs
        // neither, because its redirect comes back to this machine by itself. The window is what the person
        // cancels *by* — closing it stops the polling, so there is no Cancel button repeating that.
        CancellationTokenSource? deviceCancellation = null;
        DeviceAuthWindow? device = null;
        IProgress<AxmolHub.Agent.DeviceCodeChallenge>? deviceProgress = null;
        if (provider.OAuth?.EffectiveFlow == ProviderOAuthFlows.DeviceCode)
        {
            deviceCancellation = new CancellationTokenSource();
            // Progress<T> posts to the synchronization context it was created on — the UI thread here. The flow
            // reports the challenge from a worker, and a window must not be built or shown from one.
            deviceProgress = new Progress<AxmolHub.Agent.DeviceCodeChallenge>(challenge =>
            {
                device = new DeviceAuthWindow(challenge);
                DeviceWindowForCheck = device;
                // Closing the window IS the cancel, which is why the subscription lives here and not inside the
                // window: the flow is already awaiting by the time a window exists, so only the caller holds a
                // token it can hand to it. Without this line the polling would keep running against a window the
                // person already threw away, and the sign-in would land after they said no.
                device.Closed += (_, _) =>
                {
                    // A close that arrives after the run has already finished lands on a source the finally block
                    // disposed. That is not a failure to report — the sign-in being over is exactly what the close
                    // wanted — so the no-op is written out instead of being left to throw inside an event handler,
                    // where there is nobody to see it.
                    try { deviceCancellation?.Cancel(); }
                    catch (ObjectDisposedException) { }
                };
                // Same tolerance AuthDialog shows: a design-time host has no top-level window to own this one,
                // and the window still opens standalone rather than swallowing the sign-in. A check host keeps it
                // off screen for the reason every detached window in this app exists: the assertions read the
                // object graph, and a second live top-level window would be measuring the harness instead.
                if (!_deviceWindowStaysOffScreen) device.Show(Owner()!);
            });
        }

        using var openAiCancellation = new CancellationTokenSource();
        void Detached(object? sender, VisualTreeAttachmentEventArgs args) => openAiCancellation.Cancel();
        if (provider.OAuth?.EffectiveFlow == ProviderOAuthFlows.OpenAi) DetachedFromVisualTree += Detached;
        try
        {
            var result = await _chat.SignInWithOAuthAsync(provider.Id, url =>
            {
                // The manual URL has nowhere to live in a group (it would have to be rebuilt into the row that
                // is about to be rebuilt anyway), so it goes to the status line, which is already the channel
                // for every other outcome of this flow.
                SetProviderStatus(false, HubStrings.Get("AuthOAuthNoBrowser") + "\n" + url);
            }, deviceCancellation?.Token ?? openAiCancellation.Token, deviceProgress, attempt =>
            {
                OpenAiLoginHost.Content = new OpenAiLoginCard(attempt, () => openAiCancellation.Cancel());
                OpenAiLoginLayer.IsVisible = true;
            });

            OpenAiLoginLayer.IsVisible = false;
            OpenAiLoginHost.Content = null;

            if (result is null)
            {
                SetProviderStatus(true, HubStrings.Get("AuthOAuthPlatformUnsupported"));
                return;
            }

            if (result.Cancelled)
            {
                SetProviderStatus(false, HubStrings.Get("AuthOAuthCancelled"));
                return;
            }

            if (result.ScopeRejected is { } granted)
            {
                SetProviderStatus(true, string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    HubStrings.Get("AuthOAuthScopeRejected"),
                    granted));
                return;
            }

            if (result.Error is { Length: > 0 } error)
            {
                SetProviderStatus(true, HubStrings.Get("AuthOAuthFailed") + error);
                return;
            }

            if (provider.IsOpenAiPlan && result.Credential?.Secret is { } planSecret)
            {
                if (!OpenAiTokens.Decode(planSecret).HasPlanUsage)
                {
                    SetProviderStatus(true, HubStrings.Get("OpenAiPlanNotGranted"));
                    RebuildProviderGroups();
                    return;
                }
                if (!provider.OpenAiPlanWelcomeAcknowledged && Owner() is { } welcomeOwner)
                {
                    await HubDialog.ShowAsync(welcomeOwner, HubStrings.Get("OpenAiPlanWelcomeTitle"),
                        HubStrings.Get("OpenAiPlanWelcome"), HubDialogButtons.Ok);
                    provider.OpenAiPlanWelcomeAcknowledged = true;
                    _chat.SaveProviders();
                }
            }
            SetProviderStatus(false, HubStrings.Get("AuthOAuthSucceeded"));

            _chat?.SetPreferredAuthMethod(provider.Id, ProviderAuthMethods.OAuth);

            // The credential is stored the moment the flow lands, so the linked mark repaints now — the
            // fetch below can take seconds and must not hold the state badge hostage.
            RebuildProviderGroups();

            // Same reasoning as the pasted-key path: a sign-in that leaves an empty model list is only half
            // finished, and the list is reachable now precisely because the browser just minted the key.
            await RefreshModelsAsync(provider);
        }
        finally
        {
            DetachedFromVisualTree -= Detached;
            OpenAiLoginLayer.IsVisible = false;
            OpenAiLoginHost.Content = null;
            if (button is not null) button.IsEnabled = true;
            // The outcome belongs to the settings status line — the same channel every other sign-in result
            // uses — so the code window has nothing left to say and goes away. IsVisible rather than a
            // try/catch: when the person closed it themselves (which is how they cancel), closing it again is
            // an error for a state that is already the one we wanted. An off-screen check window was never
            // opened, so there is nothing to close — and Window.Close on a window with no platform side behind
            // it is not a thing to discover at assertion time.
            if (!_deviceWindowStaysOffScreen && device is { IsVisible: true }) device.Close();
            deviceCancellation?.Dispose();
        }
    }

    /// <summary>
    /// The "Add provider" button. It opens the **preset picker** (a searchable list of known providers), not the
    /// empty form — the form is reachable only through the picker's "Custom endpoint…" row. That ordering is the
    /// whole point: a user who has never configured a provider gets a list they can read through, and the user
    /// with a private gateway still gets their form, one extra click in.
    /// </summary>
    private async Task AddProviderAsync()
    {
        var picker = await ProviderPickerWindow.ShowAsync(Owner(), _chat.AvailablePresets());
        if (picker is null) return;

        if (picker.WantsCustom)
        {
            await AddCustomProviderAsync();
            return;
        }

        ModelProvider? provider;
        try { provider = picker.SelectedId is { } presetId ? _chat.AddPreset(presetId) : null; }
        catch (Exception ex) when (IsProviderStorageError(ex))
        {
            SetProviderStatus(true, HubStrings.Get("ProviderSaveFailed") + " " + ex.Message);
            return;
        }
        if (provider is null)
        {
            SetProviderStatus(true, HubStrings.Get("ProviderAlreadyAdded"));
            return;
        }

        SetProviderStatus(false, "");
        RebuildProviderGroups();

        // Adding and connecting are one job. Authenticated presets fetch after sign-in; keyless and ACP
        // presets can ask for their catalog immediately.
        if (provider.CanAuthenticate)
        {
            await AuthenticateProviderAsync(provider);
        }
        else if (provider.IsAcp || !provider.RequiresCredential)
        {
            await RefreshModelsAsync(provider);
        }
    }

    /// <summary>The free-form path, shared by the picker's custom row. Instead of a modal dialog it inserts an
    /// "add custom endpoint" draft at the top of the provider list; the draft is always first, so the person
    /// never has to scroll to find the form they just opened.</summary>
    private Task AddCustomProviderAsync()
    {
        OpenAddDraft();
        return Task.CompletedTask;
    }

    /// <summary>Puts the page into "adding a custom endpoint": no edit draft, no model draft, one add draft.</summary>
    private void OpenAddDraft()
    {
        _addingProvider = true;
        _editingProviderId = null;
        ClearModelDraft();
        RebuildProviderGroups();
    }

    private async Task RemoveProviderAsync(ModelProvider provider)
    {
        if (!_removingProviders.Add(provider.Id)) return;
        async Task<bool> Confirm() => await HubDialog.ShowAsync(Owner(), HubStrings.Get("RemoveProvider"),
            provider.Name + "\n\n" + HubStrings.Get("RemoveProviderConfirm"), HubDialogButtons.OkCancel) == HubDialogResult.Ok;

        ProviderRemoval result;
        try
        {
            result = await _chat.RemoveProviderAsync(provider.Id, Confirm, RebuildProviderGroups);
            if (result == ProviderRemoval.CredentialsChanged)
            {
                _chat.LoadProviders();
                if (!_chat.Providers.Any(p => p.Id == provider.Id)) result = ProviderRemoval.Missing;
            }
            if (result is ProviderRemoval.Missing or ProviderRemoval.CredentialsChanged) RebuildProviderGroups();
        }
        catch (Exception ex) when (IsProviderStorageError(ex))
        {
            RebuildProviderGroups();
            SetProviderStatus(true, HubStrings.Get("ProviderRemovalFailed") + " " + ex.Message);
            return;
        }
        finally { _removingProviders.Remove(provider.Id); }
        if (result == ProviderRemoval.Cancelled) return;
        SetProviderStatus(result != ProviderRemoval.Removed, HubStrings.Get(result switch
        {
            ProviderRemoval.Removed => "ProviderRemoved",
            ProviderRemoval.RemovedLocally => "OpenAiPlanRevokeUnconfirmed",
            ProviderRemoval.RemovedWithStoredCredentials => "ProviderSecretsNotCleared",
            ProviderRemoval.CredentialsChanged => "ProviderRemovalChanged",
            _ => "ProviderMissing",
        }));
    }

    /// <summary>
    /// Cuts a provider's link: its accounts and their secrets go, the provider stays in the list. Confirmed
    /// first — it destroys secrets that cannot be recovered, and the provider looking unchanged afterwards
    /// would otherwise make the action easy to trigger by accident and hard to notice.
    /// </summary>
    private async Task DisconnectProviderAsync(ModelProvider provider)
    {
        if (_chat is null) return;
        if (!provider.IsOpenAiOAuth && _chat.HasPlanCredentials(provider.Id))
        {
            SetProviderStatus(true, HubStrings.Get("OpenAiPlanSignOutFirst"));
            return;
        }

        if (Owner() is { } owner)
        {
            var confirmed = await HubDialog.ShowAsync(
                owner,
                HubStrings.Get("DisconnectProvider"),
                provider.Name + "\n\n" + HubStrings.Get(provider.IsOpenAiPlan ? "OpenAiPlanDisconnectConfirm" : "DisconnectProviderConfirm"),
                HubDialogButtons.OkCancel);
            if (confirmed != HubDialogResult.Ok) return;
        }

        if (provider.IsOpenAiPlan || (provider.IsOpenAiOAuth && provider.Credential?.HasSecret != true))
        {
            try
            {
                var (removed, revoked) = await _chat.DisconnectOpenAiPlanAsync();
                SetProviderStatus(removed && !revoked, HubStrings.Get(!removed ? "ProviderNothingToDisconnect"
                    : revoked ? "ProviderDisconnected" : "OpenAiPlanRevokeUnconfirmed"));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                SetProviderStatus(true, ex.Message);
            }
        }
        else
            SetProviderStatus(false, _chat.DisconnectProvider(provider.Id)
                ? HubStrings.Get("ProviderDisconnected")
                : HubStrings.Get("ProviderNothingToDisconnect"));
        RebuildProviderGroups();
    }

    /// <summary>
    /// Opens the authentication dialog and applies whatever it produces.
    ///
    /// <para>A provider that offers both routes presents them together. Browser sign-in closes this dialog
    /// immediately and hands off to <see cref="SignInAsync"/>, which owns the browser, callback and failure
    /// messages. An API key is checked by the dialog before it is returned for storage.</para>
    /// </summary>
    private async Task AuthenticateProviderAsync(ModelProvider provider)
    {
        if (_chat is null) return;
        if (Owner() is not { } owner) return;

        if (!_chat.CanStoreSecrets)
        {
            SetProviderStatus(true, HubStrings.Get("AuthSecretsUnsupported"));
            return;
        }

        var outcome = await AuthDialog.ShowAsync(
            owner,
            provider,
            checkKey: key => _chat.CheckApiKeyAsync(provider.Id, key));

        // Null is the user closing the dialog without choosing. Anything else is one of the two routes, and
        // the dialog says which — so there is no guessing from "was a key returned".
        if (outcome is null)
        {
            SetProviderStatus(false, HubStrings.Get("AuthDialogCancelled"));
            return;
        }

        if (outcome.Route == AuthRoute.Login)
        {
            // Hand off to the flow that already owns the browser and the callback. It reports on the status
            // line and rebuilds the groups itself when it lands.
            await SignInAsync(provider, null);
            return;
        }

        ProviderCredential? stored;
        try
        {
            stored = _chat.AddCredential(provider.Id, "", outcome.ApiKey, CredentialSources.ApiKey);
            if (stored is null)
            {
                _chat.LoadProviders();
                RebuildProviderGroups();
                SetProviderStatus(true, HubStrings.Get(_chat.Providers.Any(p => p.Id == provider.Id) ? "ProviderSaveFailed" : "ProviderMissing"));
                return;
            }
            _chat.SetPreferredAuthMethod(provider.Id, ProviderAuthMethods.ApiKey);
        }
        catch (Exception ex) when (IsProviderStorageError(ex))
        {
            SetProviderStatus(true, HubStrings.Get("ProviderSaveFailed") + " " + ex.Message);
            return;
        }

        // The key is already stored, so "linked" is true now: repaint the mark before the fetch rather than
        // after it — the list can take seconds to arrive and the state must not wait on it.
        RebuildProviderGroups();

        // The model list needs the key, and the user has just handed one over — so it is fetched here rather
        // than left as the next thing to remember. It is the same call the refresh button makes; doing it
        // automatically is what turns "authenticated" into "ready to use" without a second visit.
        await RefreshModelsAsync(provider);
    }

    /// <summary>The top-level window, used as the dialog owner. <c>null</c> in a design-time host, in which
    /// case the dialog still opens (it degrades to a standalone window).</summary>
    private Window? Owner() => TopLevel.GetTopLevel(this) as Window;

    /// <summary>
    /// Opens the affiliate/referral page. This is the same entrance the sign-in flow uses
    /// (<see cref="UrlLauncher"/>), because the disclosure link and the OAuth link are one job — telling the user
    /// where their key came from — and two launchers means one of them silently stops working on a platform the
    /// other added. A <c>directory</c> is deliberately not routed here: shell-opening a folder has to skip
    /// <c>$BROWSER</c>, and <c>MainWindow.OpenFolder</c> keeps its own path for that reason.
    /// </summary>
    private void OpenReferral(ModelProvider provider)
    {
        if (provider.ReferralUrl is not { Length: > 0 } url) return;
        if (UrlLauncher.TryOpen(url)) return;

        // No browser: report rather than throw, and hand over the link itself, which is what the sign-in
        // fallback does too. On a headless box the URL is still actionable — copy it and open it elsewhere.
        SetProviderStatus(true, HubStrings.Get("AuthNoBrowserLink") + url);
    }

    /// <summary>
    /// Fast, non-spawning state check for ACP providers: honors the latest probe state when present,
    /// reports <see cref="AcpCheckingState"/> while a background probe is in flight, and otherwise performs
    /// a lightweight executable lookup so a missing CLI surfaces install actions immediately.
    /// </summary>
    private string EffectiveAcpState(ModelProvider provider)
    {
        if (provider.AcpStatus is { } observed) return observed.State;
        if (_probingAcpProviders.ContainsKey(provider.Id)) return AcpCheckingState;
        return AxmolHub.Agent.Acp.AcpProcessHost.ResolveExecutable(provider.EffectiveAcpCommand) is not null
            ? "detected"
            : AcpProbeStates.MissingCli;
    }

    /// <summary>
    /// Probes configured ACP providers in the background when the Providers pane is shown so auth state
    /// reflects the local CLI's real sign-in status without blocking UI layout.
    /// </summary>
    private void StartAcpProbes(bool onlyUnprobed = false)
    {
        if (_chat is null || !this.IsAttachedToVisualTree() || _selectedCategory != "providers") return;

        var candidates = new List<ModelProvider>();
        var needsInitialRepaint = false;
        foreach (var provider in _chat.Providers)
        {
            if (!provider.IsAcp || _probingAcpProviders.ContainsKey(provider.Id)) continue;
            if (AxmolHub.Agent.Acp.AcpProcessHost.ResolveExecutable(provider.EffectiveAcpCommand) is null) continue;

            // Recover automatically if the user installed the CLI while Hub was already running.
            if (provider.AcpStatus?.State == AcpProbeStates.MissingCli)
                provider.AcpStatus = null;

            if (onlyUnprobed && provider.AcpStatus is not null) continue;
            if (provider.AcpStatus is null) needsInitialRepaint = true;
            candidates.Add(provider);
        }

        if (candidates.Count == 0) return;

        _acpProbeCts ??= new CancellationTokenSource();
        var token = _acpProbeCts.Token;

        foreach (var provider in candidates)
        {
            _probingAcpProviders[provider.Id] = token;
            _ = ProbeAcpInBackgroundAsync(provider.Id, token);
        }

        if (needsInitialRepaint && !DraftOpen)
            RebuildProviderGroups();
    }

    private void CancelAcpProbes()
    {
        if (_acpProbeCts is null) return;
        try { _acpProbeCts.Cancel(); } catch { }
        _acpProbeCts.Dispose();
        _acpProbeCts = null;
        _probingAcpProviders.Clear();
    }

    private async Task ProbeAcpInBackgroundAsync(string providerId, CancellationToken cancellationToken)
    {
        try
        {
            await _chat.ProbeAcpAsync(providerId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Settings closed or superseded by an explicit sign-in / sign-out.
        }
        catch
        {
            // ProbeAsync records AcpStatus on failure; keep background probing quiet.
        }
        finally
        {
            if (_probingAcpProviders.TryGetValue(providerId, out var active) && active == cancellationToken)
                _probingAcpProviders.Remove(providerId);
            if (!cancellationToken.IsCancellationRequested && this.IsAttachedToVisualTree() && !DraftOpen)
                RebuildProviderGroups();
        }
    }

    private async Task SignInAcpAsync(ModelProvider provider, Button? trigger = null)
    {
        if (_chat is null) return;
        CancelAcpProbes();
        if (trigger is not null) trigger.IsEnabled = false;
        SetProviderStatus(false, HubStrings.Get("AcpSignInStarting"));
        try
        {
            var (ok, error) = await _chat.AuthenticateAcpAsync(provider.Id);
            if (!ok)
            {
                SetProviderStatus(true, HubStrings.Get("AcpSignInFailed") + (error ?? "Unknown error"));
                return;
            }
            SetProviderStatus(false, HubStrings.Get("AcpSignInSuccess"));
            await RefreshModelsAsync(provider);
        }
        finally
        {
            if (trigger is not null) trigger.IsEnabled = true;
            RebuildProviderGroups();
        }
    }

    private async Task DisconnectAcpAsync(ModelProvider provider, Button? trigger = null)
    {
        if (_chat is null) return;

        if (Owner() is { } owner)
        {
            var confirmBody = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("AcpDisconnectConfirm"),
                provider.EffectiveAcpCommand);
            var confirmed = await HubDialog.ShowAsync(
                owner,
                HubStrings.Get("DisconnectProvider"),
                provider.Name + "\n\n" + confirmBody,
                HubDialogButtons.OkCancel);
            if (confirmed != HubDialogResult.Ok) return;
        }

        CancelAcpProbes();
        if (trigger is not null) trigger.IsEnabled = false;
        SetProviderStatus(false, HubStrings.Get("AcpSignOutStarting"));
        try
        {
            var (ok, error) = await _chat.LogoutAcpAsync(provider.Id);
            if (!ok)
            {
                SetProviderStatus(true, HubStrings.Get("AcpSignOutFailed") + (error ?? "Unknown error"));
                return;
            }
            SetProviderStatus(false, HubStrings.Get("ProviderDisconnected"));
        }
        finally
        {
            if (trigger is not null) trigger.IsEnabled = true;
            RebuildProviderGroups();
        }
    }

    /// <summary>
    /// On-demand inline recovery actions shown only when an ACP provider is missing its CLI binary or
    /// failed to start. Auth status and sign-in live in the header, matching every other provider.
    /// </summary>
    private Control? BuildAcpIssueRow(ModelProvider provider)
    {
        var state = EffectiveAcpState(provider);
        if (state is not (AcpProbeStates.MissingCli or AcpProbeStates.Error))
            return null;

        var message = provider.AcpStatus?.Message;
        if (string.IsNullOrWhiteSpace(message) && state == AcpProbeStates.MissingCli)
        {
            message = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                HubStrings.Get("AcpMissingCliInlineHint"),
                provider.EffectiveAcpCommand);
        }

        var panel = new StackPanel { Spacing = 6 };
        if (message is { Length: > 0 })
        {
            var note = new TextBlock
            {
                Text = message,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            note.Bind(TextBlock.ForegroundProperty,
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Hub.DangerText"));
            panel.Children.Add(note);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };

        if (state == AcpProbeStates.MissingCli)
        {
            if (provider.Acp?.EffectiveInstallCommand is { Length: > 0 } installCmd)
            {
                var copy = new Button
                {
                    Content = HubStrings.Get("AcpCopyInstallCommand"),
                    Classes = { "compact", "quiet" },
                    Margin = new Thickness(0),
                };
                copy.Click += async (_, _) =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        var item = new Avalonia.Input.DataTransferItem();
                        item.Set(Avalonia.Input.DataFormat.Text, installCmd);
                        var data = new Avalonia.Input.DataTransfer();
                        data.Add(item);
                        await clipboard.SetDataAsync(data);
                    }
                    SetProviderStatus(false, HubStrings.Get("AcpInstallCommandCopied") + installCmd);
                };
                actions.Children.Add(copy);
            }

            if (provider.Acp?.SetupUrl is { Length: > 0 } setupUrl)
            {
                var docs = new Button
                {
                    Content = HubStrings.Get("AcpOpenInstallDocs"),
                    Classes = { "compact", "quiet" },
                    Margin = new Thickness(0),
                };
                docs.Click += (_, _) =>
                {
                    if (!UrlLauncher.TryOpen(setupUrl))
                        SetProviderStatus(true, HubStrings.Get("AuthNoBrowserLink") + setupUrl);
                };
                actions.Children.Add(docs);
            }
        }

        if (actions.Children.Count > 0) panel.Children.Add(actions);
        return panel.Children.Count > 0 ? panel : null;
    }

    /// <summary>Number of built-in presets the "add provider" dialog would offer for this workspace — the
    /// catalog minus whatever is already configured.</summary>
    internal int AvailablePresetCount => _chat.AvailablePresets().Count;

    /// <summary>Whether the provider status line is on screen. It is hidden while empty, so a failed operation
    /// that wrote nothing would otherwise leave the page looking untouched.</summary>
    internal bool StatusLineVisible => ProviderStatusLine.IsVisible;

    private bool _deviceWindowStaysOffScreen;

    /// <summary>
    /// Role markers attached to the nodes of a provider group with <c>Control.Tag</c>.
    ///
    /// <para>A group is a deep composite of StackPanels, Grids and Borders whose shape depends on the
    /// provider (a key-only provider has no sign-in row, a keyless one has no auth section at all). A self-check
    /// that walks it by position therefore reads the wrong node as soon as the layout moves — and reports a
    /// failure unrelated to whatever broke. Tagging each part with what it <i>is</i> keeps the walk honest and
    /// lets the assertions name a part instead of describing where it sits.</para>
    /// </summary>
    private static class SectionTags
    {
        internal const string Group = "provider-group";
        internal const string Summary = "provider-summary";
        internal const string Models = "provider-models";
        internal const string ModelList = "provider-model-list";
        internal const string ToggleModelList = "provider-toggle-model-list";

        /// <summary>
        /// Stands in for the model section when it is not rendered at all (an unauthenticated provider that
        /// needs a key). A separate tag from <see cref="Models"/> on purpose: "there is no section" and "the
        /// section is present but empty" are different states, and one check cannot stand for both.
        /// </summary>
        internal const string ModelsHidden = "provider-models-hidden";

        /// <summary>The empty-state line inside the model section: reachable, but the endpoint listed nothing.</summary>
        internal const string ModelsEmpty = "provider-models-empty";

        internal const string ModelRow = "provider-model-row";
        internal const string ModelEnabled = "provider-model-enabled";
        internal const string ModelContext = "provider-model-context";
        internal const string ModelCatalog = "provider-model-catalog";
        internal const string AddModelButton = "provider-add-model";
        internal const string RemoveAllModels = "provider-remove-all-models";
        internal const string RemoveProvider = "provider-remove";
        internal const string ProviderHeaderDivider = "provider-header-divider";

        /// <summary>The control that re-fetches the list from the endpoint.</summary>
        internal const string RefreshModels = "provider-refresh-models";
        // The single authenticate/disconnect control. It is tagged because the self-check has to tell "the
        // button is there" from "the button says the right thing for this state", and those are different
        // failures with the same shape in the tree.
        internal const string AuthButton = "provider-auth-button";
        /// <summary>Historical tag for the removed change-method control; kept so a regression that reintroduces it fails.</summary>
        internal const string ChangeAuthMethod = "provider-change-auth-method";
        internal const string NoCredential = "provider-no-credential";

        /// <summary>
        /// The one line under the provider cards that names where keys are actually stored. Tagged because it is
        /// the only place the honesty about the file tier is visible, and an assertion has to be able to tell
        /// "the line is missing" from "the line is there and empty".
        /// </summary>
        internal const string SecretBackend = "provider-secret-backend";
        internal const string Affiliate = "provider-affiliate";

        // ── Draft interaction (v3) ──
        // The edit form lives inside the group rather than in a modal window, and every draft is always the
        // first child of the list it belongs to. Tags let the self-check find each draft state without walking
        // the tree positionally, which a collapsible layout invalidates on every reshuffle.

        /// <summary>The in-group edit draft form (opened by the header's pencil icon).</summary>
        internal const string EditProvider = "provider-edit";

        /// <summary>The header enable/disable toggle for the whole provider.</summary>
        internal const string ProviderEnabled = "provider-enabled";

        /// <summary>The collapsed header's status dot (colour compresses the three link states).</summary>
        internal const string StatusDot = "provider-status-dot";

        /// <summary>The header's wire line: which path this provider's model is actually sent to.</summary>
        internal const string Wire = "provider-wire";

        /// <summary>The edit draft's form container, distinct from the collapsed header.</summary>
        internal const string ProviderDraft = "provider-draft";

        /// <summary>The draft row inserted at the top of a model list by "add model".</summary>
        internal const string ModelDraft = "provider-model-draft";

        /// <summary>The draft form inserted at the top of the provider list by "add custom endpoint".</summary>
        internal const string AddProviderDraft = "provider-add-draft";

        // The add draft's five controls and its save button. Each control is tagged so the self-check can measure
        // that every setting occupies its own full-width row, and can read the selected wire and validation state.
        internal const string AddDraftName = "provider-add-name";
        internal const string AddDraftBaseUrl = "provider-add-base-url";
        internal const string AddDraftWire = "provider-add-wire";
        internal const string AddDraftKey = "provider-add-key";
        internal const string AddDraftHeaders = "provider-add-headers";
        internal const string AddDraftSave = "provider-add-save";
    }
private string SelectedToolApprovalMode=> ToolApprovalPicker.SelectedItem is ComboBoxItem { Tag: string tag } && IsToolApprovalMode(tag) ? tag : ToolApprovalModes.Ask;
private string SelectedDefaultSpeedTier => DefaultSpeedTierPicker.SelectedItem is ComboBoxItem { Tag: string tag } && ChatSpeedTiers.TryParse(tag, out var tier) ? tier : ChatSpeedTiers.Default;
}
