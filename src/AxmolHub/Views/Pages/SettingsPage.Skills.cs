using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AxmolHub.Core;

namespace AxmolHub;

public partial class SettingsPage
{
    private const string TrustedAnthropicSkillsSource = "anthropics/skills";
    private static readonly HttpClient SkillRemoteHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private MenuFlyout? _skillsImportMenu;
    private IReadOnlyList<SkillEntry> _cachedGlobalSkills = [];
    private bool _skillsDirty = true;

    private CancellationTokenSource? _remoteSkillFetchCts;
    private RemoteSkillPreview? _remoteSkillPreview;
    private readonly HashSet<string> _selectedRemoteSkillIds = new(StringComparer.Ordinal);
    private bool _installingRemoteSkills;

    private void WireSkills()
    {
        ImportSkillButton.Click += (_, _) => OpenSkillsImportMenu();
        OpenSkillsFolderButton.Click += async (_, _) => await OpenSkillsFolderAsync();
        RefreshSkillsButton.Click += (_, _) => RefreshSkillsFromDisk();
        CloseSkillUrlPanelButton.Click += (_, _) => CloseSkillUrlPanel();
        CancelRemoteInstallButton.Click += (_, _) => CloseSkillUrlPanel();
        FetchSkillUrlButton.Click += async (_, _) => await FetchRemoteSkillsAsync();
        SkillTrustedAnthropicButton.Click += async (_, _) =>
        {
            if (_installingRemoteSkills || !FetchSkillUrlButton.IsEnabled) return;
            SkillUrlBox.Text = TrustedAnthropicSkillsSource;
            await FetchRemoteSkillsAsync();
        };
        CancelSkillFetchButton.Click += (_, _) => CancelRemoteSkillFetch(clearStatus: true);
        InstallRemoteSkillsButton.Click += async (_, _) => await InstallSelectedRemoteSkillsAsync();
        SkillUrlBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && FetchSkillUrlButton.IsEnabled)
            {
                e.Handled = true;
                await FetchRemoteSkillsAsync();
            }
        };
        // Listen on TextProperty rather than TextChanged: Avalonia 12 does not raise TextChanged on
        // programmatic Text assignments used by automated checks.
        SkillSearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && _selectedCategory == "skills") RenderSkills();
        };
    }

    private void OpenSkillsImportMenu()
    {
        if (_skillsImportMenu is { IsOpen: true } open) { open.Hide(); return; }

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 4 };
        void AddItem(string icon, string textKey, Func<Task> onClick)
        {
            var item = new MenuItem { Header = MenuRow.Build(icon, HubStrings.Get(textKey), current: false, minWidth: 164, iconSize: 13) };
            item.Click += async (_, _) => await onClick();
            menu.Items.Add(item);
        }

        AddItem("Hub.Icon.Globe", "SkillsInstallFromUrl", () => { OpenSkillUrlPanel(); return Task.CompletedTask; });
        menu.Items.Add(new Separator());
        AddItem("Hub.Icon.Folder", "SkillsImportFolder", ImportSkillFolderAsync);
        AddItem("Hub.Icon.Installs", "SkillsImportZip", ImportSkillZipAsync);

        _skillsImportMenu = menu;
        menu.ShowAt(ImportSkillButton);
    }

    private void EnsureSkillsLoadedIfVisible()
    {
        if (_selectedCategory != "skills") return;
        if (_skillsDirty) RefreshSkillsFromDisk();
        else RenderSkills();
        if (_remoteSkillPreview is not null) RenderRemoteSkillPreview();
    }

    private void OpenSkillUrlPanel()
    {
        SkillUrlPanel.IsVisible = true;
        Dispatcher.UIThread.Post(() => { SkillUrlBox.Focus(); SkillUrlBox.SelectAll(); }, DispatcherPriority.Input);
    }

    private void CloseSkillUrlPanel()
    {
        CancelRemoteSkillFetch(clearStatus: true);
        ClearRemoteSkillPreview();
        SkillUrlPanel.IsVisible = false;
    }

    private void CancelRemoteSkillFetch(bool clearStatus)
    {
        if (_remoteSkillFetchCts is { } cts)
        {
            _remoteSkillFetchCts = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        SetRemoteSkillFetchBusy(false);
        if (clearStatus) SetRemoteSkillStatus("", isError: false);
    }

    private void ClearRemoteSkillPreview()
    {
        var preview = _remoteSkillPreview;
        _remoteSkillPreview = null;
        // If Settings closes mid-install, defer staging cleanup to InstallSelectedRemoteSkillsAsync's finally block.
        if (!_installingRemoteSkills) preview?.Dispose();
        _selectedRemoteSkillIds.Clear();
        SkillUrlReviewCard.IsVisible = false;
        SkillUrlCandidatesHost.Children.Clear();
    }

    private void SetRemoteSkillFetchBusy(bool busy)
    {
        var idle = !busy && !_installingRemoteSkills;
        SkillUrlBox.IsEnabled = idle;
        FetchSkillUrlButton.IsEnabled = idle;
        SkillTrustedAnthropicButton.IsEnabled = idle;
        CloseSkillUrlPanelButton.IsEnabled = !_installingRemoteSkills;
        CancelRemoteInstallButton.IsEnabled = !_installingRemoteSkills;
        CancelSkillFetchButton.IsVisible = busy;
    }

    private void SetRemoteSkillStatus(string message, bool isError)
    {
        SkillUrlStatusText.Text = message;
        SkillUrlStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
        SkillUrlStatusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(isError ? "Hub.DangerText" : "Hub.TextSecondary");
    }

    private async Task FetchRemoteSkillsAsync()
    {
        if (_installingRemoteSkills) return;
        if (!SkillRemoteInstaller.TryParseTarget(SkillUrlBox.Text, out var target, out var parseError) || target is null)
        {
            ClearRemoteSkillPreview();
            SetRemoteSkillStatus(parseError, isError: true);
            return;
        }

        CancelRemoteSkillFetch(clearStatus: false);
        ClearRemoteSkillPreview();

        var cts = new CancellationTokenSource();
        _remoteSkillFetchCts = cts;
        SetRemoteSkillFetchBusy(true);
        SetRemoteSkillStatus(HubStrings.Get("SkillsUrlFetching"), isError: false);

        try
        {
            var result = await SkillRemoteInstaller.FetchPreviewAsync(SkillRemoteHttp, target, cts.Token);
            if (!ReferenceEquals(_remoteSkillFetchCts, cts))
            {
                result.Preview?.Dispose();
                return;
            }

            _remoteSkillFetchCts = null;
            cts.Dispose();
            SetRemoteSkillFetchBusy(false);

            if (!result.Succeeded || result.Preview is null)
            {
                SetRemoteSkillStatus(result.Error ?? HubStrings.Get("OperationFailed"), isError: true);
                return;
            }

            _remoteSkillPreview = result.Preview;
            // Pre-select a single skill directly; leave multi-skill repositories unchecked so users pick
            // only what they want (for example, anthropics/skills contains ~20 sub-skills).
            if (_remoteSkillPreview.Candidates.Count == 1)
                _selectedRemoteSkillIds.Add(_remoteSkillPreview.Candidates[0].Id);

            SetRemoteSkillStatus("", isError: false);
            RenderRemoteSkillPreview();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_remoteSkillFetchCts, cts))
            {
                _remoteSkillFetchCts = null;
                cts.Dispose();
                SetRemoteSkillFetchBusy(false);
                SetRemoteSkillStatus("", isError: false);
            }
        }
    }

    private void RenderRemoteSkillPreview()
    {
        if (_remoteSkillPreview is not { } preview || preview.Candidates.Count == 0)
        {
            ClearRemoteSkillPreview();
            return;
        }

        var existingGlobal = new HashSet<string>(_cachedGlobalSkills.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        var builtInIds = new HashSet<string>(AxmolSkillCatalog.All.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        var multi = preview.Candidates.Count > 1;

        SkillUrlReviewSourceText.Text = preview.DisplaySource;
        SkillUrlReviewSummaryText.Text = multi
            ? string.Format(HubStrings.Get("SkillsUrlFoundSummaryFormat"), preview.Candidates.Count)
            : string.Format(HubStrings.Get("SkillsUrlMetaFormat"),
                preview.Candidates[0].FileCount, FormatSkillByteSize(preview.Candidates[0].TotalBytes));

        SkillUrlCandidatesHost.Children.Clear();
        for (var i = 0; i < preview.Candidates.Count; i++)
        {
            var c = preview.Candidates[i];
            var exists = existingGlobal.Contains(c.Id);
            SkillUrlCandidatesHost.Children.Add(BuildRemoteCandidateRow(
                c, multi, isLast: i == preview.Candidates.Count - 1, exists, overridesBuiltIn: !exists && builtInIds.Contains(c.Id)));
        }

        UpdateRemoteInstallActionState();
        SkillUrlReviewCard.IsVisible = true;
    }

    private Control BuildRemoteCandidateRow(
        RemoteSkillCandidate candidate, bool multi, bool isLast, bool existsGlobal, bool overridesBuiltIn)
    {
        var header = new WrapPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock
        {
            Text = candidate.Id, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 1),
        });
        header.Children.Add(new TextBlock
        {
            Text = string.Format(HubStrings.Get("SkillsUrlMetaFormat"), candidate.FileCount, FormatSkillByteSize(candidate.TotalBytes)),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 1),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.TextTertiary"),
        });
        if (existsGlobal) header.Children.Add(BuildSkillTag(HubStrings.Get("SkillsUrlExistsTag"), "Hub.WarningText"));
        else if (overridesBuiltIn) header.Children.Add(BuildSkillTag(HubStrings.Get("SkillsUrlOverridesBuiltInTag"), "Hub.Link"));

        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(header);

        if (candidate.Description.Length > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = candidate.Description, MaxLines = 2, FontSize = 12,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.TextSecondary"),
            });
        }

        if (candidate.ScriptFiles.Count > 0)
        {
            var sample = string.Join(", ", candidate.ScriptFiles.Take(3)) + (candidate.ScriptFiles.Count > 3 ? ", …" : "");
            var warning = new TextBlock
            {
                Text = string.Format(HubStrings.Get("SkillsUrlScriptsWarningFormat"), candidate.ScriptFiles.Count, sample),
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.WarningText"),
            };
            ToolTip.SetTip(warning, string.Join("\n", candidate.ScriptFiles));
            body.Children.Add(warning);
        }

        // Toggle the SKILL.md preview in place instead of rebuilding the whole list so scroll position stays put.
        TextBox? previewBox = null;
        var previewToggle = new Button
        {
            Content = HubStrings.Get("SkillsUrlPreviewShow"),
            Classes = { "quiet", "compact" }, Padding = new Thickness(4, 2), MinHeight = 0, FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-4, 0, 0, 0),
            [!Button.ForegroundProperty] = new DynamicResourceExtension("Hub.Link"),
        };
        previewToggle.Click += (_, _) =>
        {
            if (previewBox is null)
            {
                previewBox = new TextBox
                {
                    Text = candidate.SkillMarkdown, IsReadOnly = true, AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap, MaxHeight = 180, FontSize = 11.5,
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Menlo, monospace"),
                    Padding = new Thickness(8, 6), Margin = new Thickness(0, 2, 0, 0),
                    [!TextBox.BackgroundProperty] = new DynamicResourceExtension("Hub.SurfaceSunken"),
                    [!TextBox.BorderBrushProperty] = new DynamicResourceExtension("Hub.BorderSubtle"),
                };
                ScrollViewer.SetVerticalScrollBarVisibility(previewBox, ScrollBarVisibility.Auto);
                body.Children.Add(previewBox);
            }
            else
            {
                previewBox.IsVisible = !previewBox.IsVisible;
            }
            previewToggle.Content = HubStrings.Get(previewBox.IsVisible ? "SkillsUrlPreviewHide" : "SkillsUrlPreviewShow");
        };
        body.Children.Add(previewToggle);

        Control content = body;
        if (multi)
        {
            var check = new CheckBox
            {
                IsChecked = _selectedRemoteSkillIds.Contains(candidate.Id),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0),
            };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) _selectedRemoteSkillIds.Add(candidate.Id);
                else _selectedRemoteSkillIds.Remove(candidate.Id);
                UpdateRemoteInstallActionState();
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            grid.Children.Add(check);
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            content = grid;
        }

        return new Border
        {
            Padding = new Thickness(10, 9),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Hub.BorderSubtle"),
            Child = content,
        };
    }

    private static Control BuildSkillTag(string text, string foregroundResourceKey)
        => new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), Margin = new Thickness(0, 0, 6, 1),
            VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Hub.BorderSubtle"),
            Child = new TextBlock { Text = text, FontSize = 11, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(foregroundResourceKey) },
        };

    private void UpdateRemoteInstallActionState()
    {
        if (_remoteSkillPreview is not { } preview)
        {
            InstallRemoteSkillsButton.IsEnabled = false;
            return;
        }

        var selectedCount = preview.Candidates.Count(c => _selectedRemoteSkillIds.Contains(c.Id));
        InstallRemoteSkillsButton.IsEnabled = selectedCount > 0 && !_installingRemoteSkills;
        InstallRemoteSkillsButton.Content = preview.Candidates.Count > 1
            ? string.Format(HubStrings.Get("SkillsUrlInstallSelectedFormat"), selectedCount)
            : HubStrings.Get("SkillsUrlInstallAction");
    }

    private async Task InstallSelectedRemoteSkillsAsync()
    {
        if (_installingRemoteSkills || _remoteSkillPreview is not { } preview || TopLevel.GetTopLevel(this) is not { } top) return;
        var owner = top as Window;

        var chosen = preview.Candidates.Where(c => _selectedRemoteSkillIds.Contains(c.Id)).ToArray();
        if (chosen.Length == 0) return;

        var existingGlobal = new HashSet<string>(_cachedGlobalSkills.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        var conflicts = chosen.Where(c => existingGlobal.Contains(c.Id)).Select(c => c.Id).ToArray();
        if (conflicts.Length > 0)
        {
            var message = conflicts.Length == 1
                ? string.Format(HubStrings.Get("SkillOverwriteMessageFormat"), conflicts[0])
                : string.Format(HubStrings.Get("SkillsUrlOverwriteMultiMessageFormat"), string.Join(", ", conflicts));
            var answer = await HubDialog.ShowAsync(
                owner, HubStrings.Get("SkillOverwriteTitle"), message,
                HubDialogButtons.OkCancel, primaryCaption: HubStrings.Get("SkillOverwriteAction"));
            if (answer != HubDialogResult.Ok || !ReferenceEquals(_remoteSkillPreview, preview)) return;
        }

        _installingRemoteSkills = true;
        SetRemoteSkillFetchBusy(false);
        UpdateRemoteInstallActionState();

        var installedCount = 0;
        var failures = new List<string>();
        try
        {
            var dataRoot = _workspace.Store.Root;
            var overwriteSet = new HashSet<string>(conflicts, StringComparer.OrdinalIgnoreCase);
            await Task.Run(() =>
            {
                foreach (var candidate in chosen)
                {
                    var res = SkillRemoteInstaller.InstallCandidate(dataRoot, candidate, allowOverwrite: overwriteSet.Contains(candidate.Id));
                    if (res.Imported) installedCount++;
                    else failures.Add($"{candidate.Id} ({res.Message})");
                }
            });
        }
        finally
        {
            _installingRemoteSkills = false;
            if (!ReferenceEquals(_remoteSkillPreview, preview))
                preview.Dispose();
        }

        if (installedCount > 0)
        {
            CloseSkillUrlPanel();
            if (!string.IsNullOrEmpty(SkillSearchBox.Text)) SkillSearchBox.Text = "";
            RefreshSkillsFromDisk();
        }
        else
        {
            SetRemoteSkillFetchBusy(false);
            UpdateRemoteInstallActionState();
        }

        if (failures.Count > 0)
        {
            var msg = installedCount > 0
                ? string.Format(HubStrings.Get("SkillsUrlInstallPartialFailureFormat"), installedCount, string.Join("; ", failures))
                : string.Join("\n", failures);
            await HubDialog.ShowAsync(owner, HubStrings.Get("OperationFailed"), msg);
        }
    }

    private static string FormatSkillByteSize(long bytes)
        => bytes < 1024 ? $"{bytes} B"
            : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KiB"
            : $"{bytes / (1024.0 * 1024.0):0.##} MiB";

    private void RefreshSkillsFromDisk()
    {
        _cachedGlobalSkills = SkillStore.ScanGlobal(_workspace?.Store.Root, includeResources: true);
        _skillsDirty = false;
        _chat?.InvalidateSkillsCache();
        RenderSkills();
    }

    private void RenderSkills()
    {
        var entries = SkillStore.ApplyState(_cachedGlobalSkills, includeAxmolBuiltIns: true, _preferences.DisabledSkills);
        var query = (SkillSearchBox.Text ?? "").Trim();
        var visible = query.Length == 0
            ? entries
            : entries.Where(e => e.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                                 || e.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                     .ToArray();

        SkillsListHost.Children.Clear();
        SkillsEmptyText.IsVisible = visible.Count == 0;
        if (visible.Count == 0)
        {
            SkillsEmptyText.Text = HubStrings.Get(query.Length > 0 ? "SkillsSearchEmptyHint" : "SkillsEmptyHint");
            return;
        }

        AddSkillSection(HubStrings.Get("SkillsSectionInstalled"),
            visible.Where(e => e.Source == SkillSource.Global).ToArray());
        AddSkillSection(HubStrings.Get("SkillsSectionBuiltIn"),
            visible.Where(e => e.Source == SkillSource.BuiltIn && !AxmolSkillCatalog.IsAxmolWorkspaceOnly(e.Id)).ToArray());
        AddSkillSection(HubStrings.Get("SkillsSectionBuiltInAxmol"),
            visible.Where(e => e.Source == SkillSource.BuiltIn && AxmolSkillCatalog.IsAxmolWorkspaceOnly(e.Id)).ToArray());
    }

    private void AddSkillSection(string heading, IReadOnlyList<SkillEntry> items)
    {
        if (items.Count == 0) return;
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 12,
            Classes = { "muted" },
            Margin = new Thickness(2, 0, 0, 2),
        });
        foreach (var entry in items)
            section.Children.Add(BuildSkillRow(entry));
        SkillsListHost.Children.Add(section);
    }

    private Control BuildSkillRow(SkillEntry entry)
    {
        var toggle = new CheckBox
        {
            IsChecked = entry.Enabled,
            IsEnabled = !entry.Shadowed,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
        };
        if (!entry.Shadowed)
            toggle.IsCheckedChanged += (_, _) => ToggleSkillEnabled(entry.Id, toggle.IsChecked == true);

        var header = new WrapPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock
        {
            Text = entry.Id,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 1),
        });
        if (entry.ResourceFiles.Count > 0)
        {
            header.Children.Add(new TextBlock
            {
                Text = string.Format(HubStrings.Get("SkillFilesCountFormat"), entry.ResourceFiles.Count),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 1),
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.TextTertiary"),
            });
        }
        if (entry.Shadowed)
            header.Children.Add(BuildSkillTag(HubStrings.Get("SkillShadowedTag"), "Hub.TextTertiary"));

        var textStack = new StackPanel { Spacing = 2 };
        textStack.Children.Add(header);
        if (entry.Description.Length > 0)
        {
            textStack.Children.Add(new TextBlock
            {
                Text = entry.Description,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12,
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.TextSecondary"),
            });
        }

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
        };
        row.Children.Add(toggle);
        Grid.SetColumn(textStack, 1);
        row.Children.Add(textStack);

        if (entry.Source == SkillSource.Global && entry.DirectoryPath is { } dir)
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "skill-row-actions" },
            };
            var openButton = new Button
            {
                Content = HubActionIcon.Create("Hub.Icon.Folder"),
                Classes = { "quiet", "icon-square" },
                Margin = new Thickness(0),
            };
            ToolTip.SetTip(openButton, HubStrings.Get("OpenFolder"));
            openButton.Click += (_, _) => _openFolder(dir);

            var deleteButton = new Button
            {
                Content = BuildRemoveIcon(),
                Classes = { "quiet", "icon-square" },
                Margin = new Thickness(0),
            };
            ToolTip.SetTip(deleteButton, HubStrings.Get("SkillDeleteAction"));
            deleteButton.Click += async (_, _) => await DeleteGlobalSkillAsync(entry.Id);

            actions.Children.Add(openButton);
            actions.Children.Add(deleteButton);
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);
        }

        var border = new Border
        {
            Classes = { "skill-row" },
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            BorderThickness = new Thickness(1),
            Child = row,
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Hub.BorderSubtle"),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("Hub.Surface"),
        };
        var tooltip = string.Join("\n\n", new[] { entry.Description, entry.DirectoryPath }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        if (tooltip.Length > 0) ToolTip.SetTip(border, tooltip);
        return border;
    }

    private void ToggleSkillEnabled(string id, bool enabled)
    {
        var updated = new List<string>(_preferences.DisabledSkills);
        var normalized = id.ToLowerInvariant();
        if (enabled) updated.RemoveAll(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
        else if (!updated.Any(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase))) updated.Add(normalized);
        _preferences.DisabledSkills = updated;
        _preferencesStore.Save(_preferences);
        RenderSkills();
    }

    private async Task OpenSkillsFolderAsync()
    {
        if (SkillStore.GlobalRoot(_workspace?.Store.Root) is not { } root) return;
        try
        {
            Directory.CreateDirectory(root);
            _openFolder(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await HubDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, HubStrings.Get("OperationFailed"), ex.Message);
        }
    }

    private async Task ImportSkillFolderAsync()
    {
        var path = await Pickers.PickLocalFolderAsync(this, HubStrings.Get("SkillsSelectFolderTitle"), notifyNotLocal: true);
        if (path is null || TopLevel.GetTopLevel(this) is not { } top) return;
        await RunImportAsync(top, overwriteId => SkillStore.ImportFolder(_workspace.Store.Root, path, overwriteId));
    }

    private async Task ImportSkillZipAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var picked = await Pickers.PickFileAsync(top, HubStrings.Get("SkillsSelectZipTitle"),
            [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }]);
        if (picked.Outcome == PickOutcome.NotLocal)
        {
            await HubDialog.ShowAsync(top as Window, HubStrings.Get("OperationFailed"), HubStrings.Get("LocalPathRequired"));
            return;
        }
        if (picked.Outcome != PickOutcome.Picked) return;
        await RunImportAsync(top, overwriteId => SkillStore.ImportZip(_workspace.Store.Root, picked.Path!, overwriteId));
    }

    private async Task RunImportAsync(TopLevel top, Func<string?, SkillImportResult> import)
    {
        var owner = top as Window;
        var result = await Task.Run(() => import(null));
        if (result.AlreadyExists)
        {
            var answer = await HubDialog.ShowAsync(
                owner,
                HubStrings.Get("SkillOverwriteTitle"),
                string.Format(HubStrings.Get("SkillOverwriteMessageFormat"), result.SkillId),
                HubDialogButtons.OkCancel,
                primaryCaption: HubStrings.Get("SkillOverwriteAction"));
            if (answer != HubDialogResult.Ok) return;
            result = await Task.Run(() => import(result.SkillId));
        }

        if (!result.Imported)
        {
            await HubDialog.ShowAsync(owner, HubStrings.Get("OperationFailed"), result.Message);
            return;
        }
        RefreshSkillsFromDisk();
    }

    private async Task DeleteGlobalSkillAsync(string skillId)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        var answer = await HubDialog.ShowAsync(
            owner,
            HubStrings.Get("SkillDeleteTitle"),
            string.Format(HubStrings.Get("SkillDeleteMessageFormat"), skillId),
            HubDialogButtons.OkCancel,
            danger: true,
            primaryCaption: HubStrings.Get("SkillDeleteAction"));
        if (answer != HubDialogResult.Ok) return;

        var result = await SkillStore.DeleteGlobalAsync(_workspace.Store.Root, skillId);
        if (result.Kind != FileOperationResultKind.Succeeded)
        {
            await HubDialog.ShowAsync(owner, HubStrings.Get("OperationFailed"), result.Error ?? "");
            return;
        }
        RefreshSkillsFromDisk();
    }
}
