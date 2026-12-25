using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AxmolHub.Core;

namespace AxmolHub;

public partial class SettingsPage
{
    private MenuFlyout? _skillsImportMenu;
    private IReadOnlyList<SkillEntry> _cachedGlobalSkills = [];
    private bool _skillsDirty = true;

    private void WireSkills()
    {
        ImportSkillButton.Click += (_, _) => OpenSkillsImportMenu();
        OpenSkillsFolderButton.Click += async (_, _) => await OpenSkillsFolderAsync();
        RefreshSkillsButton.Click += (_, _) => RefreshSkillsFromDisk();
        // Listen on TextProperty rather than TextChanged: Avalonia 12 does not raise TextChanged on
        // programmatic Text assignments used by automated checks.
        SkillSearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && _selectedCategory == "skills") RenderSkills();
        };
    }

    private void OpenSkillsImportMenu()
    {
        if (_skillsImportMenu is { IsOpen: true } open)
        {
            open.Hide();
            return;
        }

        var menu = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            VerticalOffset = 4,
        };

        var folderItem = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Folder", HubStrings.Get("SkillsImportFolder"), current: false, minWidth: 156, iconSize: 13),
        };
        folderItem.Click += async (_, _) => await ImportSkillFolderAsync();
        menu.Items.Add(folderItem);

        var zipItem = new MenuItem
        {
            Header = MenuRow.Build("Hub.Icon.Installs", HubStrings.Get("SkillsImportZip"), current: false, minWidth: 156, iconSize: 13),
        };
        zipItem.Click += async (_, _) => await ImportSkillZipAsync();
        menu.Items.Add(zipItem);

        _skillsImportMenu = menu;
        menu.ShowAt(ImportSkillButton);
    }

    private void EnsureSkillsLoadedIfVisible()
    {
        if (_selectedCategory != "skills") return;
        if (_skillsDirty) RefreshSkillsFromDisk();
        else RenderSkills();
    }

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
            visible.Where(e => e.Source == SkillSource.BuiltIn).ToArray());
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
        {
            header.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1),
                Margin = new Thickness(0, 0, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                BorderThickness = new Thickness(1),
                [!Border.BorderBrushProperty] = new DynamicResourceExtension("Hub.BorderSubtle"),
                Child = new TextBlock
                {
                    Text = HubStrings.Get("SkillShadowedTag"),
                    FontSize = 11,
                    [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Hub.TextTertiary"),
                },
            });
        }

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
