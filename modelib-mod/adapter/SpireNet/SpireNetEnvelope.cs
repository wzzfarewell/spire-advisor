using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Modelib.Adapters.SpireNet;

[Flags]
public enum SpireNetEnvelopeFlags : uint
{
    None = 0,
    IsTerminal = 1u << 0,
    HasUnmappedSpireActions = 1u << 1,
    CardSelectFallback = 1u << 2,
    AttachedMidRunDrawPartial = 1u << 3,
}

public sealed class UnmappedSpireAction
{
    [JsonPropertyName("spire_index")]
    public int SpireIndex { get; set; }

    [JsonPropertyName("verb")]
    public string Verb { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

/// <summary>
/// Metadata trailer serialized inside an SNM1 binary envelope alongside the raw SpireNet SPOB frame bytes.
/// Pure (no game types), so <c>Modelib.Tests</c> links and unit-tests it directly without game assemblies.
/// </summary>
public sealed class SpireNetEnvelopeMetadata
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = SpireNetEnvelope.Version;

    [JsonPropertyName("modelib_kind")]
    public string ModelibKind { get; set; } = "";

    [JsonPropertyName("spire_kind")]
    public string SpireKind { get; set; } = "";

    [JsonPropertyName("spire_sub_kind")]
    public int SpireSubKind { get; set; }

    [JsonPropertyName("reset_flags")]
    public int ResetFlags { get; set; }

    [JsonPropertyName("n_modelib_choices")]
    public int NModelibChoices { get; set; }

    [JsonPropertyName("n_spire_actions")]
    public int NSpireActions { get; set; }

    /// <summary>
    /// Length == <see cref="NSpireActions"/>. Maps each SpireNet action index to the exact Modelib
    /// <c>Decision.Choices</c> index, or <c>-1</c> if Modelib does not expose that action.
    /// </summary>
    [JsonPropertyName("spire_to_modelib")]
    public int[] SpireToModelib { get; set; } = Array.Empty<int>();

    /// <summary>
    /// For merged canonical card classes (e.g. identical cards in DeckUpgrade/DeckRemoval), maps stringified
    /// SpireNet action index to ALL matching Modelib choice indices (first entry equals <see cref="SpireToModelib"/>).
    /// Omitted when empty.
    /// </summary>
    [JsonPropertyName("merged_choice_groups")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int[]>? MergedChoiceGroups { get; set; }

    [JsonPropertyName("unmapped_spire_actions")]
    public List<UnmappedSpireAction> UnmappedSpireActions { get; set; } = new();

    [JsonPropertyName("unmapped_modelib_choices")]
    public List<int> UnmappedModelibChoices { get; set; } = new();

    [JsonPropertyName("episode_id")]
    public int EpisodeId { get; set; }

    [JsonPropertyName("step_id")]
    public int StepId { get; set; }

    [JsonPropertyName("vocab_hash")]
    public int VocabHash { get; set; }

    [JsonPropertyName("catalog_hash")]
    public int CatalogHash { get; set; }
}

public readonly record struct UnpackedSpireNetEnvelope(
    int Version,
    SpireNetEnvelopeFlags Flags,
    byte[] SpireFrameBytes,
    SpireNetEnvelopeMetadata Metadata);

/// <summary>
/// Versioned binary envelope <c>SNM1</c> returned by <c>SpireNetAdapter</c>:
/// <code>
///   [0..4)         ASCII "SNM1"
///   [4..8)         uint32 LE version (= 1)
///   [8..12)        uint32 LE flags (SpireNetEnvelopeFlags)
///   [12..16)       uint32 LE spire_frame_len (N)
///   [16..16+N)     raw SpireNet SPOB frame bytes
///   [16+N..20+N)   uint32 LE meta_json_len (M)
///   [20+N..20+N+M) UTF-8 JSON SpireNetEnvelopeMetadata
/// </code>
/// </summary>
public static class SpireNetEnvelope
{
    public const string MagicString = "SNM1";
    public static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(MagicString);
    public const int Version = 1;
    public const int HeaderBytes = 16;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static byte[] Pack(ReadOnlySpan<byte> spireFrameBytes, SpireNetEnvelopeMetadata metadata, SpireNetEnvelopeFlags flags)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        byte[] metaBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOpts);
        int totalLen = HeaderBytes + spireFrameBytes.Length + 4 + metaBytes.Length;
        byte[] buf = new byte[totalLen];

        MagicBytes.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)Version);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)spireFrameBytes.Length);
        spireFrameBytes.CopyTo(buf.AsSpan(HeaderBytes, spireFrameBytes.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(HeaderBytes + spireFrameBytes.Length, 4), (uint)metaBytes.Length);
        metaBytes.CopyTo(buf, HeaderBytes + spireFrameBytes.Length + 4);
        return buf;
    }

    public static UnpackedSpireNetEnvelope Unpack(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderBytes + 4)
            throw new ArgumentException($"SNM1 envelope too short: {payload.Length} bytes.");
        if (!payload.Slice(0, 4).SequenceEqual(MagicBytes))
            throw new ArgumentException("Invalid SNM1 envelope magic.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
        if (version != Version)
            throw new NotSupportedException($"Unsupported SNM1 envelope version: {version} (expected {Version}).");

        var flags = (SpireNetEnvelopeFlags)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        uint frameLenU = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
        if (frameLenU > (uint)(payload.Length - HeaderBytes - 4))
            throw new ArgumentException($"SNM1 spire_frame_len out of range: {frameLenU}.");

        int frameLen = (int)frameLenU;
        byte[] frameBytes = payload.Slice(HeaderBytes, frameLen).ToArray();
        uint metaLenU = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(HeaderBytes + frameLen, 4));
        int metaOffset = HeaderBytes + frameLen + 4;
        if (metaLenU > (uint)(payload.Length - metaOffset))
            throw new ArgumentException($"SNM1 meta_json_len out of range: {metaLenU}.");
        if (metaOffset + (int)metaLenU != payload.Length)
            throw new ArgumentException($"SNM1 envelope has trailing bytes: expected {metaOffset + (int)metaLenU}, got {payload.Length}.");

        SpireNetEnvelopeMetadata meta = JsonSerializer.Deserialize<SpireNetEnvelopeMetadata>(payload.Slice(metaOffset, (int)metaLenU), JsonOpts)
            ?? throw new ArgumentException("SNM1 metadata JSON deserialized to null.");

        return new UnpackedSpireNetEnvelope((int)version, flags, frameBytes, meta);
    }
}
