using System.Text.RegularExpressions;

namespace Ghostclip.Page.Tests;

public sealed class TranslationTests
{
    [Fact]
    public void Each_spanish_attribute_has_a_Russian_translation()
    {
        var html = File.ReadAllText(Path.Combine(LibraryPage.Wwwroot, "index.html"));
        var tags = Regex.Matches(html, @"<[^>]*\bdata-es\b[^>]*>");
        Assert.NotEmpty(tags);
        foreach (Match tag in tags)
            foreach (Match attr in Regex.Matches(tag.Value, @"\bdata-es([\w-]*)="))
                Assert.Matches($@"\bdata-ru{attr.Groups[1].Value}=""[^""]+""", tag.Value);
    }

    [Theory]
    [InlineData("app.js")]
    [InlineData("settings.js")]
    public void Every_translation_call_supplies_four_arguments(string file)
    {
        var source = File.ReadAllText(Path.Combine(LibraryPage.Wwwroot, file));
        // Start at each call, including calls inside template substitutions. Skip quoted
        // text and count commas only at the outer level of the argument list.
        var calls = Regex.Matches(source, @"\bL\s*\(");
        Assert.NotEmpty(calls);
        var tokens = new Regex("""//[^\n]*|/\*[\s\S]*?\*/|'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|\x60(?:\\.|[^\x60\\])*\x60|[()[\]{},]|\S""");
        foreach (Match call in calls)
        {
            var depth = 1;
            var arguments = 0;
            var hasValue = false;
            var token = tokens.Match(source, call.Index + call.Length);
            for (; token.Success; token = token.NextMatch())
            {
                if (token.Value.StartsWith("//") || token.Value.StartsWith("/*")) continue;
                if (depth == 1 && token.Value is "," or ")")
                {
                    if (hasValue) arguments++;
                    if (token.Value == ")") break;
                    hasValue = false;
                    continue;
                }
                hasValue = true;
                if (token.Value is "(" or "[" or "{") depth++;
                if (token.Value is ")" or "]" or "}") depth--;
            }
            Assert.True(token.Success && arguments >= 4, $"{file} at {call.Index}: {arguments} arguments");
        }
    }
}
