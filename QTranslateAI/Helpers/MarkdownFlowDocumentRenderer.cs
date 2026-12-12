using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfRichTextBox = System.Windows.Controls.RichTextBox;

namespace QTranslateAI.Helpers;

public static class MarkdownFlowDocumentRenderer
{
    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.RegisterAttached(
            "Markdown",
            typeof(string),
            typeof(MarkdownFlowDocumentRenderer),
            new PropertyMetadata(string.Empty, OnMarkdownChanged));

    public static string GetMarkdown(DependencyObject obj) => (string)obj.GetValue(MarkdownProperty);
    public static void SetMarkdown(DependencyObject obj, string value) => obj.SetValue(MarkdownProperty, value);

    private static readonly SolidColorBrush TextBrush = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush HeadingBrush = CreateFrozenBrush(147, 197, 253);
    private static readonly SolidColorBrush CodeBackground = CreateFrozenBrush(15, 23, 42);
    private static readonly SolidColorBrush CodeBorder = CreateFrozenBrush(51, 65, 85);
    private static readonly SolidColorBrush CodeText = CreateFrozenBrush(167, 243, 208);
    private static readonly SolidColorBrush InlineCodeBackground = CreateFrozenBrush(30, 41, 59);
    private static readonly MediaFontFamily MonoFont = new("JetBrains Mono, Consolas");

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not WpfRichTextBox rtb)
        {
            return;
        }

        var markdown = e.NewValue as string ?? string.Empty;
        var doc = rtb.Document;
        if (doc is null)
        {
            doc = new FlowDocument();
            rtb.Document = doc;
        }

        doc.PagePadding = new Thickness(0);
        doc.Foreground = TextBrush;
        doc.FontSize = 13.5;
        doc.LineHeight = 21;
        doc.TextAlignment = TextAlignment.Left;

        PopulateDocument(doc, markdown);
        rtb.InvalidateMeasure();
        rtb.InvalidateVisual();
    }

    public static void PopulateDocument(FlowDocument doc, string markdown)
    {
        doc.Blocks.Clear();

        if (string.IsNullOrEmpty(markdown))
        {
            return;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var inCodeBlock = false;
        var codeBuilder = new StringBuilder();
        var currentList = (List?)null;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeBlock)
                {
                    currentList = null;
                    inCodeBlock = true;
                    codeBuilder.Clear();
                }
                else
                {
                    inCodeBlock = false;
                    doc.Blocks.Add(CreateCodeBlock(codeBuilder.ToString().TrimEnd()));
                }
                continue;
            }

            if (inCodeBlock)
            {
                codeBuilder.AppendLine(rawLine);
                continue;
            }

            if (string.IsNullOrWhiteSpace(rawLine))
            {
                currentList = null;
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                currentList = null;
                doc.Blocks.Add(CreateHeading(trimmed[4..], 15));
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                currentList = null;
                doc.Blocks.Add(CreateHeading(trimmed[3..], 16.5));
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                currentList = null;
                doc.Blocks.Add(CreateHeading(trimmed[2..], 18));
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (currentList is null)
                {
                    currentList = new List
                    {
                        MarkerStyle = TextMarkerStyle.Disc,
                        Margin = new Thickness(18, 2, 0, 6)
                    };
                    doc.Blocks.Add(currentList);
                }

                var li = new ListItem();
                var p = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };
                AppendFormattedInlines(p.Inlines, trimmed[2..]);
                li.Blocks.Add(p);
                currentList.ListItems.Add(li);
                continue;
            }

            currentList = null;
            var para = new Paragraph { Margin = new Thickness(0, 2, 0, 6) };
            AppendFormattedInlines(para.Inlines, rawLine);
            doc.Blocks.Add(para);
        }

        if (inCodeBlock && codeBuilder.Length > 0)
        {
            doc.Blocks.Add(CreateCodeBlock(codeBuilder.ToString().TrimEnd()));
        }
    }

    private static Paragraph CreateHeading(string text, double fontSize)
    {
        var p = new Paragraph
        {
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = HeadingBrush,
            Margin = new Thickness(0, 6, 0, 4)
        };
        AppendFormattedInlines(p.Inlines, text);
        return p;
    }

    private static Block CreateCodeBlock(string code)
    {
        var para = new Paragraph(new Run(code))
        {
            FontFamily = MonoFont,
            FontSize = 12.5,
            Foreground = CodeText,
            Background = CodeBackground,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 4, 0, 8),
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1)
        };
        return para;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text)
    {
        var i = 0;
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                inlines.Add(new Run(plain.ToString()));
                plain.Clear();
            }
        }

        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    inlines.Add(new Run(text[(i + 1)..close])
                    {
                        FontFamily = MonoFont,
                        FontSize = 12.5,
                        Background = InlineCodeBackground,
                        Foreground = CodeText
                    });
                    i = close + 1;
                    continue;
                }
            }

            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    inlines.Add(new Run(text[(i + 2)..close])
                    {
                        FontWeight = FontWeights.Bold
                    });
                    i = close + 2;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
    }
}