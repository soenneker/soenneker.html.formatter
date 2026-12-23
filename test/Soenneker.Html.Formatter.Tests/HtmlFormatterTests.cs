using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Html.Formatter.Abstract;
using Soenneker.Tests.HostedUnit;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Html.Formatter.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class HtmlFormatterTests : HostedUnitTest
{
    private readonly IFileUtil _fileUtil;

    private readonly IHtmlFormatter _util;

    public HtmlFormatterTests(Host host) : base(host)
    {
        _fileUtil = Resolve<IFileUtil>(true);
        _util = Resolve<IHtmlFormatter>(true);
    }

    [Test]
    public async ValueTask Concurrent_fragments_have_independent_indentation_and_content(CancellationToken cancellationToken)
    {
        const string sample = "<div><ul><li>item</li></ul><p>end</p></div>";
        string expected = await _util.PrettyPrint(sample, cancellationToken);
        await Parallel.ForAsync(0, 128, cancellationToken, async (i, token) =>
        {
            string label = $"item{i}";
            string html = sample.Replace("item", label);
            string formatted = await _util.PrettyPrint(html, token);
            await Assert.That(formatted).IsEqualTo(expected.Replace("item", label));
            await Assert.That(await _util.Normalize(html, token)).IsEqualTo(html);
        });
    }

    [Test]
    public async ValueTask Normalize_preserves_siblings_and_trims_only_trailing_line_breaks(CancellationToken cancellationToken)
    {
        const string html = "\uFEFF<span>1</span><span>2</span> \r\n";
        await Assert.That(await _util.Normalize(html, cancellationToken)).IsEqualTo("<span>1</span><span>2</span> ");
    }

    [Test]
    public async ValueTask PrettyPrintDirectory_saves_formatted_html_in_place(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"html-formatter-{Guid.NewGuid():N}");
        string file = Path.Combine(directory, "index.html");
        const string input = "<div><span>Hello</span></div>";

        await Resolve<IDirectoryUtil>(true).Create(directory, cancellationToken: cancellationToken);

        try
        {
            await _fileUtil.Write(file, input, cancellationToken: cancellationToken);
            string expected = await _util.PrettyPrint(input, cancellationToken: cancellationToken);

            await _util.PrettyPrintDirectory(directory, log: false, cancellationToken: cancellationToken);

            string actual = await _fileUtil.Read(file, cancellationToken: cancellationToken);
            await Assert.That(actual).IsEqualTo(expected);
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(directory);
        }
    }

    [Test]
    public async ValueTask Plain_fragments_keep_internal_spacing_and_escape_markup(CancellationToken cancellationToken)
    {
        const string text = "Hello,  world!";
        await Assert.That(await _util.Normalize(text, cancellationToken)).IsEqualTo(text);
        await Assert.That(await _util.PrettyPrint(text, cancellationToken)).IsEqualTo(text);
        await Assert.That(await _util.Normalize("  text  ", cancellationToken)).IsEqualTo("  text  ");
        await Assert.That(await _util.Normalize("a & b", cancellationToken)).IsEqualTo("a &amp; b");
    }
}
