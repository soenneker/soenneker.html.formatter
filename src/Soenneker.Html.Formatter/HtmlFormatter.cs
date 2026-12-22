using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Dom;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Html.Formatter.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Html.Parser;
using Soenneker.AngleSharp.Parser.Abstract;
using Soenneker.AngleSharp.Parser.Enums;
using Soenneker.Extensions.String;
using System.Collections.Generic;

namespace Soenneker.Html.Formatter;

public sealed class HtmlFormatter : IHtmlFormatter
{
    [ThreadStatic]
    private static PrettyMarkupFormatter? _prettyFormatter;

    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IAngleSharpParser _angleSharpParser;
    private IElement? _emptyBody;

    public HtmlFormatter(IFileUtil fileUtil, IDirectoryUtil directoryUtil, IAngleSharpParser angleSharpParser)
    {
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _angleSharpParser = angleSharpParser;
    }

    public ValueTask<string> PrettyPrint(string? html, CancellationToken cancellationToken = default) => Process(html, true, cancellationToken);

    public ValueTask<string> Normalize(string? html, CancellationToken cancellationToken = default) =>
        Process(html, false, cancellationToken);

    public async ValueTask<string> PrettyPrintFile(string filePath, bool log = true, CancellationToken cancellationToken = default)
    {
        string html = await ReadFile(filePath, log, cancellationToken).NoSync();

        return await PrettyPrint(html, cancellationToken).NoSync();
    }

    public async ValueTask<string> NormalizeFile(string filePath, bool log = true, CancellationToken cancellationToken = default)
    {
        string html = await ReadFile(filePath, log, cancellationToken).NoSync();

        return await Normalize(html, cancellationToken).NoSync();
    }

    public async ValueTask SavePrettyPrintedFile(string sourcePath, string? destinationPath = null, bool log = true,
        CancellationToken cancellationToken = default)
    {
        string formatted = await PrettyPrintFile(sourcePath, log, cancellationToken).NoSync();

        await Save(sourcePath, destinationPath, formatted, log, cancellationToken).NoSync();
    }

    public async ValueTask SaveNormalizedFile(string sourcePath, string? destinationPath = null, bool log = true, CancellationToken cancellationToken = default)
    {
        string normalized = await NormalizeFile(sourcePath, log, cancellationToken).NoSync();

        await Save(sourcePath, destinationPath, normalized, log, cancellationToken).NoSync();
    }

    public async ValueTask PrettyPrintDirectory(string directoryPath, bool recursive = false, bool log = true, CancellationToken cancellationToken = default)
    {
        if (directoryPath.IsNullOrWhiteSpace())
            throw new ArgumentException("Directory path must be provided.", nameof(directoryPath));

        List<string> htmlFiles = await GetHtmlFiles(directoryPath, recursive, cancellationToken).NoSync();

        foreach (string htmlFile in htmlFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await SavePrettyPrintedFile(htmlFile, log: log, cancellationToken: cancellationToken).NoSync();
        }
    }

    private Task<string> ReadFile(string filePath, bool log, CancellationToken cancellationToken)
    {
        filePath.ThrowIfNullOrWhiteSpace();

        return _fileUtil.Read(filePath, log, cancellationToken);
    }

    private async ValueTask Save(string sourcePath, string? destinationPath, string content, bool log, CancellationToken cancellationToken)
    {
        string targetPath = destinationPath.IsNullOrWhiteSpace() ? sourcePath : destinationPath;

        targetPath.ThrowIfNullOrWhiteSpace();

        string? directory = Path.GetDirectoryName(targetPath);

        if (directory.HasContent())
            await _directoryUtil.Create(directory, log, cancellationToken).NoSync();

        await _fileUtil.Write(targetPath, content, log, cancellationToken).NoSync();
    }

    private async ValueTask<List<string>> GetHtmlFiles(string directoryPath, bool recursive, CancellationToken cancellationToken)
    {
        List<string> htmlFiles = await _directoryUtil.GetFilesByExtension(directoryPath, ".html", recursive, cancellationToken).NoSync();
        List<string> htmFiles = await _directoryUtil.GetFilesByExtension(directoryPath, ".htm", recursive, cancellationToken).NoSync();

        if (htmFiles.Count == 0)
            return htmlFiles;

        htmlFiles.AddRange(htmFiles);

        return htmlFiles;
    }

    private ValueTask<string> Process(string? html, bool pretty, CancellationToken cancellationToken)
    {
        if (html.IsNullOrWhiteSpace())
            return ValueTask.FromResult(string.Empty);

        string input = StripBom(html);

        return LooksLikeDocument(input)
            ? SerializeDocument(input, pretty, cancellationToken)
            : SerializeFragment(input, pretty, cancellationToken);
    }

    private async ValueTask<string> SerializeDocument(string html, bool pretty, CancellationToken cancellationToken)
    {
        HtmlParser parser = await _angleSharpParser.Get(cancellationToken).NoSync();

        IHtmlDocument document = await parser.ParseDocumentAsync(html, cancellationToken).NoSync();

        return Serialize(document, pretty);
    }

    private async ValueTask<string> SerializeFragment(string html, bool pretty, CancellationToken cancellationToken)
    {
        HtmlParser parser = await _angleSharpParser.Get(AngleSharpContextType.Fast, cancellationToken).NoSync();

        cancellationToken.ThrowIfCancellationRequested();
        // Pretty printing also adjusts whitespace at fragment boundaries.
        if (html.Length > 0 && (!pretty || (html[0] != ' ' && html[^1] != ' ')) && !html.AsSpan().ContainsAnyExcept(_plainText))
            return html;

        IElement? context = Interlocked.Exchange(ref _emptyBody, null);
        if (context is null)
        {
            IHtmlDocument document = parser.ParseDocument("<body></body>");
            context = document.Body ?? document.CreateElement("body");
        }

        INodeList nodes = parser.ParseFragment(html, context);
        // Retain only the untouched context when the fragment belongs to a separate document.
        if (nodes.Length > 0 && !ReferenceEquals(nodes[0].Owner, context.Owner) && !context.HasChildNodes)
            Interlocked.CompareExchange(ref _emptyBody, context, null);

        return Serialize(nodes, pretty);
    }

    private static string Serialize(IMarkupFormattable content, bool pretty)
    {
        string result;
        if (pretty)
        {
            // PrettyMarkupFormatter tracks indentation. Reuse it only during synchronous serialization.
            PrettyMarkupFormatter formatter = _prettyFormatter ?? new PrettyMarkupFormatter();
            _prettyFormatter = null;
            result = content.ToHtml(formatter);
            _prettyFormatter = formatter;
        }
        else
            result = content.ToHtml(HtmlMarkupFormatter.Instance);

        int length = result.Length;
        while (length > 0 && result[length - 1] is '\r' or '\n')
            length--;

        return result[..length];
    }

    // These printable characters need neither HTML escaping nor line-ending normalization.
    private static readonly SearchValues<char> _plainText =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 .,!?-_:;/()[]#+");

    private static readonly SearchValues<string> _documentMarkers =
        SearchValues.Create(["<!DOCTYPE", "<html", "<head", "<body"], StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeDocument(string html) => html.AsSpan().ContainsAny(_documentMarkers);

    private static string StripBom(string value)
    {
        return value.Length > 0 && value[0] == '\uFEFF' ? value[1..] : value;
    }
}
