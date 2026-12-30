using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Nachos.Core.Tokens.O200k;

namespace Nachos.Core.Tokens;

/// <summary>Counts o200k_base tokens as tiktoken does, in time close to linear in the length of the text.</summary>
public sealed class TiktokenTokenCounter : ITokenCounter
{
    private const string VocabularyResource = "o200k_base.tiktoken.deflate";
    private const string VocabularySha256 = "88B2A54DCEDC68D39B1AF4B8DC744ADBA8ECA01310B7D07A687F1ADD3BE75524";

    private static readonly O200kTokenizer Tokenizer = CreateTokenizer();

    public int Count(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Tokenizer.CountTokens(text);
    }

    public int Count(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Tokenizer.CountTokens(text, cancellationToken);
    }

    private static O200kTokenizer CreateTokenizer()
    {
        using var resource = Assembly.Load("Microsoft.ML.Tokenizers.Data.O200kBase")
            .GetManifestResourceStream(VocabularyResource);
        return CreateTokenizer(resource);
    }

    // The caller owns the compressed stream, positioned at its start; the tokenizer retains no stream.
    internal static O200kTokenizer CreateTokenizer(Stream? resource)
    {
        // The embedded resource name/format is not a public contract; reject changed bytes, never fall back.
        if (resource is null)
        {
            throw new InvalidOperationException("The pinned o200k_base vocabulary resource is missing.");
        }
        if (Convert.ToHexString(SHA256.HashData(resource)) != VocabularySha256)
        {
            throw new InvalidOperationException("The embedded o200k_base vocabulary does not match the pinned SHA-256.");
        }

        resource.Position = 0;
        using var vocabulary = new DeflateStream(resource, CompressionMode.Decompress, leaveOpen: true);
        return new O200kTokenizer(RankTable.Load(vocabulary));
    }
}
