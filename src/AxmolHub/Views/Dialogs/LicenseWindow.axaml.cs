using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AxmolHub.Core;
using System.Text;
using System.Text.RegularExpressions;

namespace AxmolHub;

/// <summary>
/// Displays legal documents shipped with Axmol Hub: third-party package licenses and upstream notices, or the
/// localized End-User License Agreement (EULA).
/// </summary>
public partial class LicenseWindow : Window
{
    private enum DocumentKind
    {
        ThirdPartyNotices,
        EndUserLicenseAgreement,
    }

    private static readonly Regex MarkdownLinkRegex = new(@"\[([^\]]+)\]\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex MarkdownInlineRegex = new(@"\*\*([^*]+)\*\*|`([^`]+)`", RegexOptions.Compiled);

    public LicenseWindow() : this(DocumentKind.ThirdPartyNotices)
    {
    }

    private LicenseWindow(DocumentKind kind)
    {
        InitializeComponent();
        new HubDialogChrome(this, "CloseWindow", Close).InstallXamlChrome(ChromeHost);
        LicenseText.Options.EnableHyperlinks = false;
        LicenseText.Options.EnableEmailHyperlinks = false;
        LicenseText.Options.AcceptsTab = false;
        LicenseText.TextArea.Bind(TextArea.SelectionBrushProperty, new DynamicResourceExtension("Hub.Selection"));
        LicenseText.TextArea.Bind(TextArea.SelectionForegroundProperty, new DynamicResourceExtension("Hub.TextPrimary"));

        if (kind == DocumentKind.EndUserLicenseAgreement)
        {
            var isChinese = HubStrings.Language == HubTexts.ChineseLanguage;
            Title = HubStrings.Get("AboutEula");
            LicenseText.WordWrap = true;
            LicenseText.Bind(TextEditor.FontFamilyProperty, new DynamicResourceExtension("Hub.Font.Ui"));
            LicenseText.FontSize = 13.5;
            LicenseText.Text = LoadEulaText(isChinese);
        }
        else
        {
            Title = HubStrings.Get("AboutLicenseNotices");
            LicenseText.Text = LoadLicenseText();
        }

        LicenseCloseButton.Content = HubStrings.Get("Ok");
        LicenseCloseButton.Click += (_, _) => Close();
    }

    internal static Task ShowAsync(Window? owner) => ShowDocumentAsync(owner, DocumentKind.ThirdPartyNotices);

    internal static Task ShowEulaAsync(Window? owner) => ShowDocumentAsync(owner, DocumentKind.EndUserLicenseAgreement);

    private static Task ShowDocumentAsync(Window? owner, DocumentKind kind)
    {
        var dialog = new LicenseWindow(kind);
        if (owner is { IsVisible: true })
        {
            return dialog.ShowDialog(owner);
        }

        dialog.Show();
        return Task.CompletedTask;
    }

    private static string LoadEulaText(bool isChinese)
    {
        var fileName = isChinese ? "eula-zh-cn.md" : "eula-en-us.md";
        var path = Path.Combine(AppContext.BaseDirectory, "eula", fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Required EULA file is missing: {fileName}", path);
        }

        var raw = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = raw.Split('\n');
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            var line = lines[i];
            if (line.StartsWith("### ", StringComparison.Ordinal)) line = line[4..];
            else if (line.StartsWith("## ", StringComparison.Ordinal)) line = line[3..];
            else if (line.StartsWith("# ", StringComparison.Ordinal)) line = line[2..];
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = "• " + line[2..];

            sb.Append(StripInlineMarkdown(line));
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static string StripInlineMarkdown(string line)
    {
        var expandedLinks = MarkdownLinkRegex.Replace(line, m =>
        {
            var label = m.Groups[1].Value;
            var url = m.Groups[2].Value;
            return label == url ? url : $"{label} ({url})";
        });
        return MarkdownInlineRegex.Replace(expandedLinks, m =>
            m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
    }

    private static string LoadLicenseText()
    {
        var licensesDirectory = Path.Combine(AppContext.BaseDirectory, "licenses");
        var content = new StringBuilder();
        AppendFile(content, licensesDirectory, "PackageLicenses.txt", null);
        AppendFile(content, licensesDirectory, "Anthropic.txt", "Anthropic — Apache-2.0 license text");
        AppendFile(content, licensesDirectory, "Google.GenAI.txt", "Google.GenAI and Google.Apis.* — Apache-2.0 license text");
        AppendFile(content, licensesDirectory, "ANGLE.txt", "ANGLE — BSD-3-Clause license text");
        AppendFile(content, licensesDirectory, "Velopack.txt", "Velopack — MIT license text");
        AppendFile(content, licensesDirectory, "PipeWire.txt", "PipeWire / SPA headers — MIT license text");
        AppendFile(content, licensesDirectory, "SkiaSharp-THIRD-PARTY-NOTICES.txt",
            "SkiaSharp and HarfBuzzSharp native assets — bundled third-party notices and license texts");
        AppendFile(content, licensesDirectory, "Microsoft-THIRD-PARTY-NOTICES.txt",
            "Microsoft.Extensions and System.* packages — bundled third-party notices and license texts");
        return content.ToString();
    }

    private static void AppendFile(StringBuilder content, string directory, string fileName, string? heading)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Required third-party license file is missing: {fileName}", path);
        }

        if (heading is not null)
        {
            content.AppendLine().AppendLine().Append("• ").AppendLine(heading).AppendLine();
        }

        content.Append(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
    }
}
