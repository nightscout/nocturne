using Nocturne.API.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services;

/// <summary>A contributed page holds text, components and plain values.</summary>
[Trait("Category", "Unit")]
public class ContributedPageRulesTests
{
    private const string Head = "---\ntitle: A page\n---\n\n";
    private const string Imports =
        "---\ntitle: A page\n---\n<script>\n  import Callout from '@nocturne/cms/components/Callout.svelte';\n"
        + "  import Screenshot from \"#lib/components/docs/Screenshot.svelte\";\n</script>\n\n";

    [Theory]
    [InlineData("Text with `{slug}` and {{1}} and {var:version}.")]
    [InlineData("<Callout type=\"info\" title=\"Read (this)\">\n\nText\n\n</Callout>")]
    [InlineData("<Screenshot id=\"a\" callouts={[{ anchor: 'group', label: 'A group (all)' }, { anchor: \"b\", n: -1.5, on: true }]} />")]
    [InlineData("```js\nconst a = () => { run(`x`); };\n```\n\nMore")]
    [InlineData("1. One\n\n   ```bash\n   run ${HOME}/x() | awk '{print $1}'\n   ```\n\n2. Two")]
    [InlineData("````md\n\n```js\nrun()\n```\n````")]
    [InlineData("<code>tls &#123; on_demand &#125;</code>")]
    public void A_page_of_text_components_and_plain_values_is_taken(string body)
    {
        ContributedPageRules.Check(Head + body).Should().BeNull();
        ContributedPageRules.Check((Imports + body).Replace("\n", "\r\n")).Should().BeNull();
    }

    [Theory]
    [InlineData("<script>\n  run();\n</script>")]
    [InlineData("<script module>\n  import Callout from '@nocturne/cms/components/Callout.svelte';\n</script>")]
    [InlineData("Text\n\n<SCRIPT>\nrun()\n</SCRIPT>")]
    [InlineData("```html\n<script>run()</script>\n```")]
    [InlineData("<style lang=\"postcss\">\na { }\n</style>")]
    [InlineData("<svelte:head></svelte:head>")]
    [InlineData("<div onclick=\"run()\">x</div>")]
    [InlineData("<div title=\">\" onclick=\"run()\">x</div>")]
    [InlineData("<div title=\"<\"onclick=\"run()\">x</div>")]
    public void A_script_a_style_or_a_handler_is_refused(string body) =>
        ContributedPageRules.Check(Head + body).Should().NotBeNull();

    [Theory]
    [InlineData("import x from '#lib/server/x.svelte';")]
    [InlineData("import X from '#lib/components/docs/../../server/X.svelte';")]
    [InlineData("import X from '#lib/components/docs/x.js';")]
    [InlineData("import X from 'https://example.com/X.svelte';")]
    [InlineData("import X from '#lib/components/docs/X.svelte'; run();")]
    [InlineData("import { x } from 'child_process';")]
    [InlineData("import '#lib/components/docs/X.svelte';")]
    public void The_import_block_names_components_of_the_docs_only(string import) =>
        ContributedPageRules.Check($"---\ntitle: A\n---\n<script>\n  {import}\n</script>\n\nText").Should().NotBeNull();

    [Theory]
    [InlineData("Text {run()}")]
    [InlineData("Text `{run()}`")]
    [InlineData("Text \\{run()\\}")]
    [InlineData("Text &#123;run()&#125;")]
    [InlineData("Text &#x7B;run()&#x7d; and &#123run()&#125")]
    [InlineData("Text &lbrace;run()&rbrace; and &lcub;run()&rcub;")]
    [InlineData("Text {run&#40;&#41;}")]
    [InlineData("Text {@html x}")]
    [InlineData("Text {#if x}y{/if}")]
    [InlineData("Text {a.b.c}")]
    [InlineData("Text {a['b']}")]
    [InlineData("Text {[a]}")]
    [InlineData("Text {'a' + run() + 'b'}")]
    [InlineData("Text {`${run()}`}")]
    [InlineData("Text {'a&quot;'}")]
    [InlineData("Text {a")]
    [InlineData("Text } {a}")]
    [InlineData("<Callout {...x} />")]
    [InlineData("<Callout a=\"{run()}\" />")]
    [InlineData("<div>\n```\n{run()}\n```\n</div>")]
    [InlineData("<pre>\n\n```\n{run()}\n```\n\n</pre>")]
    [InlineData("<!--\n\n```\n{run()}\n```\n\n-->")]
    [InlineData("- a\n\n  ```\n  b\n{run()}\n  ```")]
    [InlineData("    ```\n\n    {run()}\n\n    ```")]
    [InlineData("```\na\n```\n{run()}\n\n```\nb\n```")]
    [InlineData("```\n{run()}")]
    [InlineData("~~~a`+run()+`\nb\n~~~")]
    [InlineData("> ~~~a`+run()+`\n> b\n> ~~~")]
    [InlineData("~~~js${run()}\nb\n~~~")]
    [InlineData("Text\r{run()}")]
    [InlineData("[x](%7Brun()%7D)")]
    [InlineData("![x](%7brun()%7d)")]
    [InlineData("<https://example.com/%7Brun()%7D>")]
    [InlineData("[x]\n\n[x]: %7Brun()%7D")]
    [InlineData("[x](&#37;7Brun()&#x25;7D)")]
    [InlineData("[x](%&#55;&#66;run()&percnt;&#x37;&#x64;)")]
    [InlineData("<div>\n\u00A0\n```js\n{run()}\n```\n</div>")]
    [InlineData("<div>\n\u2003\n```js\n{run()}\n```\n</div>")]
    [InlineData("<div>\n \n```js\n{run()}\n```\n</div>")]
    [InlineData("<Callout>\n\t\n```js\n{run()}\n```\n</Callout>")]
    [InlineData("```js title=a\nx\n\n```\n{run()}\n```")]
    [InlineData("Text\n```\nx\n\n```\n{run()}\n```")]
    [InlineData("- ```\n  x\n\n  ```\n  {run()}\n  ```")]
    [InlineData("```\n```js\nx\n\n```\n{run()}\n```")]
    [InlineData("```\n~~~\nx\n\n```\n{run()}\n```")]
    [InlineData("````\n```\nx\n\n````\n{run()}\n````")]
    [InlineData("```\n\u00A0```\nx\n\n```\n{run()}\n```")]
    [InlineData("```\nx\n\t```\n\n```\n{run()}\n```")]
    [InlineData("[x]({1\"+run()+1\"1})")]
    [InlineData("[a]:\n\n```\n{run()}\n```\n")]
    [InlineData("[a]:\n\n```js\n{run()}\n```\n")]
    [InlineData("[a\n\n```\n]: x\n{run()}\n```\n")]
    [InlineData("[a]: <\n\n```\n>\n{run()}\n```\n")]
    [InlineData("![x](<{1'+run()+1'1}>)")]
    public void An_expression_is_refused(string body) =>
        ContributedPageRules.Check(Head + body).Should().NotBeNull();

    [Theory]
    [InlineData("\"a = run()\": 1")]
    [InlineData("a = run(): 1")]
    [InlineData("? a = run()\n: 1")]
    [InlineData("{ a: 1 }")]
    [InlineData("a: \"</script><script>run()\"")]
    [InlineData("a: 1\n\"b, c = run()\": 2")]
    [InlineData(" \"a = run()\": 1")]
    [InlineData(" ? \"a = run()\"")]
    [InlineData(" {\"a = run()\": 1}")]
    [InlineData("# a: 1\n\n \"a = run()\": 1")]
    [InlineData("- a: 1")]
    [InlineData("title: A\n\t\"a = run()\": 1")]
    public void A_front_matter_key_is_one_word(string meta) =>
        ContributedPageRules.Check($"---\n{meta}\n---\n\nText").Should().NotBeNull();

    [Theory]
    [InlineData("\n---\n\"a = run()\": 1\n---\n")]
    [InlineData("  ---\n\"a = run()\": 1\n---\n")]
    [InlineData("--- \na: {run()}\n---\n")]
    [InlineData("\uFEFF\uFEFF---\na: {run()}\n---\n")]
    public void The_front_matter_is_the_first_thing_of_a_page(string content) =>
        ContributedPageRules.Check(content).Should().NotBeNull();

    /// <summary>The time to read a page grows with its length, whatever it repeats.</summary>
    [Theory]
    [InlineData("---\na: 1\n---\n<script>", "\n")]
    [InlineData("---\na: 1\n---\n<script>\n", " \t")]
    [InlineData("<", " ")]
    [InlineData("< /", " ")]
    [InlineData("<a ", "on ")]
    [InlineData("", "< ")]
    [InlineData("", "~")]
    [InlineData("", "`")]
    [InlineData("", "```js\n\n")]
    [InlineData("", "{a} ")]
    [InlineData("{", "a")]
    [InlineData("{", "1")]
    [InlineData("{", " ")]
    [InlineData("{var:", " ")]
    [InlineData("{", "a-")]
    [InlineData("{", "'' ")]
    [InlineData("", "&#0")]
    [InlineData("", "%")]
    public void A_page_of_the_longest_size_is_read_in_a_moment(string start, string repeated)
    {
        var page = start + string.Concat(Enumerable.Repeat(repeated, 500_000 / repeated.Length)) + "!}";

        FluentActions.Invoking(() => { _ = ContributedPageRules.Check(page); }).ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    /// <summary>The pages the content studio opens can be sent back, but for the one that prints a file of the release and the one that shows expressions of n8n.</summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void Every_published_page_can_be_sent_back()
    {
        var root = Path.Combine(RepoTree.Root, "src", "Web", "packages", "portal", "src", "content");
        var refused = RepoTree.EnumerateFiles(root, "*.svx")
            .Select(path => (Page: Path.GetRelativePath(root, path).Replace('\\', '/'), Reason: ContributedPageRules.Check(File.ReadAllText(path))))
            .Where(page => page.Reason is not null)
            .Select(page => $"{page.Page}: {page.Reason}");

        refused.Should().BeEquivalentTo(
            [
                "docs/configuration.svx: The script of a page can only import the components of the docs",
                "docs/connecting-apps/n8n.svx: Braces outside a code block can only hold a plain value: a word, a number, a text in quotes, or a list of them",
            ]);
    }
}
