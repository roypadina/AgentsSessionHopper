using System.Text;
using System.Text.Json.Nodes;

namespace SessionHopper.Tests;

public class FileIOTests
{
    [Fact]
    public void LooseJsonAnswersNullOnAWrongType()
    {
        var o = FileIO.JsonObject("""{"s":"a","n":1.5,"b":true,"o":{"x":1},"a":[1],"z":null}""")!;
        Assert.Equal("a", FileIO.Str(o, "s"));
        Assert.Equal(1.5, FileIO.Num(o, "n"));
        Assert.True(FileIO.Bool(o, "b"));
        Assert.NotNull(FileIO.Obj(o, "o"));
        Assert.NotNull(FileIO.Arr(o, "a"));
        foreach (var key in new[] { "n", "b", "o", "a", "z", "missing" }) Assert.Null(FileIO.Str(o, key));
        foreach (var key in new[] { "s", "b", "o", "a", "z", "missing" }) Assert.Null(FileIO.Num(o, key));
        foreach (var key in new[] { "s", "n", "o", "a", "z", "missing" }) Assert.Null(FileIO.Bool(o, key));
        Assert.Null(FileIO.Str(null, "s"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[1]")]
    [InlineData("{\"a\":")]
    [InlineData("nope")]
    public void WhatIsNoObjectIsNull(string text) => Assert.Null(FileIO.JsonObject(text));

    /// <summary>As Claude Code reads its files: the last one counts. At any depth, and without a surprise when the object is used later.</summary>
    [Theory]
    [InlineData("""{"a":1,"a":2}""", """{"a":2}""")]
    [InlineData("""{"env":{"A":"1","B":"x","A":"2"},"l":[{"k":1,"k":2}]}""", """{"env":{"A":"2","B":"x"},"l":[{"k":2}]}""")]
    public void AKeyThatIsThereTwiceCountsOnce(string text, string expected)
    {
        var o = FileIO.JsonObject(text)!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), o));
        Assert.Equal(expected, FileIO.Sorted(o));
    }

    public static TheoryData<string> Encodings => ["utf-8", "utf-16", "utf-16BE"];

    /// <summary>What PowerShell 5.1 and Notepad write.</summary>
    [Theory]
    [MemberData(nameof(Encodings))]
    public void AMarkInFrontAndUtf16AreRead(string name)
    {
        var encoding = Encoding.GetEncoding(name);
        byte[] marked = [.. encoding.GetPreamble(), .. encoding.GetBytes("""{"s":"שלום"}""")];
        Assert.Equal("שלום", FileIO.Str(FileIO.JsonObject(marked), "s"));
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, [.. encoding.GetPreamble(), .. encoding.GetBytes("""{"to":"b","trigger":"now","source":"cli"}""")]);
            Assert.Equal("b", FileIO.Decode<PendingMove>(file)?.To);
        }
        finally { File.Delete(file); }
        Assert.Equal("שלום", FileIO.Str(FileIO.JsonObject(encoding.GetBytes("""{"s":"שלום"}""")), "s"));
    }

    [Fact]
    public void HalfAUtf16CharacterIsNotDecodable() => Assert.Null(FileIO.JsonObject([0xFF, 0xFE, (byte)'{', 0, (byte)'}']));

    [Fact]
    public void SortedPutsEveryDepthInOrderAndKeepsText()
    {
        var o = JsonNode.Parse("""{"b":{"d":1,"c":[{"z":0,"y":"/ שלום"}]},"a":"it's"}""")!;
        Assert.Equal("""{"a":"it's","b":{"c":[{"y":"/ שלום","z":0}],"d":1}}""", FileIO.Sorted(o));
    }

    [Fact]
    public void ShellQuoteSurvivesAQuote() => Assert.Equal("'it'\\''s'", FileIO.ShellQuote("it's"));
}
