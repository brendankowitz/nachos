using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Api.Mcp;
using Shouldly;

namespace Nachos.Api.Tests.Mcp;

/// <summary>What is kept of the answer to a tool that changes something.</summary>
public sealed class AnswerOutlineTests
{
    private static readonly string[] Names = ["content", "metadata", "configuration", "peer_card", "id", "items", "created_at"];
    private static readonly string[] Pieces = ["\"", "\\", "{", "}", "[", "]", ",", ":", " ", "\n", "\u00e9", "\U0001F600", "content", "metadata"];

    private static string Outline(string answer, Func<int> chunk)
    {
        using var kept = new MemoryStream();
        using var outline = new AnswerOutline(kept);
        var bytes = Encoding.UTF8.GetBytes(answer);
        for (var sent = 0; sent < bytes.Length;)
        {
            var length = Math.Min(chunk(), bytes.Length - sent);
            outline.Write(bytes, sent, length);
            sent += length;
        }

        return Encoding.UTF8.GetString(kept.ToArray());
    }

    [Theory]
    [InlineData("""{"id":"a","content":"x","n":1}""", """{"id":"a","content":"","n":1}""")]
    [InlineData("""{"content":"a\"}\\","id":"b"}""", """{"content":"","id":"b"}""")]
    [InlineData("""{"content":null,"metadata":true,"configuration":-1.5e3}""", """{"content":"","metadata":{},"configuration":{}}""")]
    [InlineData("""{"metadata":{"a":[{"b":"]}"},[]],"content":"y"},"id":"content"}""", """{"metadata":{},"id":"content"}""")]
    [InlineData("""{"peer_card":["a",["b"]]}""", """{"peer_card":[]}""")]
    [InlineData("""[{"content":"x"},{"content":"y"}]""", """[{"content":""},{"content":""}]""")]
    // Only a whole name counts, and only a name.
    [InlineData("""{"contents":"x","conten":"y","configurations":{"a":1},"id":"content","v":["content","x"]}""", """{"contents":"x","conten":"y","configurations":{"a":1},"id":"content","v":["content","x"]}""")]
    [InlineData("""{"detail":"\"content\":\"x\" \\"}""", """{"detail":"\"content\":\"x\" \\"}""")]
    [InlineData("", "")]
    [InlineData("null", "null")]
    public void LeavesOutTextAndData_AndPassesTheRestOnAsItCame(string answer, string kept)
    {
        for (var size = 1; size <= Math.Max(answer.Length, 1); size++) Outline(answer, () => size).ShouldBe(kept, $"in parts of {size}");
    }

    // The parser of the framework is the measure, for any answer in any parts.
    [Fact]
    public void AnyAnswer_InAnyParts_KeepsItsShape()
    {
        for (var seed = 0; seed < 500; seed++)
        {
            var random = new Random(seed);
            var answer = Value(random, 5);
            var options = new JsonSerializerOptions
            {
                WriteIndented = random.Next(2) == 0,
                Encoder = random.Next(2) == 0 ? JavaScriptEncoder.UnsafeRelaxedJsonEscaping : JavaScriptEncoder.Default,
            };

            var kept = Outline(answer?.ToJsonString(options) ?? "null", () => random.Next(1, 40));

            JsonNode.DeepEquals(JsonNode.Parse(kept), Expected(answer)).ShouldBeTrue($"seed {seed}: {kept}");
        }

        static JsonNode? Value(Random random, int depth) => random.Next(depth > 0 ? 7 : 5) switch
        {
            0 => null,
            1 => random.Next(2) == 0,
            2 => random.NextDouble() * 1e6,
            3 or 4 => Text(random),
            5 => new JsonArray([.. Enumerable.Range(0, random.Next(4)).Select(_ => Value(random, depth - 1))]),
            _ => new JsonObject(Enumerable.Range(0, random.Next(5)).Select(_ => Name(random)).Distinct()
                .Select(name => KeyValuePair.Create(name, Value(random, depth - 1))).ToArray()),
        };
        static string Name(Random random) => random.Next(3) == 0 ? Text(random)
            : Names[random.Next(Names.Length)];
        static string Text(Random random) => string.Concat(Enumerable.Range(0, random.Next(12))
            .Select(_ => Pieces[random.Next(Pieces.Length)]));
        static JsonNode? Expected(JsonNode? node) => node switch
        {
            JsonObject map => new JsonObject(map.Select(member => KeyValuePair.Create(member.Key, member.Key switch
            {
                "content" => "",
                "metadata" or "configuration" => new JsonObject(),
                "peer_card" => new JsonArray(),
                _ => Expected(member.Value),
            })).ToArray()),
            JsonArray list => new JsonArray([.. list.Select(Expected)]),
            _ => node?.DeepClone(),
        };
    }
}
