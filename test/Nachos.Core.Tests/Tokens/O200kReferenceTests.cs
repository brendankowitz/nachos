using System.Globalization;
using System.IO.Compression;
using System.Text;
using Nachos.Core.Tokens;
using Shouldly;

namespace Nachos.Core.Tests.Tokens;

/// <summary>Counts and token ids against vectors from tiktoken 0.14.0, the reference tokenizer (generate_o200k_vectors.py).</summary>
public sealed class O200kReferenceTests
{
    [Fact]
    public void Counts_MatchTheReferenceTokenizer()
    {
        var counter = new TiktokenTokenCounter();
        var wrong = new List<string>();
        var cases = Cases().ToList();
        foreach (var (text, ids) in cases)
        {
            if (counter.Count(text) != ids.Length)
            {
                wrong.Add($"{Hex(text)}: {counter.Count(text)}, not {ids.Length}");
            }
        }

        cases.Count.ShouldBeGreaterThan(3000);
        wrong.Take(5).ShouldBeEmpty($"{wrong.Count} of {cases.Count} counts differ");
    }

    internal static IEnumerable<(string Text, int[] Ids)> Cases() =>
        Lines("o200k-cases.tsv.gz").Select(line =>
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            var bytes = Convert.FromHexString(line.AsSpan(0, tab));
            // Read unit by unit: an Encoding would replace the lone surrogates that some cases hold.
            var text = string.Create(bytes.Length / 2, bytes, static (chars, source) =>
            {
                for (var index = 0; index < chars.Length; index++)
                {
                    chars[index] = (char)(source[2 * index] | (source[(2 * index) + 1] << 8));
                }
            });
            var ids = line[(tab + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(id => int.Parse(id, CultureInfo.InvariantCulture)).ToArray();
            return (text, ids);
        });

    internal static IEnumerable<string> Lines(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "Nachos.slnx")))
            {
                continue;
            }

            using var file = File.OpenRead(Path.Combine(directory.FullName, "test", "Nachos.Core.Tests", "Tokens", name));
            using var reader = new StreamReader(new GZipStream(file, CompressionMode.Decompress), Encoding.ASCII);
            while (reader.ReadLine() is { } line)
            {
                yield return line;
            }

            yield break;
        }

        throw new InvalidOperationException("Nachos.slnx was not found above the Core test output.");
    }

    private static string Hex(string text) => string.Join(' ', text.Take(20).Select(unit => ((int)unit).ToString("x4", CultureInfo.InvariantCulture)));
}
