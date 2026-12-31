using System.Text;
using Nachos.Abstractions;
using Nachos.Core.Upload;
using Shouldly;
using Xunit;

namespace Nachos.Core.Tests.Upload;

public sealed class UploadTextTests
{
    private const string Sample = "héron\nsecond line";

    [Fact]
    public void Decode_ReadsUtf8Utf16AndLatin1()
    {
        UploadText.Decode(Encoding.UTF8.GetBytes(Sample), "text/plain").ShouldBe(Sample);
        UploadText.Decode([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Sample)], "text/markdown").ShouldBe(Sample);
        UploadText.Decode([.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(Sample)], "text/plain").ShouldBe(Sample);
        UploadText.Decode([.. Encoding.BigEndianUnicode.Preamble, .. Encoding.BigEndianUnicode.GetBytes(Sample)], "text/plain")
            .ShouldBe(Sample);
        UploadText.Decode(Encoding.Unicode.GetBytes(Sample), "text/plain; charset=utf-16").ShouldBe(Sample);
        UploadText.Decode(Encoding.Latin1.GetBytes(Sample), "text/plain; charset=ISO-8859-1").ShouldBe(Sample);
        // Not UTF-8 and nothing said otherwise: Latin-1.
        UploadText.Decode(Encoding.Latin1.GetBytes(Sample), "text/plain").ShouldBe(Sample);
    }

    [Theory]
    [InlineData("application/pdf", "PDF")]
    [InlineData("application/octet-stream", "Only text/*")]
    [InlineData("image/png", "Only text/*")]
    [InlineData("", "content type")]
    [InlineData("text/plain; charset=koi8-r", "charset")]
    public void Decode_RefusesAnotherTypeOrCharset(string contentType, string message) =>
        Refused(() => UploadText.Decode("text"u8, contentType)).ShouldContain(message);

    [Fact]
    public void Decode_RefusesNoText_ANul_WrongBytesForTheCharset_AndBadOrDeepJson()
    {
        Refused(() => UploadText.Decode([], "text/plain")).ShouldContain("no text");
        Refused(() => UploadText.Decode("a\0b"u8, "text/plain")).ShouldContain("NUL");
        Refused(() => UploadText.Decode([0xFF, 0x00, 0xD8], "text/plain")).ShouldContain("NUL");
        Refused(() => UploadText.Decode([0xC3], "text/plain; charset=utf-8")).ShouldContain("encoding");
        Refused(() => UploadText.Decode("{"u8, "application/json")).ShouldContain("JSON");
        Refused(() => UploadText.Decode(Nested(65), "application/json")).ShouldContain("JSON");
        UploadText.Decode(Nested(64), "application/json").Length.ShouldBe(128);
    }

    [Theory]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("/home/a/notes.txt", "notes.txt")]
    [InlineData(@"C:\Users\a\notes.txt", "notes.txt")]
    [InlineData("no\r\n\ttes\u0085.txt", "notes.txt")]
    [InlineData("folder/", "file")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    public void StoredName_KeepsTheLastSegmentWithoutControlCharacters(string given, string stored) =>
        UploadText.StoredName(given).ShouldBe(stored);

    [Fact]
    public void StoredName_IsAtMost255Characters_AndNeverCutsASurrogatePair()
    {
        UploadText.StoredName(new string('a', 300)).Length.ShouldBe(255);
        UploadText.StoredName(new string('a', 254) + "😀").ShouldBe(new string('a', 254));
    }

    [Fact]
    public void StoredType_IsTheMediaTypeWithoutParameters()
    {
        UploadText.StoredType("Text/Markdown; charset=utf-8; x=y").ShouldBe("text/markdown");
        Refused(() => UploadText.Decode("text"u8, "text/" + new string('a', 251))).ShouldContain("too long");
    }

    [Fact]
    public void Split_KeepsAShortTextWhole() => UploadText.Split(new string('a', 25_000)).ShouldHaveSingleItem();

    [Theory]
    [InlineData("\n\n")]
    [InlineData("\n")]
    [InlineData(". ")]
    [InlineData(" ")]
    public void Split_EndsAPartAfterABreakInItsSecondHalf(string mark)
    {
        var first = new string('a', 20_000) + mark;
        var text = first + new string('b', 10_000);

        var parts = UploadText.Split(text);

        parts.ShouldBe([first, new string('b', 10_000)]);
    }

    [Fact]
    public void Split_PrefersTheBestBreak_AndIgnoresOneThatWouldLeaveASmallPart()
    {
        var paragraph = new string('a', 15_000) + "\n\n";
        UploadText.Split(paragraph + new string('b', 5_000) + " " + new string('c', 10_000))[0].ShouldBe(paragraph);
        UploadText.Split("x\n\n" + new string('a', 30_000))[0].Length.ShouldBe(25_000);
    }

    [Fact]
    public void Split_CountsCharacters_AndNeverCutsASurrogatePair()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 60_000));

        var parts = UploadText.Split(text);

        parts.Select(part => part.EnumerateRunes().Count()).ShouldBe([25_000, 25_000, 10_000]);
        parts.ShouldAllBe(part => !char.IsHighSurrogate(part[part.Length - 1]));
        string.Concat(parts).ShouldBe(text);
    }

    [Fact]
    public void Split_RefusesTooManyCharactersOrParts()
    {
        UploadText.Split(new string('a', 5_000_000)).Count.ShouldBe(200);
        Refused(() => UploadText.Split(new string('a', 5_000_001))).ShouldContain("characters");
        // A break just past each half window makes parts small enough to need more than the cap.
        var half = new string('a', 12_500) + "\n";
        Refused(() => UploadText.Split(string.Concat(Enumerable.Repeat(half + new string('b', 12_500), 399))))
            .ShouldNotBeEmpty();
    }

    private static byte[] Nested(int depth) => Encoding.UTF8.GetBytes(new string('[', depth) + new string(']', depth));

    private static string Refused(Action act) => Should.Throw<RequestValidationException>(act).Errors[0].Msg;
}
