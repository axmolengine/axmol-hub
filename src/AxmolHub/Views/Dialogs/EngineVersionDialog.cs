using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The engine install picker: tabbed by Official releases / Pre-releases / Archive, with major-version
/// groups on the Pre-releases and Archive tabs, per-row release notes, and one-click install.
///
/// The list comes from <see cref="EngineReleases"/>: the remote index pulled at startup or refreshed
/// here, or the built-in manifest when fetching fails. Versions aren't enumerated in code — where
/// versions come from is a data question, not a code question.
/// Returns <c>null</c> = user cancelled, in which case not a single byte should be downloaded.
/// </summary>
public sealed class EngineVersionDialog : Window
{
    private enum ReleaseTab { Stable, Preview, Archive }

    private readonly EngineReleases _catalog;
    private readonly Func<Task<bool>> _refreshIndex;
    private readonly Func<EngineRelease, bool> _isInFlight;
    private readonly Action<string, string?>? _onDownloadSourceChanged;

    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };
    private readonly StackPanel _listHost = new() { Spacing = 18, Margin = new Thickness(24, 16, 24, 20) };
    private readonly StackPanel _tabsRow = new() { Orientation = Orientation.Horizontal, Spacing = 24 };
    private readonly TextBlock _indexStatus = new() { Name = "EngineIndexStatus", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshButton;

    // Footer download-source picker and optional inline custom URL bar.
    private readonly Button _sourceButton;
    private readonly Ellipse _sourceDot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sourceLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _customSourceBar;
    private readonly TextBox _customSourceBox;
    private readonly TextBlock _customSourceStatus;
    private readonly Button _customSourceSave;

    private string _downloadSource;
    private string _savedDownloadSource;
    private string? _customDownloadSource;
    private ReleaseTab _activeTab = ReleaseTab.Stable;
    private EngineReleasePartitions _partitions = new([], [], []);
    private EngineRelease? _selected;

    public EngineRelease? Selected => _selected;

    private EngineVersionDialog(
        EngineReleases catalog,
        string? preferredVersion,
        Func<Task<bool>> refreshIndex,
        string downloadSource,
        Func<EngineRelease, bool> isInFlight,
        string? customDownloadSource,
        Action<string, string?>? onDownloadSourceChanged)
    {
        _catalog = catalog;
        _refreshIndex = refreshIndex;
        _isInFlight = isInFlight;
        _downloadSource = DownloadSources.Normalize(downloadSource);
        _savedDownloadSource = _downloadSource;
        _customDownloadSource = string.IsNullOrWhiteSpace(customDownloadSource) ? null : customDownloadSource.Trim();
        _onDownloadSourceChanged = onDownloadSourceChanged;

        Title = HubStrings.Get("InstallEngineTitle");
        Width = 760;
        Height = 560;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var chrome = new HubDialogChrome(this, "CloseWindow", () => Close(HubDialogResult.Cancel));

        // Header subtitle + tabs bar (no duplicate title — HubDialogChrome already owns the title).
        var headerBlock = new StackPanel { Spacing = 0 };
        var subtitle = new TextBlock
        {
            Text = HubStrings.Get("EngineVersionHint"),
            Classes = { "muted" },
            Margin = new Thickness(24, 14, 24, 12),
        };
        headerBlock.Children.Add(subtitle);

        var tabStripBorder = new Border
        {
            Padding = new Thickness(24, 0, 24, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _tabsRow,
        };
        tabStripBorder.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        headerBlock.Children.Add(tabStripBorder);

        // Scrollable body.
        _scroll.Content = _listHost;

        // Optional inline custom download source editor (shown only when Custom is selected and needs editing).
        _customSourceBox = new TextBox
        {
            Text = _customDownloadSource ?? "",
            PlaceholderText = "https://example.com/axmol/axmol-{version}.zip",
            FontSize = 12,
            MinHeight = 30,
            Margin = new Thickness(0),
        };
        _customSourceStatus = new TextBlock
        {
            Classes = { "danger" },
            FontSize = 11.5,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0),
        };
        _customSourceSave = new Button
        {
            Content = HubStrings.Get("Save"),
            Classes = { "compact", "primary" },
            Margin = new Thickness(8, 0, 0, 0),
            MinHeight = 30,
        };
        _customSourceSave.Click += (_, _) => ApplyCustomDownloadSource();
        _customSourceBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ApplyCustomDownloadSource();
            }
        };
        _customSourceBox.TextChanged += (_, _) => _customSourceStatus.IsVisible = false;

        var customRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        customRow.Children.Add(_customSourceBox);
        Grid.SetColumn(_customSourceSave, 1);
        customRow.Children.Add(_customSourceSave);

        var customStack = new StackPanel { Spacing = 4 };
        customStack.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("CustomDownloadSourceHint"),
            Classes = { "muted" },
            FontSize = 11,
        });
        customStack.Children.Add(customRow);
        customStack.Children.Add(_customSourceStatus);

        _customSourceBar = new Border
        {
            Padding = new Thickness(24, 10, 24, 10),
            BorderThickness = new Thickness(0, 1, 0, 0),
            IsVisible = false,
            Child = customStack,
        };
        _customSourceBar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceAlt"));
        _customSourceBar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));

        // Footer bar: download source dropdown on the left, index status + refresh on the right.
        var caret = new Avalonia.Controls.Shapes.Path
        {
            // Hub.Icon.Caret's geometry is ~2:1 (11x5.4). Matching its aspect ratio prevents
            // Stretch.Uniform from pinning the chevron to the top of a square box.
            Width = 10,
            Height = 5,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 1, 0, 0),
        };
        if (Application.Current?.TryFindResource("Hub.Icon.Caret", null, out var caretRes) == true && caretRes is Geometry caretGeo)
            caret.Data = caretGeo;
        caret.Bind(Shape.StrokeProperty, new DynamicResourceExtension("Hub.TextSecondary"));

        var sourceButtonContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sourceButtonContent.Children.Add(_sourceDot);
        sourceButtonContent.Children.Add(_sourceLabel);
        sourceButtonContent.Children.Add(caret);

        _sourceButton = new Button
        {
            Name = "EngineDownloadSourceButton",
            Classes = { "engine-source-picker" },
            Content = sourceButtonContent,
        };
        _sourceButton.Click += (_, _) => OpenDownloadSourceMenu();

        var footerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        footerLeft.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("DownloadSourceLabel"),
            Classes = { "muted" },
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        footerLeft.Children.Add(_sourceButton);

        _indexStatus.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        _refreshButton = new Button
        {
            Name = "RefreshEngineVersions",
            Content = HubActionIcon.Create("Hub.Icon.Refresh"),
            Classes = { "icon-square", "quiet" },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        ToolTip.SetTip(_refreshButton, HubStrings.Get("EngineIndexRefresh"));
        Avalonia.Automation.AutomationProperties.SetName(_refreshButton, HubStrings.Get("EngineIndexRefresh"));
        _refreshButton.Click += async (_, _) => await RefreshIndexAsync();

        var footerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        footerRight.Children.Add(_indexStatus);
        footerRight.Children.Add(_refreshButton);

        var footerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        footerGrid.Children.Add(footerLeft);
        Grid.SetColumn(footerRight, 2);
        footerGrid.Children.Add(footerRight);

        var footerBar = new Border
        {
            Padding = new Thickness(24, 11, 24, 11),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerGrid,
        };
        footerBar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceChrome"));
        footerBar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));

        // Assemble root layout.
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") };
        Grid.SetRow(chrome.Header, 0);
        Grid.SetRow(headerBlock, 1);
        Grid.SetRow(_scroll, 2);
        Grid.SetRow(_customSourceBar, 3);
        Grid.SetRow(footerBar, 4);

        root.Children.Add(chrome.Header);
        root.Children.Add(headerBlock);
        root.Children.Add(_scroll);
        root.Children.Add(_customSourceBar);
        root.Children.Add(footerBar);

        Content = chrome.WrapSurface(root);

        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_customSourceBar.IsVisible && _customSourceBox.IsFocused)
            {
                _customSourceBar.IsVisible = false;
                _customSourceStatus.IsVisible = false;
                if (_downloadSource == DownloadSources.CustomId
                    && DownloadSources.Validate(_downloadSource, _customDownloadSource) is not null)
                {
                    _downloadSource = _savedDownloadSource;
                    UpdateDownloadSourceUi();
                }
                e.Handled = true;
                return;
            }
            Close(HubDialogResult.Cancel);
            e.Handled = true;
        };

        UpdateDownloadSourceUi();
        UpdateIndexStatus(refreshed: null);
        LoadCatalog(preferredVersion);
    }

    private void LoadCatalog(string? preferredVersion)
    {
        _partitions = EngineReleases.Partition(_catalog.All());
        if (_partitions.Stable.Count == 0 && _partitions.Preview.Count > 0)
            _activeTab = ReleaseTab.Preview;
        else if (_partitions.Stable.Count == 0 && _partitions.Archived.Count > 0)
            _activeTab = ReleaseTab.Archive;
        else
            _activeTab = ReleaseTab.Stable;

        // Keep Stable as default unless the caller explicitly asked for a version that only lives in another tab
        // and that version is not yet installed.
        if (!string.IsNullOrWhiteSpace(preferredVersion))
        {
            if (_partitions.Preview.Any(r => r.Version == preferredVersion && !r.Installed))
                _activeTab = ReleaseTab.Preview;
            else if (_partitions.Archived.Any(r => r.Version == preferredVersion && !r.Installed))
                _activeTab = ReleaseTab.Archive;
        }

        RenderTabs();
        RenderActiveTab();
    }

    private void RenderTabs()
    {
        _tabsRow.Children.Clear();
        _tabsRow.Children.Add(BuildTabButton(ReleaseTab.Stable, HubStrings.Get("EngineTabStable"), badge: null, accentBadge: false));

        var previewBadge = _partitions.Preview.Count > 0 ? _partitions.Preview[0].PreviewTagLabel : null;
        _tabsRow.Children.Add(BuildTabButton(ReleaseTab.Preview, HubStrings.Get("EngineTabPreview"), previewBadge, accentBadge: true));

        var archiveBadge = _partitions.Archived.Count > 0
            ? _partitions.Archived.Count.ToString(CultureInfo.InvariantCulture)
            : null;
        _tabsRow.Children.Add(BuildTabButton(ReleaseTab.Archive, HubStrings.Get("EngineTabArchive"), archiveBadge, accentBadge: false));
    }

    private Control BuildTabButton(ReleaseTab tab, string label, string? badge, bool accentBadge)
    {
        var active = _activeTab == tab;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Classes = { "tab-label" },
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (badge is { Length: > 0 })
        {
            var pillText = new TextBlock
            {
                Text = badge,
                FontSize = 11,
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            pillText.Bind(TextBlock.ForegroundProperty,
                new DynamicResourceExtension(accentBadge ? "Hub.Link" : "Hub.TextSecondary"));

            var pill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1.5),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = pillText,
            };
            pill.Bind(Border.BackgroundProperty,
                new DynamicResourceExtension(accentBadge ? "Hub.RowSelected" : "Hub.Surface"));
            pill.Bind(Border.BorderBrushProperty,
                new DynamicResourceExtension(accentBadge ? "Hub.AccentBorder" : "Hub.BorderSubtle"));
            row.Children.Add(pill);
        }

        var button = new Button
        {
            Name = "EngineTab_" + tab,
            Classes = { "engine-tab" },
            Content = row,
        };
        button.Classes.Set("active", active);
        button.Click += (_, _) =>
        {
            if (_activeTab == tab) return;
            _activeTab = tab;
            RenderTabs();
            RenderActiveTab();
            _scroll.Offset = default;
        };

        var indicator = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            IsVisible = active,
        };
        indicator.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.Link"));

        var wrapper = new StackPanel { Spacing = 0 };
        wrapper.Children.Add(button);
        wrapper.Children.Add(indicator);
        return wrapper;
    }

    private void RenderActiveTab()
    {
        _listHost.Children.Clear();
        var releases = _activeTab switch
        {
            ReleaseTab.Preview => _partitions.Preview,
            ReleaseTab.Archive => _partitions.Archived,
            _ => _partitions.Stable,
        };

        if (releases.Count == 0)
        {
            var emptyKey = _activeTab switch
            {
                ReleaseTab.Preview => "EngineTabEmptyPreview",
                ReleaseTab.Archive => "EngineTabEmptyArchive",
                _ => "EngineTabEmptyStable",
            };
            _listHost.Children.Add(new TextBlock
            {
                Text = HubStrings.Get(emptyKey),
                Classes = { "muted" },
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0),
            });
            return;
        }

        if (_activeTab == ReleaseTab.Stable)
        {
            var recommendedVersion = releases[0].Version;
            foreach (var release in releases)
                _listHost.Children.Add(BuildReleaseCard(release, !release.Installed && release.Version == recommendedVersion));
            return;
        }

        var groups = releases
            .GroupBy(release => release.Major)
            .OrderByDescending(group => group.Key);

        foreach (var group in groups)
        {
            var section = new StackPanel { Spacing = 10 };
            section.Children.Add(new TextBlock
            {
                Text = $"Axmol {group.Key}",
                Classes = { "muted" },
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
            });

            foreach (var release in group)
                section.Children.Add(BuildReleaseCard(release, isRecommended: false));

            _listHost.Children.Add(section);
        }
    }

    private Control BuildReleaseCard(EngineRelease release, bool isRecommended)
    {
        var inFlight = _isInFlight(release);

        // Left side: engine cube badge + version title + channel/recommended badges.
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(BuildEngineEmblem());

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = "Axmol " + release.Version,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (release.IsLts)
        {
            titleRow.Children.Add(BuildChannelPill(HubStrings.Get("EngineBadgeLts"), isPreview: false));
        }
        else if (release.IsPrerelease)
        {
            titleRow.Children.Add(BuildChannelPill(HubStrings.Get("EngineBadgePreview"), isPreview: true));
        }

        if (isRecommended && !inFlight)
        {
            titleRow.Children.Add(BuildRecommendedPill(HubStrings.Get("EngineBadgeRecommended")));
        }

        left.Children.Add(titleRow);

        // Right side: release date · size | Release notes ↗ | Install / Installed button.
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var metaParts = new List<string>(2);
        if (FormatReleaseDate(release.ReleaseDate) is { Length: > 0 } date) metaParts.Add(date);
        if (release.Package.DownloadBytes is not null) metaParts.Add(Size(release.Package.DownloadBytes));
        if (metaParts.Count > 0)
        {
            right.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                Classes = { "muted" },
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var divider = new Border
            {
                Width = 1,
                Height = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
            right.Children.Add(divider);
        }

        right.Children.Add(BuildReleaseNotesLink(release));
        right.Children.Add(BuildActionControl(release, inFlight));

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(left);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);

        return new Border
        {
            Classes = { "engine-version-card" },
            Child = row,
        };
    }

    private static string? FormatReleaseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return trimmed.Length >= 10 && trimmed[4] == '-' && trimmed[7] == '-' ? trimmed[..10] : trimmed;
    }

    private static Control BuildEngineEmblem()
    {
        var glyph = new Avalonia.Controls.Shapes.Path
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Application.Current?.TryFindResource("Hub.Icon.Installs", null, out var iconRes) == true && iconRes is Geometry iconGeo)
            glyph.Data = iconGeo;
        glyph.Bind(Shape.StrokeProperty, new DynamicResourceExtension("Hub.Link"));

        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = glyph,
        };
        badge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.Surface"));
        badge.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        return badge;
    }

    private static Control BuildChannelPill(string text, bool isPreview)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(TextBlock.ForegroundProperty,
            new DynamicResourceExtension(isPreview ? "Hub.PreviewBadgeForeground" : "Hub.TextSecondary"));

        var pill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        pill.Bind(Border.BackgroundProperty,
            new DynamicResourceExtension(isPreview ? "Hub.PreviewBadgeBackground" : "Hub.SurfaceRaised"));
        pill.Bind(Border.BorderBrushProperty,
            new DynamicResourceExtension(isPreview ? "Hub.PreviewBadgeBorder" : "Hub.BorderSubtle"));
        return pill;
    }

    private static Control BuildRecommendedPill(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Hub.Background"));

        var pill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        pill.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));
        return pill;
    }

    private static Control BuildReleaseNotesLink(EngineRelease release)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Application.Current?.TryFindResource("Hub.Icon.OpenFile", null, out var geoRes) == true && geoRes is Geometry geo)
            icon.Data = geo;

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new TextBlock
        {
            Text = HubStrings.Get("EngineReleaseNotes"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(icon);

        var link = new Button
        {
            Classes = { "engine-release-notes" },
            Content = content,
        };
        ToolTip.SetTip(link, release.ReleaseNotesUrl);
        link.Click += (_, _) => UrlLauncher.TryOpen(release.ReleaseNotesUrl);
        return link;
    }

    private Control BuildActionControl(EngineRelease release, bool inFlight)
    {
        if (release.Installed)
        {
            return new Button
            {
                Content = HubStrings.Get("Installed"),
                Classes = { "engine-installed-state" },
                IsEnabled = false,
            };
        }

        if (inFlight)
        {
            return new Button
            {
                Content = HubStrings.Get("TaskInFlightSuffix"),
                Classes = { "engine-installed-state" },
                IsEnabled = false,
            };
        }

        var install = new Button
        {
            Content = HubStrings.Get("InstallSelected"),
            Classes = { "primary" },
            MinWidth = 76,
            MinHeight = 32,
            Padding = new Thickness(16, 0),
            Margin = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
        };
        install.Click += (_, _) =>
        {
            if (_downloadSource == DownloadSources.CustomId
                && DownloadSources.Validate(_downloadSource, _customDownloadSource) is { } problem)
            {
                _customSourceBar.IsVisible = true;
                _customSourceStatus.Text = HubStrings.Get(problem);
                _customSourceStatus.IsVisible = true;
                _customSourceBox.Focus();
                return;
            }

            _selected = release;
            Close(HubDialogResult.Ok);
        };
        return install;
    }

    private void OpenDownloadSourceMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        foreach (var source in DownloadSources.All)
        {
            var item = new MenuItem
            {
                Header = HubStrings.Get(source.TextKey),
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "EngineDownloadSource",
                IsChecked = source.Id == _downloadSource,
            };
            item.Click += (_, _) => SelectDownloadSource(source.Id);
            menu.Items.Add(item);
        }
        menu.ShowAt(_sourceButton);
    }

    private void SelectDownloadSource(string sourceId)
    {
        var normalized = DownloadSources.Normalize(sourceId);
        _downloadSource = normalized;

        if (normalized == DownloadSources.CustomId)
        {
            var valid = DownloadSources.Validate(normalized, _customDownloadSource) is null;
            _customSourceBox.Text = _customDownloadSource ?? "";
            _customSourceStatus.IsVisible = false;
            _customSourceBar.IsVisible = true;
            if (valid)
            {
                _savedDownloadSource = normalized;
                _onDownloadSourceChanged?.Invoke(normalized, _customDownloadSource);
            }
            else
            {
                _customSourceBox.Focus();
            }
        }
        else
        {
            _savedDownloadSource = normalized;
            _customSourceBar.IsVisible = false;
            _customSourceStatus.IsVisible = false;
            _onDownloadSourceChanged?.Invoke(normalized, _customDownloadSource);
        }

        UpdateDownloadSourceUi();
    }

    private void ApplyCustomDownloadSource()
    {
        var value = (_customSourceBox.Text ?? "").Trim();
        if (DownloadSources.Validate(DownloadSources.CustomId, value) is { } problem)
        {
            _customSourceStatus.Text = HubStrings.Get(problem);
            _customSourceStatus.IsVisible = true;
            return;
        }

        _customDownloadSource = value;
        _downloadSource = DownloadSources.CustomId;
        _savedDownloadSource = _downloadSource;
        _customSourceStatus.IsVisible = false;
        _customSourceBar.IsVisible = false;
        _onDownloadSourceChanged?.Invoke(_downloadSource, _customDownloadSource);
        UpdateDownloadSourceUi();
    }

    private void UpdateDownloadSourceUi()
    {
        var valid = DownloadSources.Validate(_downloadSource, _customDownloadSource) is null;
        _sourceLabel.Text = HubStrings.Get(DownloadSources.TextKey(_downloadSource));
        _sourceDot.Bind(Shape.FillProperty, new DynamicResourceExtension(valid ? "Hub.Success" : "Hub.StatusWorking"));
    }

    private void UpdateIndexStatus(bool? refreshed)
    {
        var key = refreshed switch
        {
            true => "EngineIndexSourceRemote",
            false when _catalog.UsingRemoteIndex => "EngineIndexSourceFailed",
            false => "EngineIndexSourceBuiltIn",
            null => _catalog.UsingRemoteIndex ? "EngineIndexSourceRemote" : "EngineIndexSourceBuiltIn",
        };
        _indexStatus.Text = HubStrings.Get(key);
    }

    private async Task RefreshIndexAsync()
    {
        if (!_refreshButton.IsEnabled) return;
        _refreshButton.IsEnabled = false;
        _indexStatus.Text = HubStrings.Get("EngineIndexSourceRefreshing");
        try
        {
            var refreshed = await _refreshIndex();
            if (!IsVisible) return;
            if (refreshed)
            {
                _partitions = EngineReleases.Partition(_catalog.All());
                RenderTabs();
                RenderActiveTab();
            }
            UpdateIndexStatus(refreshed);
        }
        finally
        {
            _refreshButton.IsEnabled = true;
        }
    }

    public static string Size(long? value) => value is null ? "—" : value >= 1024L * 1024 * 1024
        ? string.Create(CultureInfo.InvariantCulture, $"{value / (1024d * 1024 * 1024):0.0} GB")
        : string.Create(CultureInfo.InvariantCulture, $"{value / (1024d * 1024):0.0} MB");

    public static async Task<EngineRelease?> PickAsync(
        Window? owner,
        EngineReleases catalog,
        string? preferredVersion,
        Func<Task<bool>> refreshIndex,
        string downloadSource = DownloadSources.GitHubId,
        Func<EngineRelease, bool>? isInFlight = null,
        string? customDownloadSource = null,
        Action<string, string?>? onDownloadSourceChanged = null)
    {
        var dialog = new EngineVersionDialog(
            catalog,
            preferredVersion,
            refreshIndex,
            downloadSource,
            isInFlight ?? (_ => false),
            customDownloadSource,
            onDownloadSourceChanged);
        var result = owner is null
            ? await dialog.ShowDialog<HubDialogResult>(null!)
            : await dialog.ShowDialog<HubDialogResult>(owner);

        return result == HubDialogResult.Ok ? dialog.Selected : null;
    }
}
