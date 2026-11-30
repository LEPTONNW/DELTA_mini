using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace DELTA_mini;

internal static class ChatDocumentRenderer
{
    private const int MaxMarkupLength = 256_000;
    private const int MaxHtmlDepth = 64;
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Malgun Gothic");
    private static readonly Brush Accent = MakeBrush(0x81, 0xE8, 0xFF);
    private static readonly Brush Border = MakeBrush(0x35, 0x43, 0x4E);
    private static readonly Brush CodeBackground = MakeBrush(0x09, 0x0D, 0x12);
    private static readonly Brush HeaderBackground = MakeBrush(0x1A, 0x29, 0x32);
    private static readonly Brush JsonString = MakeBrush(0xB0, 0xDF, 0x91);
    private static readonly Brush JsonNumber = MakeBrush(0xFF, 0xCE, 0x83);
    private static readonly Brush JsonLiteral = MakeBrush(0xC9, 0xAE, 0xFF);
    private static readonly Regex FenceLine = new(
        @"^[ \t]*(?<marker>\x60{3,}|~{3,})(?<info>[^\r\n]*)\r?$",
        RegexOptions.Multiline | RegexOptions.NonBacktracking);
    private static readonly Regex HtmlStart = new(
        @"^\s*<(?:!doctype\s+html|!--|html|body|main|article|section|div|p|h[1-6]|ul|ol|table|blockquote|pre|hr|br|span|strong|b|em|i|u|a|code|figure|img)(?:\s|/?>|$)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex HtmlWhitespace = new(@"[ \t\r\n\f]+", RegexOptions.NonBacktracking);

    internal static FlowDocument? Create(string content)
    {
        if (content.Length > MaxMarkupLength)
            return null;

        var fences = ReadFences(content).ToArray();
        string start = content.TrimStart();
        bool isHtml = HtmlStart.IsMatch(start);
        bool isJson = start.Length > 0 && start[0] is '{' or '[';
        if (fences.Length == 0 && !isHtml && !isJson)
            return null;

        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontSize = 13,
            FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
            Foreground = Brushes.WhiteSmoke
        };
        if (fences.Length == 0)
        {
            if (isHtml)
                AddHtml(document.Blocks, content);
            else if (!TryAddJson(document.Blocks, content))
                return null;
            return document;
        }

        int offset = 0;
        foreach (var fence in fences)
        {
            AddProse(document.Blocks, content[offset..fence.Start]);
            AddCodeFence(document.Blocks, fence.Language, content[fence.BodyStart..fence.BodyEnd]);
            offset = fence.End;
        }
        AddProse(document.Blocks, content[offset..]);
        return document;
    }

    private static IEnumerable<CodeFence> ReadFences(string text)
    {
        Match? opening = null;
        char delimiter = '\0';
        int delimiterLength = 0;
        int bodyStart = 0;
        string language = "";
        foreach (Match line in FenceLine.Matches(text))
        {
            string marker = line.Groups["marker"].Value;
            string info = line.Groups["info"].Value.Trim();
            if (opening is null)
            {
                if (marker[0] == '\x60' && info.Contains('\x60'))
                    continue;
                opening = line;
                delimiter = marker[0];
                delimiterLength = marker.Length;
                bodyStart = line.Index + line.Length;
                if (bodyStart < text.Length && text[bodyStart] == '\n')
                    bodyStart++;
                language = info.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                continue;
            }

            if (marker[0] != delimiter || marker.Length < delimiterLength || info.Length != 0)
                continue;
            int bodyEnd = line.Index;
            if (bodyEnd > bodyStart && text[bodyEnd - 1] == '\n')
            {
                bodyEnd--;
                if (bodyEnd > bodyStart && text[bodyEnd - 1] == '\r')
                    bodyEnd--;
            }
            yield return new CodeFence(opening.Index, bodyStart, bodyEnd, line.Index + line.Length, language);
            opening = null;
        }

        // A block can still be open while the model is streaming its source.
        if (opening is not null)
            yield return new CodeFence(opening.Index, bodyStart, text.Length, text.Length, language);
    }

    private static void AddCodeFence(BlockCollection blocks, string language, string body)
    {
        var section = new Section
        {
            Background = CodeBackground,
            BorderBrush = Border,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 3, 0, 7)
        };
        if (language.Length is > 0 and <= 40)
            section.Blocks.Add(new Paragraph(new Run(language))
            {
                FontFamily = CodeFont, FontSize = 11, Foreground = Accent, Background = HeaderBackground,
                Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0)
            });
        if (!language.Equals("json", StringComparison.OrdinalIgnoreCase) || !TryAddJson(section.Blocks, body))
            section.Blocks.Add(CodeParagraph(body));
        blocks.Add(section);
    }

    private static void AddProse(BlockCollection blocks, string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            blocks.Add(new Paragraph(new Run(text.Trim('\r', '\n'))) { Margin = new Thickness(0, 0, 0, 6) });
    }

    private static bool TryAddJson(BlockCollection blocks, string input)
    {
        using var json = ParseJson(input);
        if (json is null)
            return false;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            // The JSON is displayed as WPF text, so Korean and other Unicode can remain readable.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            json.RootElement.WriteTo(writer);
        }

        var paragraph = CodeParagraph();
        byte[] utf8 = stream.ToArray();
        var reader = new Utf8JsonReader(utf8);
        int offset = 0;
        while (reader.Read())
        {
            int start = (int)reader.TokenStartIndex;
            int end = (int)reader.BytesConsumed;
            AddJsonRun(paragraph, utf8, offset, start, null);
            AddJsonRun(paragraph, utf8, start, end, reader.TokenType switch
            {
                JsonTokenType.PropertyName => Accent,
                JsonTokenType.String => JsonString,
                JsonTokenType.Number => JsonNumber,
                JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null => JsonLiteral,
                _ => null
            });
            offset = end;
        }
        AddJsonRun(paragraph, utf8, offset, utf8.Length, null);
        blocks.Add(paragraph);
        return true;
    }

    private static void AddJsonRun(Paragraph paragraph, byte[] utf8, int start, int end, Brush? brush)
    {
        if (end <= start)
            return;

        var run = new Run(Encoding.UTF8.GetString(utf8, start, end - start));
        if (brush is not null)
            run.Foreground = brush;
        paragraph.Inlines.Add(run);
    }

    private static JsonDocument? ParseJson(string input)
    {
        try
        {
            return JsonDocument.Parse(input);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddHtml(BlockCollection blocks, string html)
    {
        // Translate the DOM to native WPF elements. The parser has no resource loader.
        var parser = new HtmlParser(new HtmlParserOptions { IsScripting = false });
        using var page = parser.ParseDocument(html);
        if (page.Body is { } body)
            AddHtmlBlocks(blocks, body.ChildNodes, 0);
    }

    private static void AddHtmlBlocks(BlockCollection blocks, IEnumerable<INode> nodes, int depth)
    {
        if (depth >= MaxHtmlDepth)
            return;

        Paragraph? paragraph = null;
        foreach (INode node in nodes)
        {
            if (node is IElement element && IsHtmlBlock(element.LocalName))
            {
                paragraph = null;
                AddHtmlBlock(blocks, element, depth + 1);
            }
            else if (node is IElement inline && !IgnoreHtmlElement(inline.LocalName) ||
                     node is IText text && (paragraph is not null || !string.IsNullOrWhiteSpace(text.Data)))
            {
                if (paragraph is null)
                {
                    paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
                    blocks.Add(paragraph);
                }
                AddHtmlInline(paragraph.Inlines, node, depth + 1);
            }
        }
    }

    private static bool IsHtmlBlock(string name) => name is
        "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "pre" or "blockquote" or
        "ul" or "ol" or "table" or "hr" or "div" or "section" or "article" or "main" or
        "aside" or "figure" or "figcaption" or "header" or "footer" or "details" or "summary";

    private static bool IgnoreHtmlElement(string name) => name is
        "script" or "style" or "head" or "iframe" or "object" or "embed" or "link" or "meta" or
        "input" or "button" or "select" or "textarea" or "svg" or "canvas" or "template" or "noscript";

    private static void AddHtmlBlock(BlockCollection blocks, IElement element, int depth)
    {
        switch (element.LocalName)
        {
            case "ul":
            case "ol":
                var list = new System.Windows.Documents.List
                {
                    MarkerStyle = element.LocalName == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Padding = new Thickness(24, 0, 0, 0),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                if (int.TryParse(element.GetAttribute("start"), out int start) && start > 0)
                    list.StartIndex = start;
                foreach (IElement child in element.Children.Where(child => child.LocalName == "li"))
                {
                    var item = new ListItem { Margin = new Thickness(0) };
                    AddHtmlBlocks(item.Blocks, child.ChildNodes, depth);
                    list.ListItems.Add(item);
                }
                blocks.Add(list);
                break;
            case "table":
                AddHtmlTable(blocks, element, depth);
                break;
            case "blockquote":
                var quote = new Section
                {
                    BorderBrush = Accent,
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(10, 4, 0, 0),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                AddHtmlBlocks(quote.Blocks, element.ChildNodes, depth);
                blocks.Add(quote);
                break;
            case "pre":
                blocks.Add(CodeParagraph(element.TextContent.TrimEnd('\r', '\n')));
                break;
            case "hr":
                blocks.Add(new Paragraph
                {
                    BorderBrush = Border,
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    FontSize = 3
                });
                break;
            case "p":
            case "summary":
            case "figcaption":
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
                if (element.LocalName.Length == 2 && element.LocalName[0] == 'h')
                {
                    paragraph.FontSize = Math.Max(15, 24 - 2 * (element.LocalName[1] - '1'));
                    paragraph.FontWeight = FontWeights.Bold;
                    paragraph.Foreground = Accent;
                }
                AddHtmlInlines(paragraph.Inlines, element.ChildNodes, depth);
                blocks.Add(paragraph);
                break;
            default:
                AddHtmlBlocks(blocks, element.ChildNodes, depth);
                break;
        }
    }

    private static void AddHtmlTable(BlockCollection blocks, IElement element, int depth)
    {
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 8) };
        var group = new TableRowGroup();
        var rows = element.Children.SelectMany(child => child.LocalName is "thead" or "tbody" or "tfoot"
            ? child.Children.AsEnumerable()
            : new[] { child });
        foreach (IElement source in rows.Where(row => row.LocalName == "tr"))
        {
            var row = new TableRow();
            foreach (IElement sourceCell in source.Children.Where(cell => cell.LocalName is "td" or "th"))
            {
                var cell = new TableCell
                {
                    Padding = new Thickness(8, 5, 8, 1),
                    BorderBrush = Border,
                    BorderThickness = new Thickness(0, 0, 1, 1)
                };
                if (sourceCell.LocalName == "th")
                {
                    cell.FontWeight = FontWeights.Bold;
                    cell.Background = HeaderBackground;
                }
                if (int.TryParse(sourceCell.GetAttribute("colspan"), out int span))
                    cell.ColumnSpan = Math.Clamp(span, 1, 1000);
                AddHtmlBlocks(cell.Blocks, sourceCell.ChildNodes, depth);
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
        if (group.Rows.Count > 0)
        {
            table.RowGroups.Add(group);
            blocks.Add(table);
        }
    }

    private static void AddHtmlInlines(InlineCollection inlines, IEnumerable<INode> nodes, int depth)
    {
        foreach (INode child in nodes)
            AddHtmlInline(inlines, child, depth);
    }

    private static void AddHtmlInline(InlineCollection inlines, INode node, int depth)
    {
        if (depth >= MaxHtmlDepth)
            return;
        if (node is IText text)
        {
            inlines.Add(new Run(HtmlWhitespace.Replace(text.Data, " ")));
            return;
        }
        if (node is not IElement element || IgnoreHtmlElement(element.LocalName))
            return;

        if (element.LocalName == "br")
        {
            inlines.Add(new LineBreak());
            return;
        }
        if (element.LocalName == "img")
        {
            if (!string.IsNullOrWhiteSpace(element.GetAttribute("alt")))
                inlines.Add(new Run(element.GetAttribute("alt")!));
            return;
        }

        Span? span = element.LocalName switch
        {
            "strong" or "b" => new Bold(),
            "em" or "i" => new Italic(),
            "u" => new Underline(),
            "s" or "del" => new Span { TextDecorations = TextDecorations.Strikethrough },
            "code" or "kbd" or "samp" => new Span { FontFamily = CodeFont, Foreground = Accent },
            "a" => new Span { Foreground = Accent },
            _ => null
        };
        AddHtmlInlines(span?.Inlines ?? inlines, element.ChildNodes, depth + 1);
        if (span is not null)
            inlines.Add(span);
    }

    private static Paragraph CodeParagraph(string content = "") => new(new Run(content))
    {
        FontFamily = CodeFont,
        FontSize = 12,
        Padding = new Thickness(9, 7, 9, 7),
        Background = CodeBackground,
        Margin = new Thickness(0, 3, 0, 7)
    };

    private static Brush MakeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed record CodeFence(int Start, int BodyStart, int BodyEnd, int End, string Language);
}
