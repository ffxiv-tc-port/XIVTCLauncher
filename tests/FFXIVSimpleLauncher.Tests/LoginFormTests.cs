using System.Text.Json;
using System.Text.RegularExpressions;
using FFXIVSimpleLauncher.Services;
using FFXIVSimpleLauncher.Views;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class LoginFormTests
{
    public static TheoryData<string> Passwords => new()
    {
        "plain123",
        @"back\slash\",
        @"\'",
        "it's \"quoted\" `tick` ${x}",
        "line1\r\nline2\ttab",
        "</script><script>x",
        "全形！é😀",
        "\u2028\u2029\0",
        ""
    };

    [Theory]
    [MemberData(nameof(Passwords))]
    public void FillScriptCarriesEveryCharacterUnchanged(string password)
    {
        var script = WebLoginWindow.BuildFillCredentialsScript("a@b.c", password);

        var literal = Regex.Match(script, @"'password'\)\.value = (?<v>"".*"");\r?$", RegexOptions.Multiline).Groups["v"].Value;
        Assert.Equal(password, JsonSerializer.Deserialize<string>(literal));
        Assert.DoesNotContain("<", literal);
        Assert.DoesNotContain(literal, char.IsControl);
        Assert.True(literal.All(char.IsAscii));
    }

    [Fact]
    public void MissingPasswordFillsAnEmptyString() =>
        Assert.Contains("('password').value = \"\";", WebLoginWindow.BuildFillCredentialsScript("a@b.c", null));

    [Fact]
    public void AsciiHexIsIdenticalToThePreviousEncoding()
    {
        var ascii = new string(Enumerable.Range(0, 128).Select(i => (char)i).ToArray());

        Assert.Equal(string.Concat(ascii.Select(c => ((int)c).ToString("x2"))), LoginService.ToHex(ascii));
    }

    [Theory]
    [InlineData("é", "c3a9")]
    [InlineData("！", "efbc81")]
    [InlineData("😀", "f09f9880")]
    public void NonAsciiHexUsesUtf8Bytes(string text, string expected) =>
        Assert.Equal(expected, LoginService.ToHex(text));
}
