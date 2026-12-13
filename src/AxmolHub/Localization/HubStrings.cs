using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using AxmolHub.Core;

namespace AxmolHub;

/// <summary>
/// The Avalonia-side localization adapter. **The copy itself is not here** — it lives in
/// <see cref="HubTexts"/> (Core), backed by embedded JSON locale files.
///
/// Strings are exposed to XAML <c>{DynamicResource ...}</c> via a dedicated detached
/// <see cref="ResourceDictionary"/> that is populated off-tree and swapped atomically into
/// <c>Application.Resources.MergedDictionaries</c>. Writing keys one by one directly into
/// <c>Application.Resources</c> triggers a full visual-tree resource invalidation on every key
/// (~1,470 broadcasts per switch); swapping one merged dictionary reduces that to a single broadcast.
/// </summary>
public static class HubStrings
{
    private sealed class AppliedLocale
    {
        public required string Language;
        public required ResourceDictionary Dictionary;
    }

    private static readonly ConditionalWeakTable<Application, AppliedLocale> Applied = new();

    public static string Language { get; private set; } = HubTexts.DefaultLanguage;

    public static string Get(string key) => HubTexts.Get(key, Language);

    internal static string EngineChannel(string channel) => channel.ToLowerInvariant() switch
    {
        EngineReleases.LtsChannel => Get("EngineBadgeLts"),
        EngineReleases.PreviewChannel => Get("EngineBadgePreview"),
        "local" => Get("EngineChannelLocal"),
        _ => channel,
    };

    internal static string EngineName(EngineEntry engine) => $"Axmol {engine.Version} ({EngineChannel(engine.Channel)})";

    public static string EditorName(EditorBinding binding)
        => binding.Preset.Id == CodeEditors.BuiltInId ? Get("BuiltInEditor") : binding.Preset.DisplayName;

    internal static string FormatRelativeTime(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, (long)elapsed.TotalSeconds);
        if (seconds < 60) return Get("MessageTimeJustNow");
        if (seconds < 3600)
            return string.Format(CultureInfo.CurrentCulture, Get("MessageTimeMinutesAgo"), (int)(seconds / 60));
        if (seconds < 86400)
            return string.Format(CultureInfo.CurrentCulture, Get("MessageTimeHoursAgo"), (int)(seconds / 3600));
        return string.Format(CultureInfo.CurrentCulture, Get("MessageTimeDaysAgo"), (int)(seconds / 86400));
    }

    /// <summary>
    /// Must be called before any window is constructed: <c>DynamicResource</c> resolves by key on
    /// demand, and loading copy after the window is built would leave a batch of labels resolved to
    /// null (with no error, just blank).
    /// </summary>
    public static void Apply(string language, Application application)
    {
        var normalized = HubTexts.Normalize(language);
        Language = normalized;

        var merged = application.Resources.MergedDictionaries;
        if (Applied.TryGetValue(application, out var current))
        {
            var existingIndex = merged.IndexOf(current.Dictionary);
            if (existingIndex >= 0 && current.Language == normalized)
            {
                (application as App)?.RefreshNativeMenuLanguage();
                return;
            }

            var next = BuildDictionary(normalized);
            if (existingIndex >= 0)
            {
                merged[existingIndex] = next;
            }
            else
            {
                merged.Add(next);
            }

            current.Language = normalized;
            current.Dictionary = next;
            (application as App)?.RefreshNativeMenuLanguage();
            return;
        }

        var dictionary = BuildDictionary(normalized);
        merged.Add(dictionary);
        Applied.AddOrUpdate(application, new AppliedLocale
        {
            Language = normalized,
            Dictionary = dictionary,
        });
        (application as App)?.RefreshNativeMenuLanguage();
    }

    private static ResourceDictionary BuildDictionary(string language)
    {
        // Populate while unattached (Owner == null) so Avalonia emits zero notifications per key.
        var dictionary = new ResourceDictionary();
        foreach (var (key, value) in HubTexts.GetTable(language))
        {
            dictionary[key] = value;
        }

        return dictionary;
    }
}

/// <summary>
/// Counterpart of WPF's <c>LocalizedValueConverter</c>: translates the English identifiers in the
/// data (<c>device</c> / <c>Missing</c> / <c>Succeeded</c> …) into UI text.
/// It exists because these values come from Core's domain model, and Core can't store localized copy
/// just for display purposes.
/// </summary>
public sealed class LocalizedValueConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => HubStrings.Get(value?.ToString() ?? "");

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
