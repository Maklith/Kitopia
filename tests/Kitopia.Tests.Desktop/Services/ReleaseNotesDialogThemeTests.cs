using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using ColorTextBlock.Avalonia;
using Kitopia.Desktop.Features.UI.UiControls.Plugin;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.UI.Updates;
using Markdown.Avalonia;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class ReleaseNotesDialogThemeTests
{
    private const string SampleMarkdown = """
        # Heading 1

        ## Heading 2

        ### Heading 3

        Regular paragraph with `inline code` and a [link](https://example.com).

        > Blockquote text

        - List item 1
        - List item 2

        ```csharp
        var value = 42;
        ```

            var indented = 1;

        | Column A | Column B |
        | --- | --- |
        | Row 1 | Value 1 |
        | Row 2 | Value 2 |

        ---
        """;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReleaseNotesDialog_MarkdownColors_FollowThemeVariant(bool darkTheme)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var variant = darkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
            var vm = new ReleaseNotesDialogViewModel("Release Notes", "1.9.0", SampleMarkdown);
            var dialog = new ReleaseNotesDialog { DataContext = vm };
            var window = new Window
            {
                Width = 860,
                Height = 680,
                RequestedThemeVariant = variant,
                Content = dialog
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var viewer = dialog.GetVisualDescendants().OfType<MarkdownScrollViewer>().Single();
                Assert.AreEqual("Empty", viewer.MarkdownStyleName,
                    "ReleaseNotesDialog must disable MarkdownStyle.Standard so Semi/Kitopia theme styles apply.");

                var rootBorder = dialog.GetVisualDescendants().OfType<Border>().First();
                var bgColor = ToOpaqueColor(rootBorder.Background, darkTheme ? Color.FromRgb(24, 24, 24) : Colors.White);
                var bgLum = RelativeLuminance(bgColor);

                if (darkTheme)
                {
                    Assert.IsLessThan(0.35, bgLum, $"Expected dark dialog background, got {bgColor} (L={bgLum:F3}).");
                }
                else
                {
                    Assert.IsGreaterThan(0.70, bgLum, $"Expected light dialog background, got {bgColor} (L={bgLum:F3}).");
                }

                var cTextBlocks = viewer.GetVisualDescendants().OfType<CTextBlock>().ToList();
                Assert.IsTrue(cTextBlocks.Count > 0, "Expected Markdown content to render CTextBlock elements.");

                var paragraph = cTextBlocks.FirstOrDefault(tb => tb.Classes.Contains("Paragraph"));
                Assert.IsNotNull(paragraph, "Expected a body Paragraph CTextBlock.");
                var paragraphFg = ToOpaqueColor(paragraph.Foreground, bgColor);
                Assert.IsGreaterThan(4.5, ContrastRatio(paragraphFg, bgColor),
                    $"Paragraph foreground {paragraphFg} has insufficient contrast on {bgColor} (dark={darkTheme}).");

                foreach (var headingClass in new[] { "Heading1", "Heading2", "Heading3" })
                {
                    var heading = cTextBlocks.FirstOrDefault(tb => tb.Classes.Contains(headingClass));
                    Assert.IsNotNull(heading, $"Expected a {headingClass} element.");
                    var fg = ToOpaqueColor(heading.Foreground, bgColor);
                    var contrast = ContrastRatio(fg, bgColor);
                    Assert.IsGreaterThan(4.5, contrast,
                        $"{headingClass} foreground {fg} has insufficient contrast {contrast:F2} on {bgColor} (dark={darkTheme}).");
                }

                var blockquote = viewer.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("Blockquote"));
                Assert.IsNotNull(blockquote, "Expected a Blockquote border.");
                Assert.AreNotEqual(Color.FromRgb(0xDC, 0xDC, 0xDC), ToOpaqueColor(blockquote.BorderBrush, bgColor),
                    "Blockquote border must use SemiColorBorder instead of MarkdownStyle.Standard #DCDCDC.");
                var quoteText = blockquote.GetVisualDescendants().OfType<CTextBlock>().FirstOrDefault();
                Assert.IsNotNull(quoteText, "Expected text inside Blockquote.");
                Assert.IsGreaterThan(4.5, ContrastRatio(ToOpaqueColor(quoteText.Foreground, bgColor), bgColor),
                    $"Blockquote text has insufficient contrast on {bgColor} (dark={darkTheme}).");

                var listMarker = cTextBlocks.FirstOrDefault(tb => tb.Classes.Contains("ListMarker"));
                Assert.IsNotNull(listMarker, "Expected a ListMarker CTextBlock.");
                Assert.IsGreaterThan(3.0, ContrastRatio(ToOpaqueColor(listMarker.Foreground, bgColor), bgColor),
                    $"ListMarker has insufficient contrast on {bgColor} (dark={darkTheme}).");

                var codeBlockBorder = viewer.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("CodeBlock"));
                Assert.IsNotNull(codeBlockBorder, "Expected a CodeBlock border.");
                var codeBg = ToOpaqueColor(codeBlockBorder.Background, bgColor);
                var codeBgLum = RelativeLuminance(codeBg);
                if (darkTheme)
                {
                    Assert.IsLessThan(0.35, codeBgLum,
                        $"CodeBlock background must stay dark in dark mode, got {codeBg} (L={codeBgLum:F3}).");
                }

                var codeEditor = codeBlockBorder.GetVisualDescendants()
                    .OfType<TextEditor>()
                    .FirstOrDefault();
                Assert.IsNotNull(codeEditor, "Expected a fenced code block TextEditor.");
                Assert.IsNull(codeEditor.SyntaxHighlighting,
                    "Fenced code block must not attach light-only SyntaxHighlighting when MarkdownStyleName=Empty.");
                var editorBg = ToOpaqueColor(codeEditor.Background, codeBg);
                var editorFg = ToOpaqueColor(codeEditor.Foreground, editorBg);
                var editorContrast = ContrastRatio(editorFg, editorBg);
                Assert.IsGreaterThan(4.5, editorContrast,
                    $"CodeBlock TextEditor {editorFg} has insufficient contrast {editorContrast:F2} on {editorBg} (dark={darkTheme}).");

                var langInfo = codeBlockBorder.GetVisualDescendants()
                    .OfType<Label>()
                    .FirstOrDefault(l => l.Classes.Contains("LangInfo"));
                Assert.IsNotNull(langInfo, "Expected a LangInfo label inside fenced CodeBlock.");
                Assert.AreEqual(11.0, langInfo.FontSize, "LangInfo FontSize must not be overridden by a broad TextBlock rule.");
                var langInfoInnerText = langInfo.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
                Assert.IsNotNull(langInfoInnerText, "Expected inner TextBlock in LangInfo label.");
                Assert.AreEqual(11.0, langInfoInnerText.FontSize,
                    "LangInfo inner TextBlock FontSize must inherit 11 instead of being overridden.");
                var langInfoBg = ToOpaqueColor(langInfo.Background, codeBg);
                var langInfoFg = ToOpaqueColor(langInfoInnerText.Foreground, langInfoBg);
                Assert.IsGreaterThan(3.0, ContrastRatio(langInfoFg, langInfoBg),
                    $"LangInfo text {langInfoFg} has insufficient contrast on {langInfoBg} (dark={darkTheme}).");

                var copyButton = codeBlockBorder.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("CopyButton"));
                if (copyButton?.Content is TextBlock copyText)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(copyText.Text),
                        "CopyButton label must resolve from localized resources.");
                }

                var codeText = viewer.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(tb => tb.Classes.Contains("CodeBlock"));
                Assert.IsNotNull(codeText, "Expected an indented code block TextBlock.");
                var codeFg = ToOpaqueColor(codeText.Foreground, codeBg);
                var codeContrast = ContrastRatio(codeFg, codeBg);
                Assert.IsGreaterThan(4.5, codeContrast,
                    $"CodeBlock text {codeFg} has insufficient contrast {codeContrast:F2} on {codeBg} (dark={darkTheme}).");

                var tableBorders = viewer.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => b.Classes.Contains("TableHeader")
                                || b.Classes.Contains("OddTableRow")
                                || b.Classes.Contains("EvenTableRow"))
                    .ToList();
                Assert.IsTrue(tableBorders.Count > 0, "Expected table row borders.");
                foreach (var row in tableBorders)
                {
                    var rowBg = ToOpaqueColor(row.Background, bgColor);
                    var rowLum = RelativeLuminance(rowBg);
                    if (darkTheme)
                    {
                        Assert.IsLessThan(0.35, rowLum,
                            $"Table row ({string.Join(",", row.Classes)}) must stay dark in dark mode, got {rowBg} (L={rowLum:F3}).");
                    }
                    else
                    {
                        Assert.IsGreaterThan(0.65, rowLum,
                            $"Table row ({string.Join(",", row.Classes)}) must stay light in light mode, got {rowBg} (L={rowLum:F3}).");
                    }

                    foreach (var cellText in row.GetVisualDescendants().OfType<CTextBlock>())
                    {
                        var cellFg = ToOpaqueColor(cellText.Foreground, rowBg);
                        Assert.IsGreaterThan(4.5, ContrastRatio(cellFg, rowBg),
                            $"Table cell text {cellFg} has insufficient contrast on {rowBg} (dark={darkTheme}).");
                    }
                }

                var inlineCodes = cTextBlocks
                    .SelectMany(tb => tb.Content)
                    .OfType<CCode>()
                    .ToList();
                Assert.IsTrue(inlineCodes.Count > 0, "Expected inline code span.");
                foreach (var inlineCode in inlineCodes)
                {
                    var spanBg = ToOpaqueColor(inlineCode.Background, bgColor);
                    var spanFg = ToOpaqueColor(inlineCode.Foreground, spanBg);
                    var spanContrast = ContrastRatio(spanFg, spanBg);
                    Assert.IsGreaterThan(4.5, spanContrast,
                        $"Inline code {spanFg} has insufficient contrast {spanContrast:F2} on {spanBg} (dark={darkTheme}).");
                    if (darkTheme)
                    {
                        Assert.IsLessThan(0.35, RelativeLuminance(spanBg),
                            $"Inline code background must stay dark in dark mode, got {spanBg}.");
                    }
                }

                var links = cTextBlocks
                    .SelectMany(tb => tb.Content)
                    .OfType<CHyperlink>()
                    .ToList();
                Assert.IsTrue(links.Count > 0, "Expected hyperlink span.");
                foreach (var link in links)
                {
                    var linkFg = ToOpaqueColor(link.Foreground, bgColor);
                    Assert.AreNotEqual(Color.FromRgb(0, 0, 255), linkFg,
                        "Hyperlink must use KitopiaPrimaryBrush instead of MarkdownStyle.Standard pure blue.");
                    Assert.IsGreaterThan(4.5, ContrastRatio(linkFg, bgColor),
                        $"Hyperlink {linkFg} has insufficient contrast on {bgColor} (dark={darkTheme}).");
                }

                var pluginDetailViewer = new PluginDetail().FindControl<MarkdownScrollViewer>("PluginDescription");
                Assert.IsNotNull(pluginDetailViewer, "Expected PluginDescription MarkdownScrollViewer on PluginDetail.");
                Assert.AreEqual("Empty", pluginDetailViewer.MarkdownStyleName,
                    "PluginDetail must disable MarkdownStyle.Standard so Semi/Kitopia theme styles apply.");
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static Color ToOpaqueColor(IBrush? brush, Color backdrop)
    {
        if (brush is not ISolidColorBrush solid)
        {
            return backdrop;
        }

        var alpha = Math.Clamp((solid.Color.A / 255.0) * solid.Opacity, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(solid.Color.R * alpha + backdrop.R * (1 - alpha)),
            (byte)Math.Round(solid.Color.G * alpha + backdrop.G * (1 - alpha)),
            (byte)Math.Round(solid.Color.B * alpha + backdrop.B * (1 - alpha)));
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double ContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
