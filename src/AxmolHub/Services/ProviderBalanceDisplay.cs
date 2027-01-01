using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// Shared formatting and UI builders for provider balance and quota readings, reused by both
/// Settings provider cards and the Chat model settings popup so layout, wording, and colors stay in sync.
/// </summary>
internal static class ProviderBalanceDisplay
{
    internal static string SectionTitle(ModelProvider provider) => provider.Balance?.Type switch
    {
        AiProviderBalance.AntigravityCli => HubStrings.Get("ProviderQuotaTitle"),
        AiProviderBalance.OpenRouterKey => HubStrings.Get("ProviderKeyQuotaTitle"),
        _ => HubStrings.Get("ProviderBalanceTitle"),
    };

    internal static string FormatMoney(string? currency, decimal amount)
        => $"{(currency?.ToUpperInvariant() switch { "CNY" or "RMB" or "JPY" => "¥", "EUR" => "€", "GBP" => "£", _ => "$" })}{amount.ToString("0.00", CultureInfo.InvariantCulture)}";

    internal static string FormatUpdated(DateTimeOffset checkedAt)
        => string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceUpdatedFormat"), checkedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));

    internal static string FormatWindowLabel(ProviderBalanceQuotaBucket bucket, bool shortLabel = false)
    {
        var window = bucket.Window.Trim().ToLowerInvariant();
        if (window is "5h" or "five_hour" || bucket.Id.Contains("5h", StringComparison.OrdinalIgnoreCase))
            return HubStrings.Get("ProviderBalanceWindow5h");
        if (window is "weekly" or "week" || bucket.Id.Contains("weekly", StringComparison.OrdinalIgnoreCase))
            return HubStrings.Get(shortLabel ? "ProviderBalanceWindowWeeklyShort" : "ProviderBalanceWindowWeekly");
        return bucket.Window;
    }

    internal static string FormatError(ProviderBalanceSnapshot snapshot)
        => snapshot.IsTimeout ? HubStrings.Get("ProviderBalanceTimeout")
            : !string.IsNullOrWhiteSpace(snapshot.Error) ? $"{HubStrings.Get("ProviderBalanceFetchFailed")}（{snapshot.Error}）"
            : HubStrings.Get("ProviderBalanceFetchFailed");

    internal static string ShortGroupLabel(string name)
        => name.Contains("Claude", StringComparison.OrdinalIgnoreCase) && name.Contains("GPT", StringComparison.OrdinalIgnoreCase) ? "Claude/GPT"
            : name.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ? "Gemini"
            : name;

    internal static string CompactSummary(ProviderBalanceSnapshot snapshot, string? modelName = null, bool shortWindows = false)
    {
        if (snapshot.IsError) return FormatError(snapshot);
        return snapshot.Kind switch
        {
            ProviderBalanceKind.Currency when snapshot.Currencies.Count > 0 => FormatCurrencySummary(snapshot.Currencies[0], snapshot.SeverityForModel(modelName)),
            ProviderBalanceKind.KeyLimit => FormatKeyLimit(snapshot.KeyCurrency, snapshot.KeyUsed ?? 0m, snapshot.KeyLimit, includePct: true),
            ProviderBalanceKind.QuotaWindows when !string.IsNullOrWhiteSpace(modelName)
                => snapshot.SelectQuotaGroupForModel(modelName) is { } g ? FormatGroupBuckets(g, shortWindows) : "",
            ProviderBalanceKind.QuotaWindows
                => string.Join("   ", snapshot.QuotaGroups.Select(g => $"{ShortGroupLabel(g.Name)} {FormatGroupBuckets(g, shortWindows)}")),
            _ => "",
        };
    }

    private static string FormatCurrencySummary(ProviderBalanceCurrencyItem item, ProviderBalanceSeverity severity)
    {
        var amount = FormatMoney(item.Currency, item.Total);
        return severity switch
        {
            ProviderBalanceSeverity.Exhausted => $"{HubStrings.Get("ProviderBalanceExhausted")} · {amount}",
            ProviderBalanceSeverity.Warning => $"{HubStrings.Get("ProviderBalanceLow")} · {amount}",
            _ => amount,
        };
    }

    private static string FormatKeyLimit(string currency, decimal used, decimal? limit, bool includePct)
    {
        var usedStr = FormatMoney(currency, used);
        if (limit is not > 0m) return string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceKeyUsedOnlyFormat"), usedStr);
        var text = string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceKeyUsedLimitFormat"), usedStr, FormatMoney(currency, limit.Value));
        return includePct ? $"{text} ({(int)Math.Round(Math.Clamp((double)(used / limit.Value), 0, 1) * 100)}%)" : text;
    }

    internal static string FormatGroupBuckets(ProviderBalanceQuotaGroup group, bool shortWindows = false)
        => string.Join(" · ", group.Buckets.Select(b => $"{FormatWindowLabel(b, shortWindows)} {Percent(b.RemainingFraction)}%"));

    internal static int Percent(double fraction) => (int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * 100.0);

    internal static string SeverityTextBrushKey(ProviderBalanceSeverity severity) => severity switch
    {
        ProviderBalanceSeverity.Exhausted or ProviderBalanceSeverity.Error => "Hub.DangerText",
        ProviderBalanceSeverity.Warning => "Hub.WarningText",
        _ => "Hub.SuccessText",
    };

    internal static TextBlock Text(string text, string brushKey, double size = 12, FontWeight? weight = null, bool wrap = false, bool trim = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None,
        };
        block.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
        return block;
    }

    internal static Border BuildDivider()
    {
        var divider = new Border { Height = 1 };
        divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.BorderSubtle"));
        return divider;
    }

    internal static Avalonia.Controls.Shapes.Path BuildChevron(bool expanded, double size = 10)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Data = Application.Current?.TryFindResource("Hub.Icon.ChevronRight", out var geo) == true ? geo as Geometry : null,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new RotateTransform(expanded ? 90 : 0),
        };
        path.Bind(Avalonia.Controls.Shapes.Path.FillProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        return path;
    }

    internal static Border MakeHoverRow(Control child, Action onClick)
    {
        var row = new Border { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = child };
        row.PointerPressed += (_, e) =>
        {
            if (e.Handled || !e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            onClick();
        };
        row.PointerEntered += (_, _) => row.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceHover"));
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        return row;
    }

    internal static Control BuildProgressBar(double ratio, bool isUsage, double height = 5)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        var track = new Border { Height = height, CornerRadius = new CornerRadius(height / 2.0), ClipToBounds = true };
        track.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Hub.SurfaceSunken"));
        var fill = new Border { Height = height, CornerRadius = new CornerRadius(height / 2.0), HorizontalAlignment = HorizontalAlignment.Left };
        var fillKey = isUsage
            ? (clamped >= 0.95 ? "Hub.Danger" : clamped >= 0.75 ? "Hub.WarningText" : "Hub.Link")
            : (clamped <= 0.0001 ? "Hub.Danger" : clamped <= 0.20 ? "Hub.WarningText" : "Hub.Success");
        fill.Bind(Border.BackgroundProperty, new DynamicResourceExtension(fillKey));
        track.Child = fill;
        track.SizeChanged += (_, e) => fill.Width = Math.Max(clamped > 0 ? height : 0, e.NewSize.Width * clamped);
        return track;
    }

    internal static Control BuildDetailContent(
        ModelProvider provider,
        ProviderBalanceSnapshot snapshot,
        string? modelName,
        Action onRetry,
        bool compact,
        bool includeSecondaryGroup,
        bool showUpdated)
    {
        var panel = new StackPanel { Spacing = compact ? 5 : 8 };
        if (snapshot.IsError)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(Text(FormatError(snapshot), "Hub.DangerText", compact ? 11.5 : 12, wrap: true));
            var retry = new Button { Classes = { "compact" }, Content = HubStrings.Get("ProviderBalanceRetry"), Padding = new Thickness(compact ? 8 : 10, compact ? 2 : 3), MinHeight = 0 };
            retry.Click += (_, _) => onRetry();
            Grid.SetColumn(retry, 1);
            row.Children.Add(retry);
            panel.Children.Add(row);
        }
        else if (snapshot.Kind == ProviderBalanceKind.Currency)
        {
            var paidKey = provider.Balance?.Type == AiProviderBalance.OrcaRouter ? "ProviderBalancePaidFormat" : "ProviderBalanceToppedUpFormat";
            var severity = snapshot.SeverityForModel(modelName);
            var items = compact ? snapshot.Currencies.Take(1) : snapshot.Currencies;
            foreach (var item in items)
            {
                var stack = compact ? (Panel)new StackPanel { Spacing = 2 } : new WrapPanel { Orientation = Orientation.Horizontal };
                var amount = compact ? FormatCurrencySummary(item, severity) : FormatMoney(item.Currency, item.Total);
                var total = Text($"{amount} {item.Currency}", SeverityTextBrushKey(severity), 12.5, FontWeight.SemiBold);
                if (!compact) total.Margin = new Thickness(0, 0, 12, 0);
                stack.Children.Add(total);

                var parts = new List<string>(2);
                if (item.Granted is { } g) parts.Add(string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceGrantedFormat"), FormatMoney(item.Currency, g)));
                if (item.ToppedUp is { } t) parts.Add(string.Format(CultureInfo.CurrentCulture, HubStrings.Get(paidKey), FormatMoney(item.Currency, t)));
                if (parts.Count > 0) stack.Children.Add(Text(string.Join(" · ", parts), "Hub.TextSecondary", compact ? 11.5 : 12));
                panel.Children.Add(stack);
            }
        }
        else if (snapshot.Kind == ProviderBalanceKind.KeyLimit)
        {
            var used = snapshot.KeyUsed ?? 0m;
            panel.Children.Add(Text(FormatKeyLimit(snapshot.KeyCurrency, used, snapshot.KeyLimit, includePct: compact), SeverityTextBrushKey(snapshot.SeverityForModel(modelName)), 12, compact ? FontWeight.Normal : FontWeight.Medium));
            if (snapshot.KeyLimit is > 0m)
                panel.Children.Add(BuildProgressBar((double)Math.Clamp(used / snapshot.KeyLimit.Value, 0m, 1m), isUsage: true, height: compact ? 4 : 5));

            var meta = new WrapPanel { Orientation = Orientation.Horizontal };
            if (!compact && snapshot.KeyDailyUsed is { } daily)
            {
                var dailyText = Text(string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceKeyDailyFormat"), FormatMoney(snapshot.KeyCurrency, daily)), "Hub.TextSecondary", 11.5);
                dailyText.Margin = new Thickness(0, 0, 12, 0);
                meta.Children.Add(dailyText);
            }
            meta.Children.Add(Text(HubStrings.Get("ProviderBalanceKeyScopeNote"), "Hub.TextTertiary", compact ? 11 : 11.5, wrap: compact));
            panel.Children.Add(meta);
        }
        else if (snapshot.Kind == ProviderBalanceKind.QuotaWindows)
        {
            var groups = compact && !string.IsNullOrWhiteSpace(modelName)
                ? (snapshot.SelectQuotaGroupForModel(modelName) is { } selected ? [selected] : snapshot.QuotaGroups.Take(1))
                : snapshot.QuotaGroups;
            foreach (var group in groups)
                panel.Children.Add(BuildQuotaGroupDetail(group, compact));
            if (compact && includeSecondaryGroup)
            {
                var primary = snapshot.SelectQuotaGroupForModel(modelName);
                foreach (var other in snapshot.QuotaGroups.Where(g => !ReferenceEquals(g, primary)))
                    panel.Children.Add(Text($"{ShortGroupLabel(other.Name)}  {FormatGroupBuckets(other)}", "Hub.TextTertiary", 11, trim: true));
            }
        }

        if (showUpdated)
        {
            var updated = Text(FormatUpdated(snapshot.CheckedAt), "Hub.TextTertiary", 11);
            updated.HorizontalAlignment = HorizontalAlignment.Right;
            panel.Children.Add(updated);
        }
        return panel;
    }

    private static Control BuildQuotaGroupDetail(ProviderBalanceQuotaGroup group, bool compact)
    {
        var panel = new StackPanel { Spacing = compact ? 5 : 6 };
        if (!compact && !string.IsNullOrWhiteSpace(group.Name))
            panel.Children.Add(Text(group.Name, "Hub.TextPrimary", 12, FontWeight.SemiBold));

        foreach (var bucket in group.Buckets)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(Text(FormatWindowLabel(bucket), "Hub.TextSecondary", 11.5));
            var pct = Percent(bucket.RemainingFraction);
            var reset = bucket.ResetTime is { } dt
                ? string.Format(CultureInfo.CurrentCulture, HubStrings.Get("ProviderBalanceResetFormat"), dt.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture))
                : "";
            var brush = bucket.RemainingFraction <= 0.0001 ? "Hub.DangerText" : bucket.RemainingFraction <= 0.20 ? "Hub.WarningText" : "Hub.SuccessText";
            var right = Text(reset.Length > 0 ? $"{pct}% · {reset}" : $"{pct}%", brush, 11.5, bucket.RemainingFraction <= 0.0001 ? FontWeight.SemiBold : FontWeight.Normal);
            Grid.SetColumn(right, 2);
            row.Children.Add(right);
            panel.Children.Add(new StackPanel { Spacing = 3, Children = { row, BuildProgressBar(bucket.RemainingFraction, isUsage: false, height: compact ? 4 : 5) } });
        }
        return panel;
    }

    internal static Button BuildRefreshButton(bool refreshing, Action onRefresh, double iconSize = 12)
    {
        var icon = HubActionIcon.Create("Hub.Icon.Refresh", size: iconSize, strokeThickness: 1.45);
        icon.RenderTransformOrigin = RelativePoint.Center;
        icon.RenderTransform = new RotateTransform();
        var button = new Button { Classes = { "balance-refresh" }, IsEnabled = !refreshing, Content = icon };
        button.Classes.Set("spinning", refreshing);
        ToolTip.SetTip(button, HubStrings.Get("ProviderBalanceRefreshTip"));
        button.Click += (_, e) => { e.Handled = true; button.Classes.Add("spinning"); button.IsEnabled = false; onRefresh(); };
        return button;
    }
}
